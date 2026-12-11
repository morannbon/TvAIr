using Microsoft.Data.Sqlite;
using TvAIr.Core;
using TvAIrPlugin;

namespace TvAIr.Schedule;
internal sealed partial class ReservationExecutionJournal
{
    internal void RequireCancellationScope(SqliteConnection c,SqliteTransaction t,string owner,TvAirExecutionStartPermit permit)
    {
        CheckScope(c,t,"source",owner,permit.Unit.DatabaseEpoch,permit.Unit);
        var state=Read<TvAirExecutionOwnership>(c,t,"source",owner,permit.Unit);
        if(state.Unit!=permit.Unit||state.ExecutorId!=permit.ExecutorId||state.Generation!=permit.Generation
            ||state.StartNonce!=permit.StartNonce||state.Phase!=TvAirExecutionOwnershipPhase.StartCommitted)
            throw new InvalidOperationException("execution_cancellation_scope_not_committed_or_changed");
    }
    internal int[] ReadCancellationMembers(SqliteConnection c,SqliteTransaction t,string owner,TvAirExecutionStartPermit permit)
    {
        RequireCancellationScope(c,t,owner,permit);
        CheckTopology(c,t,"source",permit.Unit.RootReservationId);
        using var q=UnitCommand(c,t,"SELECT reservation_id,ordinal FROM reservation_execution_bindings WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root ORDER BY ordinal;","source",owner,permit.Unit);
        using var r=q.ExecuteReader();var ids=new List<int>();
        while(r.Read()){
            if(r.GetInt32(1)!=ids.Count||ids.Count>=1000)throw new InvalidDataException("Execution member order changed.");
            ids.Add(r.GetInt32(0));
        }
        if(ids.Count==0||ids[0]!=permit.Unit.RootReservationId)throw new InvalidDataException("Execution root changed.");
        return ids.ToArray();
    }
}
public sealed partial class ReservationStore
{
    internal TvAirExecutionCancellationPlan InspectExecutionCancellation(string owner,TvAirExecutionStartPermit permit,int selected,bool single)
    {
        TvAirExecutionManifestContract.ValidatePermit(permit);
        using var c=db.Open();using var t=c.BeginTransaction(deferred:false);
        var result=InspectExecutionCancellation(c,t,owner,permit,selected,single);t.Rollback();return result;
    }
    private TvAirExecutionCancellationPlan InspectExecutionCancellation(SqliteConnection c,SqliteTransaction t,string owner,TvAirExecutionStartPermit permit,int selected,bool single)
    {
        var ids=executionJournal.ReadCancellationMembers(c,t,owner,permit);
        var scope=InspectCancellationScope(c,t,ids,selected,single,requireAllUnstarted:true);
        return new(permit,selected,single,scope.Members,scope.Targets,scope.Affected);
    }
    private sealed record CancellationScope(IReadOnlyList<TvAirExecutionMember> Members,IReadOnlyList<TvAirExecutionMember> Targets,IReadOnlyList<TvAirExecutionMember> Affected);
    // Both before-launch source cancellation and receiving successor inspection use
    // the normal cancellation target/repair rules, in the caller's DB transaction.
    private CancellationScope InspectCancellationScope(SqliteConnection c,SqliteTransaction t,int[] ids,int selected,bool single,bool requireAllUnstarted)
    {
        var all=ids.ToDictionary(id=>id,id=>GetByIdPersisted(id,c,t));
        static bool Unstarted(Reservation? r)=>r is not null&&r.Status==ReservationStatus.Scheduled&&!r.RecordingStartedAt.HasValue&&!r.RecordingFinishedAt.HasValue;
        if(!ids.Contains(selected)||all.Values.Any(r=>r is null)||!Unstarted(all[selected])||requireAllUnstarted&&all.Values.Any(r=>!Unstarted(r)))
            throw new InvalidOperationException("execution_cancellation_members_not_unstarted");
        var targets=GetUserChainCancelTargets(c,t,selected,single);
        if(targets.Count==0||!targets.Any(r=>r.Id==selected)||targets.Any(r=>!ids.Contains(r.Id)))
            throw new InvalidOperationException("execution_cancellation_targets_outside_unit");
        if(targets.Any(r=>!Unstarted(r)))throw new InvalidOperationException("execution_cancellation_members_not_unstarted");
        IReadOnlyDictionary<int,Reservation>? initial=null;IReadOnlyList<Reservation> repaired=Array.Empty<Reservation>();
        var protectedIds=all.Values.Where(r=>!Unstarted(r)).Select(r=>r!.Id).ToHashSet();
        if(single&&!TryPrepareAutomaticCancellationRepair(c,t,selected,targets,protectedIds,out initial,out repaired,persist:false))
            throw new InvalidOperationException("execution_cancellation_repair_unavailable");
        var affected=targets.Concat(repaired.Select(r=>initial![r.Id])).DistinctBy(r=>r.Id).OrderBy(r=>r.Id).ToArray();
        if(affected.Any(r=>!ids.Contains(r.Id)))throw new InvalidOperationException("execution_cancellation_repair_outside_unit");
        static TvAirExecutionMember Member(Reservation r)=>new(r.Id,r.DataVersion);
        var result=new CancellationScope(ids.Select(id=>Member(all[id]!)).ToArray(),
            targets.Select(Member).ToArray(),affected.Select(Member).ToArray());
        return result;
    }

    internal TvAirIncomingCancellationPlan InspectIncomingCancellation(string owner,TvAirExecutionStartPermit permit,string epoch,int selectedOrigin,bool single)
    {
        using var c=db.Open();using var t=c.BeginTransaction(deferred:false);
        var result=ReadIncomingCancellation(c,t,owner,permit,epoch,selectedOrigin,single,out _);t.Rollback();return result;
    }
    private TvAirIncomingCancellationPlan ReadIncomingCancellation(SqliteConnection c,SqliteTransaction t,string owner,
        TvAirExecutionStartPermit permit,string epoch,int selectedOrigin,bool single,out IReadOnlyList<TvAirIncomingExecutionMapping> mappings)
    {
        var snapshot=executionJournal.ReadIncomingUnit(c,t,owner,permit,epoch,out mappings);
        if(snapshot.State.Phase!=TvAirExecutionReceiverPhase.Recording||!snapshot.TopologyMatches)
            throw new InvalidOperationException("incoming_cancellation_execution_not_recording_or_changed");
        var selected=mappings.SingleOrDefault(m=>m.OriginId==selectedOrigin)
            ??throw new InvalidOperationException("incoming_cancellation_target_outside_unit");
        var scope=InspectCancellationScope(c,t,mappings.Select(m=>m.LocalId).ToArray(),selected.LocalId,single,requireAllUnstarted:false);
        var origins=mappings.ToDictionary(m=>m.LocalId,m=>m.OriginId);
        TvAirExecutionMember Origin(TvAirExecutionMember member)=>new(origins[member.ReservationId],member.Version);
        var result=new TvAirIncomingCancellationPlan(snapshot,selectedOrigin,single,scope.Targets.Select(Origin).ToArray(),scope.Affected.Select(Origin).ToArray());
        TvAirIncomingCancellationPlanContract.Validate(result);return result;
    }
}
