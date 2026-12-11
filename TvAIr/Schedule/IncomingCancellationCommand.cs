using System.Text.Json;
using Microsoft.Data.Sqlite;
using TvAIrPlugin;
using TvAIr.Core;
namespace TvAIr.Schedule;

public sealed partial class ReservationStore
{
    private static bool IncomingPlansMatch(TvAirIncomingCancellationPlan a,TvAirIncomingCancellationPlan b)
        =>a.SelectedOriginReservationId==b.SelectedOriginReservationId&&a.CancelSingle==b.CancelSingle
            &&a.Snapshot.Permit==b.Snapshot.Permit&&a.Snapshot.DestinationDatabaseEpoch==b.Snapshot.DestinationDatabaseEpoch
            &&a.Snapshot.State==b.Snapshot.State&&a.Snapshot.SharedCapture==b.Snapshot.SharedCapture
            &&a.Snapshot.TopologyMatches==b.Snapshot.TopologyMatches&&a.Snapshot.LaunchWitness==b.Snapshot.LaunchWitness
            &&a.Snapshot.Members.SequenceEqual(b.Snapshot.Members)&&a.CancellationTargets.SequenceEqual(b.CancellationTargets)
            &&a.AffectedMembers.SequenceEqual(b.AffectedMembers);

    internal void CommitIncomingCancellation(string owner,TvAirIncomingCancellationCommand body,TvAirReservationCommandRequestDto request,
        IReadOnlySet<int> protectedIds,Action<TvAirReservationCommandReceiptDto> committed)
    {
        TvAirIncomingCancellationCommandContract.Validate(body);
        if(request.Actor!=body.Plan.Snapshot.Permit.Unit.AuthorityId||request.DatabaseEpoch!=body.Plan.Snapshot.DestinationDatabaseEpoch)throw new ArgumentException("Incoming cancellation scope mismatch.");
        var prior=LookupReservationCommand(owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson);
        if(prior.State!="NotSubmitted"){committed(prior);return;}
        ValidateIncomingCommand(owner,request);
        var expected=body.Plan;var snapshot=expected.Snapshot;var permit=snapshot.Permit;
        Reservation[] targets;int selected;IReadOnlyDictionary<int,int> origins;
        using(var c=db.Open())using(var t=c.BeginTransaction(deferred:false)){
            var current=ReadIncomingCancellation(c,t,owner,permit,snapshot.DestinationDatabaseEpoch,expected.SelectedOriginReservationId,expected.CancelSingle,out var mappings);
            if(!IncomingPlansMatch(current,expected))throw new InvalidOperationException("incoming_cancellation_plan_changed");
            var locals=mappings.ToDictionary(m=>m.OriginId,m=>m.LocalId);origins=mappings.ToDictionary(m=>m.LocalId,m=>m.OriginId);
            selected=locals[expected.SelectedOriginReservationId];
            targets=expected.CancellationTargets.Select(m=>GetByIdPersisted(locals[m.ReservationId],c,t)!).ToArray();t.Rollback();
        }
        if(targets.Any(r=>protectedIds.Contains(r.Id)))throw new InvalidOperationException("incoming_cancellation_runtime_protected");
        TvAirReservationCommandReceiptDto? provisional=null;
        if(!TryCancelReservationsAtomicCasCore(targets,new Dictionary<string,string?>{["suppressUserEvent"]="incoming_cancellation"},out _,selected,
            _=>committed(provisional??throw new InvalidOperationException("Incoming cancellation receipt missing.")),
            automaticSingle:expected.CancelSingle,protectedIds:protectedIds,
            prepareTransition:(c,t)=>{
                var current=ReadIncomingCancellation(c,t,owner,permit,snapshot.DestinationDatabaseEpoch,expected.SelectedOriginReservationId,expected.CancelSingle,out _);
                if(!IncomingPlansMatch(current,expected))throw new InvalidOperationException("incoming_cancellation_plan_changed");
            },commitTransition:(c,t)=>{
                var cancelled=targets.Select(r=>{
                    var current=GetByIdPersisted(r.Id,c,t)??throw new InvalidDataException("Cancelled incoming member missing.");
                    if(current.Status!=ReservationStatus.Cancelled||current.DataVersion!=checked(r.DataVersion+1)
                        ||current.RecordingStartedAt.HasValue||current.RecordingFinishedAt.HasValue)throw new InvalidDataException("Incoming cancellation outcome changed.");
                    return new TvAirExecutionMember(origins[r.Id],current.DataVersion);
                }).ToArray();
                var outcome=new TvAirIncomingCancellationOutcome(permit,snapshot.DestinationDatabaseEpoch,expected.SelectedOriginReservationId,cancelled);
                provisional=commandJournal.ExecuteInTransaction(c,t,owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson,(_,_)=>JsonSerializer.Serialize(outcome));
                if(provisional.Replayed||provisional.State!="Completed")throw new InvalidOperationException("Incoming cancellation command raced another execution.");
            }))throw new InvalidOperationException("incoming_cancellation_scope_state_or_runtime_changed");
    }
}

