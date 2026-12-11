namespace TvAIrPlugin;

/// <summary>Resolve an origin programme under an exact start permit. This is a read, not control acceptance or completion.</summary>
public sealed record TvAirIncomingExecutionTargetQuery(TvAirExecutionStartPermit Permit,string DestinationDatabaseEpoch,int OriginReservationId);
/// <summary>Version and status belong to the receiving Host. Its local reservation number is never a caller-supplied target.</summary>
public sealed record TvAirIncomingExecutionTargetSnapshot(TvAirIncomingExecutionTargetQuery Query,long Version,string Status,bool IsEnabled,TvAirExecutionReceiverPhase Phase);
public static class TvAirIncomingExecutionTargetContract
{
    public static void Validate(TvAirIncomingExecutionTargetQuery query)
    {
        if(query is null||query.Permit is not {} permit||permit.Unit is null||query.OriginReservationId<=0
            ||!TvAirExecutionReceiverContract.Prepare(null,permit.Unit,permit.ExecutorId,permit.Generation).Accepted
            ||!Guid.TryParseExact(query.DestinationDatabaseEpoch,"D",out var epoch)||epoch==Guid.Empty
            ||!Guid.TryParseExact(permit.StartNonce,"D",out var nonce)||nonce==Guid.Empty)
            throw new ArgumentException("Invalid incoming execution target query.");
    }
}
