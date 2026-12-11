using Microsoft.Data.Sqlite;
using TvAIrPlugin;
using TvAIr.Core;
using TvAIr.Plugin;
using TvAIr.Tuner;

namespace TvAIr.Schedule;

internal sealed record IncomingReservationIdentity(int OriginReservationId,long OriginVersion,int LocalReservationId,long LocalVersion);
internal sealed record IncomingReservationAcceptance(bool Accepted,bool RetryRequired,string Reason,IReadOnlyList<IncomingReservationIdentity> Reservations);
internal sealed record IncomingReservationAdmissionRow(int OriginReservationId,long OriginVersion,string TunerName,bool Conflicted);
internal sealed record IncomingReservationAdmissionPreview(bool CanAdmit,bool RetryRequired,string Reason,
    string ReservationSnapshotVersion,long TunerSnapshotVersion,IReadOnlyList<IncomingReservationAdmissionRow> Rows,
    IReadOnlyList<int> DisplacedReservationIds);

public sealed partial class ReservationStore
{
    // Advisory only. No row, rule, tuner lease, execution permission or event is persisted.
    // A receiver must re-evaluate actual local IDs before committing a real admission.
    internal IncomingReservationAdmissionPreview PreviewIncomingReservationAdmission(
        string owner,IReadOnlyList<Reservation> requested,bool sharedCapture,
        IReadOnlyList<TunerProfile> tunerProfiles,bool laterProgramPriority,bool continuousChainPlanning,
        bool configuredChainFeatureEnabled,int postEndMarginSeconds,TunerPool? tunerPool,
        int preStartMarginSeconds,IReadOnlySet<int> activeSharedCaptureRootIds)
        => EvaluateIncomingReservationAdmission(owner,requested,sharedCapture,tunerProfiles,laterProgramPriority,continuousChainPlanning,configuredChainFeatureEnabled,postEndMarginSeconds,tunerPool,preStartMarginSeconds,activeSharedCaptureRootIds,null);

    private IncomingReservationAdmissionPreview EvaluateIncomingReservationAdmission(
        string owner,IReadOnlyList<Reservation> requested,bool sharedCapture,
        IReadOnlyList<TunerProfile> tunerProfiles,bool laterProgramPriority,bool continuousChainPlanning,
        bool configuredChainFeatureEnabled,int postEndMarginSeconds,TunerPool? tunerPool,
        int preStartMarginSeconds,IReadOnlySet<int> activeSharedCaptureRootIds, IncomingAllocationCommit? incomingCommit)
    {
        if(PluginIdentity.RequireOwnerId(owner)!=owner)throw new ArgumentException("Invalid incoming owner.");
        var origins=requested.Select(r=>r?.SnapshotForChainRequest()??throw new ArgumentException("Missing incoming reservation.")).ToArray();
        if(origins.Length==0||origins.Select(r=>r.Id).Distinct().Count()!=origins.Length)
            throw new ArgumentException("A nonempty unique incoming reservation selection is required.");
        foreach(var r in origins)
            if(r.Id<=0||r.DataVersion<0||r.Status!=ReservationStatus.Scheduled||!r.IsEnabled
                ||r.RecordingStartedAt.HasValue||r.RecordingFinishedAt.HasValue||r.EndTime<=r.StartTime
                ||!Enum.IsDefined(r.Source)||r.Source==ReservationSource.Epg
                ||!Enum.IsDefined(r.Intent)||ReservationIntentContract.IsSystem(r.Intent))
                throw new ArgumentException("Incoming reservation is not an enabled, unstarted recording.");

        AllocationSnapshotToken baseline;long nextId;
        using(var c=db.Open())using(var t=c.BeginTransaction(deferred:true)){
            baseline=ReadAllocationSnapshotToken(c,t);
            nextId=ReadAllocationIdentityHighWater(c,t);t.Commit();
        }
        if(sharedCapture&&(!configuredChainFeatureEnabled||!continuousChainPlanning))
            return new(false,false,"shared_capture_not_supported_by_current_plan",baseline.Hash,tunerPool?.SnapshotVersion??0L,[],[]);
        if(nextId>int.MaxValue-origins.LongLength)throw new InvalidOperationException("Incoming preview identity range exhausted.");
        var identityHighWater=nextId;
        var mapped=new Dictionary<int,int>();
        foreach(var origin in origins)mapped.Add(origin.Id,checked((int)++nextId));
        var rows=new List<Reservation>();
        foreach(var origin in origins){
            var r=origin.SnapshotForChainRequest();r.Id=mapped[origin.Id];
            r.TunerName="";r.ActualTunerName="";r.ChannelArgument="";r.IsConflicted=false;
            // Rule IDs belong to the origin DB and must not select local rule priorities.
            r.SourceRuleId=null;r.RecordingRecoveryChainId="";r.RecoveryParentReservationId=null;
            r.CreatedThrough="Plugin";r.CreatedByPluginId=owner;
            if(!sharedCapture){r.IsUserChain=false;r.UserChainPreviousId=null;r.UserChainRootId=null;}
            else if(rows.Count==0){
                if(origin.UserChainPreviousId.HasValue||(origin.UserChainRootId.HasValue&&origin.UserChainRootId!=origin.Id))
                    throw new ArgumentException("Incoming shared capture does not start at its root.");
                r.UserChainRootId=origin.UserChainRootId.HasValue?r.Id:null;
            }else{
                var previous=origins[rows.Count-1];
                if(!origin.IsUserChain||origin.UserChainPreviousId!=previous.Id||origin.UserChainRootId!=origins[0].Id)
                    throw new ArgumentException("Incoming shared capture has inconsistent membership.");
                r.UserChainPreviousId=mapped[previous.Id];r.UserChainRootId=mapped[origins[0].Id];
                if(!ChainReservationEligibilityContract.IsPersistedExplicitRuntimePair(rows[^1],r))
                    throw new ArgumentException("Incoming shared capture does not match the canonical chain contract.");
            }
            if(incomingCommit is not null)r.DataVersion=0;
            rows.Add(r);
        }
        if(incomingCommit is not null){incomingCommit.Rows=rows;incomingCommit.IdentityHighWater=identityHighWater;}
        var probe=new AllocationAdmissionProbe(rows.ToDictionary(r=>r.Id,r=>r.DataVersion),rows,baseline,identityHighWater,incomingCommit);
        var evaluation=EvaluateAllocationCore(tunerProfiles,laterProgramPriority,continuousChainPlanning,
            configuredChainFeatureEnabled,postEndMarginSeconds,tunerPool,preStartMarginSeconds,activeSharedCaptureRootIds,probe);
        var plans=probe.Rows.ToDictionary(r=>r.Id);
        var resultRows=origins.Select(origin=>{
            plans.TryGetValue(mapped[origin.Id],out var plan);
            return new IncomingReservationAdmissionRow(origin.Id,origin.DataVersion,plan?.TunerName??"",plan?.Conflicted??true);
        }).ToArray();
        return new(probe.CanAdmit&&!evaluation.RetryRequired,evaluation.RetryRequired,
            evaluation.Reason=="admission_preview"?probe.Reason:evaluation.Reason,
            evaluation.ReservationSnapshotVersion,evaluation.TunerSnapshotVersion,resultRows,probe.Displaced);
    }


