using System.Text.Json;
using TvAIr.Core;
using TvAIrPlugin;
using A=TvAIrPlugin.TvAirExecutionOwnershipContract;

namespace TvAIr.Schedule;
public sealed partial class ReservationStore
{
    private static bool CancellationPlansMatch(TvAirExecutionCancellationPlan current,TvAirExecutionCancellationPlan expected)
        =>current.CancelSingle==expected.CancelSingle&&current.Members.SequenceEqual(expected.Members)
            &&current.CancellationTargets.SequenceEqual(expected.CancellationTargets)&&current.AffectedMembers.SequenceEqual(expected.AffectedMembers);
    internal void RejectChangedSourceCancellation(string owner,TvAirSourceCancellationCommand body,TvAirReservationCommandRequestDto request,
        bool single,Action<TvAirReservationCommandReceiptDto> committed)
    {
        TvAirSourceCancellationContract.Validate(body);var expected=body.Plan;var permit=expected.Permit;
        using var c=db.Open();using var t=c.BeginTransaction(deferred:false);
        var receipt=commandJournal.ExecuteInTransaction(c,t,owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson,(_,_)=>{
            // Establish the exact owner, generation and nonce before classifying current planning changes.
            executionJournal.RequireCancellationScope(c,t,owner,permit);
            bool changed;
            try{changed=!CancellationPlansMatch(InspectExecutionCancellation(c,t,owner,permit,expected.SelectedReservationId,single),expected);}
            catch(InvalidOperationException e)when(e.Message is "execution_cancellation_members_not_unstarted" or "execution_cancellation_targets_outside_unit"
                or "execution_cancellation_repair_unavailable" or "execution_cancellation_repair_outside_unit" or "execution_chain_changed"){changed=true;}
            if(!changed)throw new InvalidOperationException("source_cancellation_plan_unchanged");
            var released=executionJournal.ApplyAuthority(c,t,owner,request.DatabaseEpoch,permit.Unit,new Dictionary<int,long>(),state=>A.ApplyStartProof(state,body.NoStartProof));
            if(!released.Accepted)throw new InvalidOperationException("source_cancellation_proof_rejected");
            return JsonSerializer.Serialize(new TvAirSourceCancellationOutcome(false,expected.SelectedReservationId,Array.Empty<TvAirExecutionMember>()));
        });
        t.Commit();committed(receipt);
    }
    internal void FinalizeSourceCancellation(string owner,TvAirSourceCancellationCommand body,TvAirReservationCommandRequestDto request,
        bool single,Action<TvAirReservationCommandReceiptDto> committed)
    {
        TvAirSourceCancellationContract.Validate(body);var expected=body.Plan;var permit=expected.Permit;
        var prior=LookupReservationCommand(owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson);
        if(prior.State!="NotSubmitted"){committed(prior);return;}
        ValidateIncomingCommand(owner,request);
        var targets=expected.CancellationTargets.Select(m=>GetByIdPersisted(m.ReservationId)??throw new InvalidOperationException("cancellation_target_missing")).ToArray();
        TvAirReservationCommandReceiptDto? provisional=null;
        if(!TryCancelReservationsAtomicCasCore(targets,null,out _,expected.SelectedReservationId,
            _=>committed(provisional??throw new InvalidOperationException("Cancellation receipt missing.")),
            automaticSingle:single,protectedIds:new HashSet<int>(),
            prepareTransition:(c,t)=>{
                var current=InspectExecutionCancellation(c,t,owner,permit,expected.SelectedReservationId,single);
                if(!CancellationPlansMatch(current,expected))
                    throw new InvalidOperationException("source_cancellation_plan_changed");
                var released=executionJournal.ApplyAuthority(c,t,owner,request.DatabaseEpoch,permit.Unit,new Dictionary<int,long>(),state=>A.ApplyStartProof(state,body.NoStartProof));
                if(!released.Accepted)throw new InvalidOperationException("source_cancellation_proof_rejected");
            },commitTransition:(c,t)=>{
                var result=new TvAirSourceCancellationOutcome(true,expected.SelectedReservationId,expected.CancellationTargets.Select(m=>{
                    var r=GetByIdPersisted(m.ReservationId,c,t)??throw new InvalidOperationException("Cancelled row missing.");
                    if(r.Status!=ReservationStatus.Cancelled||r.DataVersion!=checked(m.Version+1))throw new InvalidDataException("Cancellation outcome changed.");
                    return new TvAirExecutionMember(r.Id,r.DataVersion);
                }).ToArray());
                provisional=commandJournal.ExecuteInTransaction(c,t,owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson,(_,_)=>JsonSerializer.Serialize(result));
                if(provisional.Replayed||provisional.State!="Completed")throw new InvalidOperationException("Cancellation command raced another execution.");
            }))throw new InvalidOperationException("source_cancellation_scope_changed");
    }
}
public sealed partial class ReservationAllocationRouteService
{
    internal TvAirReservationCommandReceiptDto RejectChangedSourceCancellation(string owner,TvAirSourceCancellationCommand body,TvAirReservationCommandRequestDto request)
    {
        var previous=_store.LookupReservationCommand(owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson);
        if(previous.State!="NotSubmitted")return previous;
        var command=new SourceCancellationRejectCommand(owner,body,request);
        var result=Run(new("SourceCancellation","RejectChangedPlan",SyncProgramRuleReservations:false,ReevaluateAllocations:false,
            RefreshPreRecordEpgEntries:true,RefreshWakeTask:true,WakeRefreshMode:ReservationAllocationWakeRefreshMode.BoundedCoalesce,
            TopologyCommands:[command],RejectDeferredTopologyCommands:true));
        return command.Receipt??throw new IOException("Source cancellation rejection not completed: "+result.Reason);
    }
    private sealed class SourceCancellationRejectCommand(string owner,TvAirSourceCancellationCommand body,TvAirReservationCommandRequestDto request):ReservationTopologyCommand
    {
        private bool single,changed;
        internal TvAirReservationCommandReceiptDto? Receipt;
        internal void PrepareMode(bool value)=>single=value;
        internal override bool RequiresProjectionMetadata=>false;
        internal override bool IsRejected=>Receipt is null;
        internal override bool RequiresAllocationAfterCommit=>changed;
        internal override void Apply(ReservationStore store,bool featureEnabled,ReservationProjectionMetadataStore? metadataStore=null)
            =>store.RejectChangedSourceCancellation(owner,body,request,single,receipt=>{Receipt=receipt;changed=!receipt.Replayed&&receipt.State=="Completed";});
    }
    internal TvAirReservationCommandReceiptDto FinalizeSourceCancellation(string owner,TvAirSourceCancellationCommand body,TvAirReservationCommandRequestDto request)
    {
        var previous=_store.LookupReservationCommand(owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson);
        if(previous.State!="NotSubmitted")return previous;
        var command=new SourceCancellationFinalizeCommand(owner,body,request);
        var result=Run(new("SourceCancellation","ConfirmNoStart",SyncProgramRuleReservations:false,ReevaluateAllocations:false,
            RefreshPreRecordEpgEntries:true,RefreshWakeTask:true,WakeRefreshMode:ReservationAllocationWakeRefreshMode.BoundedCoalesce,
            TopologyCommands:[command],RejectDeferredTopologyCommands:true));
        return command.Receipt??throw new IOException("Source cancellation not completed: "+result.Reason);
    }
    private sealed class SourceCancellationFinalizeCommand(string owner,TvAirSourceCancellationCommand body,TvAirReservationCommandRequestDto request):ReservationTopologyCommand
    {
        private bool single,changed;
        internal TvAirReservationCommandReceiptDto? Receipt;
        internal void PrepareMode(bool value)=>single=value;
        internal override bool RequiresProjectionMetadata=>false;
        internal override bool IsRejected=>Receipt is null;
        internal override bool RequiresAllocationAfterCommit=>changed;
        internal override void Apply(ReservationStore store,bool featureEnabled,ReservationProjectionMetadataStore? metadataStore=null)
            =>store.FinalizeSourceCancellation(owner,body,request,single,receipt=>{Receipt=receipt;changed=!receipt.Replayed&&receipt.State=="Completed";});
    }
}
