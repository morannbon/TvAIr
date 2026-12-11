namespace TvAIrPlugin;

/// <summary>Read-only receiving Host facts. Does not execute control or manufacture launch/closure evidence.</summary>
public sealed record TvAirIncomingExecutionUnitSnapshot(TvAirExecutionStartPermit Permit,string DestinationDatabaseEpoch,
    TvAirExecutionReceiverState State,bool SharedCapture,bool TopologyMatches,string LaunchWitness,
    IReadOnlyList<TvAirIncomingExecutionMemberSnapshot> Members);
/// <summary>Origin identity and admission version differ from the receiving Host's current version.</summary>
public sealed record TvAirIncomingExecutionMemberSnapshot(int OriginReservationId,long OriginVersion,long Version,string Status,
    bool IsEnabled,bool IsUserChain,int? PreviousOriginReservationId,int? RootOriginReservationId,bool HasRecordingStarted,bool HasRecordingFinished);
public static class TvAirIncomingExecutionUnitSnapshotContract
{
    public static void Validate(TvAirIncomingExecutionUnitSnapshot value)
    {
        if(value is null||value.Permit?.Unit is null||value.State is null)throw new ArgumentException("Incoming unit snapshot missing.");
        TvAirIncomingExecutionTargetContract.Validate(new(value.Permit,value.DestinationDatabaseEpoch,value.Permit.Unit.RootReservationId));
        TvAirExecutionReceiverContract.Validate(value.State);
        if(value.State.Unit!=value.Permit.Unit||value.State.ExecutorId!=value.Permit.ExecutorId||value.State.Generation!=value.Permit.Generation
            ||value.State.StartNonce!=value.Permit.StartNonce||value.State.Phase is TvAirExecutionReceiverPhase.Unknown or TvAirExecutionReceiverPhase.Prepared
            ||value.LaunchWitness is not ("none" or "claimed" or "attempted" or "rejected")
            ||value.Members is not {Count:>0 and <=1000}||!value.SharedCapture&&value.Members.Count!=1
            ||value.Members.Any(m=>m is null||m.OriginReservationId<=0||m.OriginVersion<0||m.Version<=0||string.IsNullOrWhiteSpace(m.Status)||m.Status.Length>64)
            ||value.Members.Select(m=>m.OriginReservationId).Distinct().Count()!=value.Members.Count
            ||value.Members[0].OriginReservationId!=value.Permit.Unit.RootReservationId)
            throw new ArgumentException("Invalid incoming unit snapshot.");
        var ids=value.Members.Select(m=>m.OriginReservationId).ToHashSet();
        if(value.Members.Any(m=>m.PreviousOriginReservationId is {} previous&&!ids.Contains(previous)
            ||m.RootOriginReservationId is {} root&&!ids.Contains(root)))throw new ArgumentException("Incoming topology outside unit.");
    }
}