    internal IncomingReservationAcceptance AcceptIncomingReservation(
        string owner,string localEpoch,TvAirExecutionUnitIdentity unit,string executor,long generation,
        IReadOnlyList<Reservation> requested,bool sharedCapture,
        IReadOnlyList<TunerProfile> tunerProfiles,bool laterProgramPriority,bool continuousChainPlanning,
        bool configuredChainFeatureEnabled,int postEndMarginSeconds,TunerPool? tunerPool,
        int preStartMarginSeconds,IReadOnlySet<int> activeSharedCaptureRootIds)
        => AcceptIncomingReservationCore(owner,localEpoch,unit,executor,generation,requested,sharedCapture,tunerProfiles,laterProgramPriority,continuousChainPlanning,configuredChainFeatureEnabled,postEndMarginSeconds,tunerPool,preStartMarginSeconds,activeSharedCaptureRootIds,null);

    internal IncomingReservationAcceptance AcceptIncomingReservationIdempotent(
        string owner,string localEpoch,TvAirExecutionUnitIdentity unit,string executor,long generation,
        IReadOnlyList<Reservation> requested,bool sharedCapture,
        IReadOnlyList<TunerProfile> tunerProfiles,bool laterProgramPriority,bool continuousChainPlanning,
        bool configuredChainFeatureEnabled,int postEndMarginSeconds,TunerPool? tunerPool,
        int preStartMarginSeconds,IReadOnlySet<int> activeSharedCaptureRootIds,string bodyHash)
    {
        if(string.IsNullOrWhiteSpace(bodyHash))throw new ArgumentException("Incoming body hash missing.");
        var saved=executionJournal.ReadIncoming(owner,localEpoch,unit,generation,bodyHash);
        if(saved is not null&&saved.ExecutorId!=executor)throw new InvalidOperationException("incoming_executor_changed");
        if(saved is not null)return new(saved.Accepted&&!saved.Withdrawn,false,saved.Withdrawn?"withdrawn":"accepted",saved.Reservations.Select(x=>new IncomingReservationIdentity(x.OriginId,x.OriginVersion,x.LocalId,x.LocalVersion)).ToArray());
        return AcceptIncomingReservationCore(owner,localEpoch,unit,executor,generation,requested,sharedCapture,tunerProfiles,laterProgramPriority,continuousChainPlanning,configuredChainFeatureEnabled,postEndMarginSeconds,tunerPool,preStartMarginSeconds,activeSharedCaptureRootIds,bodyHash);
    }