public sealed partial class ReservationAllocationRouteService
{
    internal TvAirReservationCommandReceiptDto CommandIncomingCancellation(string owner,TvAirIncomingCancellationCommand body,TvAirReservationCommandRequestDto request,string kind)
    {
        if(kind=="Lookup")return _store.LookupReservationCommand(owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson);
        if(kind=="Acknowledge")return _store.AcknowledgeReservationCommand(owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson);
        if(kind!="Execute")throw new ArgumentException("Unsupported incoming cancellation stage.");
        var command=new IncomingCancellationCommand(owner,body,request);
        var result=Run(new("IncomingCancellation","CancelScheduledSuccessor",SyncProgramRuleReservations:false,
            RefreshPreRecordEpgEntries:true,RefreshWakeTask:true,WakeRefreshMode:ReservationAllocationWakeRefreshMode.BoundedCoalesce,
            TopologyCommands:[command],RejectDeferredTopologyCommands:true));
        if(command.Receipt is not {} receipt||receipt.State=="Completed"&&!command.RuntimeReconciled)
            throw new IOException("incoming_cancellation_not_settled:"+result.Reason);
        return receipt;
    }
    private sealed class IncomingCancellationCommand(string owner,TvAirIncomingCancellationCommand body,TvAirReservationCommandRequestDto request):ReservationTopologyCommand
    {
        private ReservationScheduler? scheduler;
        internal TvAirReservationCommandReceiptDto? Receipt;
        internal bool RuntimeReconciled;
        internal override bool RequiresProjectionMetadata=>false;
        internal override bool IsRejected=>Receipt is null;
        internal override bool RequiresAllocationAfterCommit=>Receipt is {State:"Completed"};
        internal override bool RequiresRuntimeReconciliation=>true;
        internal override void PrepareSchedulerContext(ReservationScheduler value)=>scheduler=value;
        internal override void Apply(ReservationStore store,bool enabled,ReservationProjectionMetadataStore? metadata=null)
        {
            var prior=store.LookupReservationCommand(owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson);
            if(prior.State!="NotSubmitted"){Receipt=prior;return;}
            if(!scheduler!.TryRunScheduledCancellation((protection,admission)=>store.CommitIncomingCancellation(owner,body,request,
                protection.ProtectedReservationIds.ToHashSet(),receipt=>{Receipt=receipt;admission.Dispose();})))
                throw new IOException("incoming_cancellation_runtime_admission_unavailable");
        }
        internal override void ReconcileRuntime(ReservationScheduler value)
        {
            if(Receipt is not {State:"Completed"})return;
            RuntimeReconciled=value.TryReconcileActiveContinuousChainTopology("IncomingCancellation",true);
        }
    }
}
