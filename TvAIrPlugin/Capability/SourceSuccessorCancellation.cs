namespace TvAIrPlugin;

/// <summary>Reflect a receiving Host's committed successor cancellation. Does not release capture ownership.</summary>
public sealed record TvAirSourceSuccessorCancellationCommand(string Control,TvAirIncomingCancellationPlan Plan,
    TvAirIncomingCancellationOutcome Outcome);
public static class TvAirSourceSuccessorCancellationContract
{
    public const string Operation="ConfirmScheduledSuccessorCancellation";
    public static void Validate(TvAirSourceSuccessorCancellationCommand value)
    {
        if(value is null||value.Control!=Operation)throw new ArgumentException("Invalid source successor cancellation.");
        TvAirIncomingCancellationCommandContract.Validate(new(TvAirIncomingCancellationCommandContract.Operation,value.Plan));
        var p=value.Plan;var o=value.Outcome;
        if(o is null||o.Permit!=p.Snapshot.Permit||o.DestinationDatabaseEpoch!=p.Snapshot.DestinationDatabaseEpoch
            ||o.SelectedOriginReservationId!=p.SelectedOriginReservationId||o.CancelledMembers is null
            ||!o.CancelledMembers.OrderBy(m=>m.ReservationId).SequenceEqual(p.CancellationTargets.Select(m=>
                new TvAirExecutionMember(m.ReservationId,checked(m.Version+1))).OrderBy(m=>m.ReservationId)))
            throw new ArgumentException("Successor outcome does not match the committed plan.");
    }
}
