namespace TvAIrPlugin;

public sealed record TvAirSourceCancellationCommand(string Control,TvAirExecutionCancellationPlan Plan,TvAirExecutionStartProof NoStartProof);
public sealed record TvAirSourceCancellationOutcome(bool Cancelled,int SelectedReservationId,IReadOnlyList<TvAirExecutionMember> CancelledMembers);
public static class TvAirSourceCancellationContract
{
    public const string Operation="CancelAfterNoStart";
    public static void Validate(TvAirSourceCancellationCommand command)
    {
        if(command is null||command.Control!=Operation||command.Plan is not {} plan||plan.Permit is null||command.NoStartProof is not {} proof)
            throw new ArgumentException("Invalid source cancellation command.");
        TvAirExecutionManifestContract.ValidatePermit(plan.Permit);var permit=plan.Permit;
        bool Members(IReadOnlyList<TvAirExecutionMember>? rows)=>rows is {Count:>0 and <=1000}&&rows.All(r=>r is not null&&r.ReservationId>0&&r.Version>=0)
            &&rows.Select(r=>r.ReservationId).Distinct().Count()==rows.Count;
        if(proof.Unit!=permit.Unit||proof.ExecutorId!=permit.ExecutorId||proof.Generation!=permit.Generation||proof.StartNonce!=permit.StartNonce
            ||proof.Outcome!=TvAirExecutionStartOutcome.RejectedBeforeStart||!Members(plan.Members)||!Members(plan.CancellationTargets)||!Members(plan.AffectedMembers)
            ||!plan.Members.Any(r=>r.ReservationId==permit.Unit.RootReservationId)
            ||!plan.CancellationTargets.Any(r=>r.ReservationId==plan.SelectedReservationId)
            ||plan.CancellationTargets.Any(r=>!plan.AffectedMembers.Contains(r))||plan.AffectedMembers.Any(r=>!plan.Members.Contains(r)))
            throw new ArgumentException("Source cancellation lacks matching plan and no-start proof.");
    }
}
