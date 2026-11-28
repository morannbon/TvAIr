using TvAIr.Core;

namespace TvAIr.Schedule;

// Time observations enter through the existing allocation owner, including runtime publication.
public sealed class ObservedChainTimeCommand(IReadOnlyList<Reservation> expected,
    IReadOnlyList<EpgEvent> observed, int activeOwner) : ReservationTopologyCommand
{
    private ReservationScheduler? scheduler;
    public bool? Applied { get; private set; }
    public bool Changed { get; private set; }
    public bool Published { get; private set; }
    internal override bool RequiresProjectionMetadata => false;
    internal override bool IsRejected => Applied == false;
    internal override bool RequiresRuntimeReconciliation => true;
    internal override bool RequiresAllocationAfterCommit => Applied == true && Changed;
    // Uncommitted observations are refreshed by the next follow pass, never accumulated.
    internal override bool RetainIfUnexecuted => Applied == true && !Published;
    internal override string? DeferredReason => Applied is null || Applied == true && !Published
        ? "observed_chain_time_publication_pending" : null;
    internal override void PrepareSchedulerContext(ReservationScheduler value) => scheduler = value;
    internal override void Apply(ReservationStore store, bool featureEnabled,
        ReservationProjectionMetadataStore? metadataStore = null)
    {
        if (Applied is null)
            scheduler!.ExecuteObservedChainTimeCore(store, expected, observed, activeOwner,
                (applied, changed) => { Applied = applied; Changed = changed; });
        ReconcileRuntime(scheduler!);
    }
    internal override void ReconcileRuntime(ReservationScheduler value)
    {
        if (Applied == true && !Published)
            Published = value.PublishObservedChainTimes(activeOwner);
    }
}
