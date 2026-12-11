namespace TvAIrPlugin;

/// <summary>Read-only canonical cancellation scope. This is neither acceptance nor a no-start proof.</summary>
public sealed record TvAirExecutionCancellationPlan(TvAirExecutionStartPermit Permit,int SelectedReservationId,bool CancelSingle,
    IReadOnlyList<TvAirExecutionMember> Members,IReadOnlyList<TvAirExecutionMember> CancellationTargets,
    IReadOnlyList<TvAirExecutionMember> AffectedMembers);
