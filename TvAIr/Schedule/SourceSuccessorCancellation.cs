using System.Text.Json;
using Microsoft.Data.Sqlite;
using TvAIr.Core;
using TvAIrPlugin;
namespace TvAIr.Schedule;

internal sealed partial class ReservationExecutionJournal
{
    internal int[] RequireSourceSuccessorScope(SqliteConnection c,SqliteTransaction t,string owner,TvAirExecutionStartPermit permit)
    {
        CheckScope(c,t,"source",owner,permit.Unit.DatabaseEpoch,permit.Unit);
        var state=Read<TvAirExecutionOwnership>(c,t,"source",owner,permit.Unit);
        if(state.Unit!=permit.Unit||state.ExecutorId!=permit.ExecutorId||state.Generation!=permit.Generation||state.StartNonce!=permit.StartNonce
            ||state.Phase is not (TvAirExecutionOwnershipPhase.StartCommitted or TvAirExecutionOwnershipPhase.Recording or TvAirExecutionOwnershipPhase.CaptureFinished))
            throw new InvalidOperationException("source_successor_execution_changed");
        using var q=UnitCommand(c,t,"SELECT reservation_id FROM reservation_execution_bindings WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root ORDER BY ordinal;","source",owner,permit.Unit);
        using var r=q.ExecuteReader();var ids=new List<int>();while(r.Read())ids.Add(r.GetInt32(0));return ids.ToArray();
    }
}
public sealed partial class ReservationStore
{
    internal void ConfirmSourceSuccessorCancellation(string owner,TvAirSourceSuccessorCancellationCommand body,
        TvAirReservationCommandRequestDto request,Action<TvAirReservationCommandReceiptDto> committed)
    {
        TvAirSourceSuccessorCancellationContract.Validate(body);var plan=body.Plan;var permit=plan.Snapshot.Permit;
        if(request.Actor!=permit.Unit.AuthorityId||request.DatabaseEpoch!=permit.Unit.DatabaseEpoch)throw new ArgumentException("Source cancellation scope mismatch.");
        var prior=LookupReservationCommand(owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson);
        if(prior.State!="NotSubmitted"){committed(prior);return;}
        ValidateIncomingCommand(owner,request);
        var expected=plan.CancellationTargets.Select(m=>{
            var origin=plan.Snapshot.Members.Single(s=>s.OriginReservationId==m.ReservationId);
            var row=GetByIdPersisted(m.ReservationId)??throw new InvalidOperationException("source_successor_missing");
            if(row.DataVersion!=origin.OriginVersion)throw new InvalidOperationException("source_successor_version_changed");return row;
        }).ToArray();
        TvAirReservationCommandReceiptDto? receipt=null;
        var ids=plan.CancellationTargets.Select(m=>m.ReservationId).ToHashSet();
        if(!TryCancelReservationsAtomicCasCore(expected,null,out _,plan.SelectedOriginReservationId,
            _=>committed(receipt??throw new IOException("Source cancellation receipt missing.")),automaticSingle:plan.CancelSingle,
            prepareTransition:(c,t)=>{
                var roster=executionJournal.RequireSourceSuccessorScope(c,t,owner,permit);
                if(!roster.SequenceEqual(plan.Snapshot.Members.Select(m=>m.OriginReservationId)))throw new InvalidOperationException("source_successor_roster_changed");
                var current=InspectCancellationScope(c,t,roster,plan.SelectedOriginReservationId,plan.CancelSingle,requireAllUnstarted:false);
                if(!current.Targets.Select(m=>m.ReservationId).ToHashSet().SetEquals(ids)
                    ||!current.Affected.Select(m=>m.ReservationId).ToHashSet().SetEquals(ids))throw new InvalidOperationException("source_successor_topology_changed");
            },authorizeConfirmedCancellation:(c,t,id)=>ids.Contains(id)&&executionJournal.RequireSourceSuccessorScope(c,t,owner,permit).Contains(id),
            commitTransition:(c,t)=>{
                var result=new TvAirSourceCancellationOutcome(true,plan.SelectedOriginReservationId,expected.Select(m=>{
                    var row=GetByIdPersisted(m.Id,c,t)!;
                    if(row.Status!=ReservationStatus.Cancelled||row.DataVersion!=checked(m.DataVersion+1))throw new InvalidDataException("Source cancellation outcome changed.");
                    return new TvAirExecutionMember(row.Id,row.DataVersion);
                }).ToArray());
                receipt=commandJournal.ExecuteInTransaction(c,t,owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson,(_,_)=>JsonSerializer.Serialize(result));
                if(receipt.Replayed||receipt.State!="Completed")throw new InvalidOperationException("Source cancellation command raced.");
            }))throw new InvalidOperationException("source_successor_changed");
    }
}
public sealed partial class ReservationAllocationRouteService
{
    internal TvAirReservationCommandReceiptDto ConfirmSourceSuccessorCancellation(string owner,TvAirSourceSuccessorCancellationCommand body,TvAirReservationCommandRequestDto request)
    {
        var command=new SourceSuccessorCancellationTopologyCommand(owner,body,request);
        var result=Run(new("SourceCancellation","ConfirmScheduledSuccessor",SyncProgramRuleReservations:false,
            RefreshPreRecordEpgEntries:true,RefreshWakeTask:true,WakeRefreshMode:ReservationAllocationWakeRefreshMode.BoundedCoalesce,
            TopologyCommands:[command],RejectDeferredTopologyCommands:true));
        return command.Receipt??throw new IOException("Source successor cancellation not settled: "+result.Reason);
    }
    private sealed class SourceSuccessorCancellationTopologyCommand(string owner,TvAirSourceSuccessorCancellationCommand body,TvAirReservationCommandRequestDto request):ReservationTopologyCommand
    {
        internal TvAirReservationCommandReceiptDto? Receipt;
        internal override bool RequiresProjectionMetadata=>false;
        internal override bool IsRejected=>Receipt is null;
        internal override bool RequiresAllocationAfterCommit=>Receipt is {Replayed:false,State:"Completed"};
        internal override void Apply(ReservationStore store,bool featureEnabled,ReservationProjectionMetadataStore? metadataStore=null)
            =>store.ConfirmSourceSuccessorCancellation(owner,body,request,r=>Receipt=r);
    }
}
