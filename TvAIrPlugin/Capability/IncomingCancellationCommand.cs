namespace TvAIrPlugin;

/// <summary>Cancel unstarted programmes without splitting the accepted execution. Completion is not a capture-closure proof.</summary>
public sealed record TvAirIncomingCancellationCommand(string Control,TvAirIncomingCancellationPlan Plan);
public sealed record TvAirIncomingCancellationOutcome(TvAirExecutionStartPermit Permit,string DestinationDatabaseEpoch,
    int SelectedOriginReservationId,IReadOnlyList<TvAirExecutionMember> CancelledMembers);
public static class TvAirIncomingCancellationCommandContract
{
    public const string Operation="CancelScheduledSuccessor";
    public static void Validate(TvAirIncomingCancellationCommand value)
    {
        if(value is null||value.Control!=Operation)throw new ArgumentException("Invalid incoming cancellation command.");
        TvAirIncomingCancellationPlanContract.Validate(value.Plan);
        if(!value.Plan.AffectedMembers.OrderBy(m=>m.ReservationId).SequenceEqual(value.Plan.CancellationTargets.OrderBy(m=>m.ReservationId)))
            throw new InvalidOperationException("incoming_cancellation_requires_execution_split");
    }
}