    private IncomingReservationAcceptance AcceptIncomingReservationCore(
        string owner,string localEpoch,TvAirExecutionUnitIdentity unit,string executor,long generation,
        IReadOnlyList<Reservation> requested,bool sharedCapture,
        IReadOnlyList<TunerProfile> tunerProfiles,bool laterProgramPriority,bool continuousChainPlanning,
        bool configuredChainFeatureEnabled,int postEndMarginSeconds,TunerPool? tunerPool,
        int preStartMarginSeconds,IReadOnlySet<int> activeSharedCaptureRootIds,string? bodyHash)
    {
        requested=requested.Select(r=>r?.SnapshotForChainRequest()??throw new ArgumentException("Missing incoming reservation.")).ToArray();
        if(requested.Count==0||unit.RootReservationId!=requested[0].Id||(!sharedCapture&&requested.Count!=1))
            throw new ArgumentException("Incoming execution unit membership mismatch.");
        if(!sharedCapture&&requested.Any(r=>r.IsUserChain||r.UserChainPreviousId.HasValue||r.UserChainRootId.HasValue))
            throw new ArgumentException("Incoming chain cannot impersonate an independent reservation.");
        var state=TvAirExecutionReceiverContract.Prepare(null,unit,executor,generation);
        if(!state.Accepted)throw new ArgumentException(state.Reason);
        var commit=new IncomingAllocationCommit(owner,localEpoch,unit,executor,generation,sharedCapture,bodyHash,requested);
        var plan=EvaluateIncomingReservationAdmission(owner,requested,sharedCapture,tunerProfiles,laterProgramPriority,continuousChainPlanning,configuredChainFeatureEnabled,postEndMarginSeconds,tunerPool,preStartMarginSeconds,activeSharedCaptureRootIds,commit);
        if(!commit.Applied)return new(false,plan.RetryRequired,plan.Reason,[]);
        var accepted=commit.CommittedRows.Select((r,i)=>new IncomingReservationIdentity(requested[i].Id,requested[i].DataVersion,r.Id,r.DataVersion)).ToArray();
        using(var batch=mutationJournal.BeginWakeRefreshBatch("IncomingAdmission","accepted",true)){
            foreach(var row in commit.CommittedRows){var after=GetById(row.Id);if(after is not null&&after.DataVersion==row.DataVersion)mutationJournal.Record(ReservationMutationKind.Added,null,after);}
            PublishAllocationMutationEvents(commit.OtherRowChanges,commit.AllocationGeneration,true);
        }
        return new(true,false,"accepted",accepted);
    }

    private sealed class IncomingAllocationCommit(string owner,string localEpoch,TvAirExecutionUnitIdentity unit,
        string executor,long generation,bool sharedCapture,string? bodyHash,IReadOnlyList<Reservation> origins)
    {
        public List<Reservation> Rows {get;set;}=[];
        public List<Reservation> CommittedRows {get;}=[];
        public long IdentityHighWater {get;set;}
        public bool Applied {get;set;}
        public long AllocationGeneration {get;set;}
        public IReadOnlyList<AllocationCommittedRowChange> OtherRowChanges {get;set;}=[];
        public bool Stage(ReservationStore store,SqliteConnection c,SqliteTransaction t)
        {
            if(store.ReadAllocationIdentityHighWater(c,t)!=IdentityHighWater)return false;
            foreach(var row in Rows)if(InsertReservation(c,t,row)!=row.Id)throw new InvalidOperationException("Incoming identity changed.");
            return true;
        }
        public void Bind(ReservationStore store,SqliteConnection c,SqliteTransaction t)
        {
            var versions=new List<KeyValuePair<int,long>>();
            foreach(var row in Rows){var saved=store.GetByIdPersisted(row.Id,c,t)??throw new InvalidDataException("Incoming reservation missing.");CommittedRows.Add(saved);versions.Add(new(saved.Id,saved.DataVersion));}
            if(bodyHash is null)store.executionJournal.BindReceiver(c,t,owner,localEpoch,unit,versions,executor,generation,sharedCapture);
            else{
                store.executionJournal.BindIncoming(c,t,owner,localEpoch,unit,versions,executor,generation,sharedCapture);
                var mappings=CommittedRows.Select((r,i)=>new TvAirIncomingExecutionMapping(origins[i].Id,origins[i].DataVersion,r.Id,r.DataVersion)).ToArray();
                ReservationExecutionJournal.SaveIncoming(c,t,owner,localEpoch,bodyHash,new(true,false,"accepted",unit,executor,generation,mappings));
            }
        }
    }

    private long ReadAllocationIdentityHighWater(Microsoft.Data.Sqlite.SqliteConnection? connection=null,
        Microsoft.Data.Sqlite.SqliteTransaction? transaction=null)
    {
        using var owned=connection is null?db.Open():null;
        using var q=(connection??owned!).CreateCommand();q.Transaction=transaction;
        q.CommandText="SELECT MAX(COALESCE((SELECT MAX(id) FROM reservations),0),COALESCE((SELECT seq FROM sqlite_sequence WHERE name='reservations'),0));";
        return Convert.ToInt64(q.ExecuteScalar());
    }
}
