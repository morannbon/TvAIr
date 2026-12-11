namespace TvAIrPlugin;

/// <summary>Read-only scope for an unstarted successor of a recording execution. Member IDs are origin IDs; versions belong to the receiver.</summary>
public sealed record TvAirIncomingCancellationPlan(TvAirIncomingExecutionUnitSnapshot Snapshot,int SelectedOriginReservationId,
    bool CancelSingle,IReadOnlyList<TvAirExecutionMember> CancellationTargets,IReadOnlyList<TvAirExecutionMember> AffectedMembers);
public static class TvAirIncomingCancellationPlanContract
{
    public static void Validate(TvAirIncomingCancellationPlan plan)
    {
        if(plan is null)throw new ArgumentException("Incoming cancellation plan missing.");
        TvAirIncomingExecutionUnitSnapshotContract.Validate(plan.Snapshot);
        var snapshot=plan.Snapshot;
        if(!snapshot.TopologyMatches||snapshot.State.Phase!=TvAirExecutionReceiverPhase.Recording)
            throw new ArgumentException("Incoming execution is not an unchanged recording unit.");
        var versions=snapshot.Members.ToDictionary(m=>m.OriginReservationId,m=>m.Version);
        bool Valid(IReadOnlyList<TvAirExecutionMember>? members)=>members is {Count:>0 and <=1000}
            &&members.All(m=>m is not null&&versions.TryGetValue(m.ReservationId,out var v)&&v==m.Version)
            &&members.Select(m=>m.ReservationId).Distinct().Count()==members.Count;
        if(!Valid(plan.CancellationTargets)||!Valid(plan.AffectedMembers)
            ||!plan.CancellationTargets.Any(m=>m.ReservationId==plan.SelectedOriginReservationId)
            ||plan.CancelSingle&&plan.CancellationTargets.Count!=1
            ||plan.CancellationTargets.Any(m=>!plan.AffectedMembers.Contains(m))
            ||plan.CancellationTargets.Any(m=>snapshot.Members.Single(s=>s.OriginReservationId==m.ReservationId)
                is not {Status:"scheduled",HasRecordingStarted:false,HasRecordingFinished:false}))
            throw new ArgumentException("Invalid incoming cancellation scope.");
    }
}
