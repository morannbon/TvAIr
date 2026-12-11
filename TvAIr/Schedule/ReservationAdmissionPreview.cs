using TvAIr.Core;

namespace TvAIr.Schedule;

internal sealed record ReservationAdmissionRow(int Id, long DataVersion, string TunerName, bool Conflicted);
internal sealed record ReservationAdmissionPreview(
    bool CanAdmit, bool RetryRequired, string Reason,
    string ReservationSnapshotVersion, long TunerSnapshotVersion,
    IReadOnlyList<ReservationAdmissionRow> Rows, IReadOnlyList<int> DisplacedReservationIds);

public sealed partial class ReservationStore
{
    // A preview uses exactly the normal FinalConflictPlan. It never commits its
    // temporary enabled intent or publishes allocation/EPG/Wake changes.
    internal ReservationAdmissionPreview PreviewReservationAdmission(
        IReadOnlyDictionary<int, long> expectedVersions,
        IReadOnlyList<TunerProfile> tunerProfiles, bool laterProgramPriority,
        bool continuousChainPlanning, bool configuredChainFeatureEnabled, int postEndMarginSeconds,
        Tuner.TunerPool? tunerPool, int preStartMarginSeconds,
        IReadOnlySet<int> activeSharedCaptureRootIds)
    {
        if (expectedVersions.Count == 0 || expectedVersions.Any(x => x.Key <= 0 || x.Value < 0))
            throw new ArgumentException("A nonempty, versioned reservation selection is required.", nameof(expectedVersions));
        var probe = new AllocationAdmissionProbe(new Dictionary<int, long>(expectedVersions));
        var evaluation = EvaluateAllocationCore(tunerProfiles, laterProgramPriority, continuousChainPlanning,
            configuredChainFeatureEnabled, postEndMarginSeconds, tunerPool, preStartMarginSeconds,
            activeSharedCaptureRootIds, probe);
        return new(probe.CanAdmit && !evaluation.RetryRequired, evaluation.RetryRequired,
            evaluation.Reason == "admission_preview" ? probe.Reason : evaluation.Reason,
            evaluation.ReservationSnapshotVersion, evaluation.TunerSnapshotVersion, probe.Rows, probe.Displaced);
    }

    private sealed class AllocationAdmissionProbe(IReadOnlyDictionary<int, long> expectedVersions,
        IReadOnlyList<Reservation>? incoming = null, AllocationSnapshotToken? requiredSnapshot = null,
        long? requiredIdentityHighWater = null, IncomingAllocationCommit? commit = null)
    {
        public IncomingAllocationCommit? Commit=>commit;
        public bool MatchesSnapshot(AllocationSnapshotToken current)=>requiredSnapshot is null||requiredSnapshot==current;
        public bool RequiresIdentityCheck=>requiredIdentityHighWater.HasValue;
        public bool MatchesIdentityHighWater(long current)=>requiredIdentityHighWater is null||requiredIdentityHighWater==current;
        public bool HasIncoming=>incoming is not null;
        public Reservation? FindIncoming(int id)=>incoming?.FirstOrDefault(r=>r.Id==id)?.SnapshotForChainRequest();
        public bool AddIncomingToChainGraph(IDictionary<int,Reservation> rows)
        {
            if(incoming is null)return true;
            foreach(var row in incoming)if(!rows.TryAdd(row.Id,row.SnapshotForChainRequest()))return false;
            return true;
        }
        private readonly Dictionary<int, (bool Enabled, bool Conflicted)> previous = new();
        public bool CanAdmit { get; private set; }
        public string Reason { get; private set; } = "admission_not_evaluated";
        public IReadOnlyList<ReservationAdmissionRow> Rows { get; private set; } = [];
        public IReadOnlyList<int> Displaced { get; private set; } = [];

        public bool Prepare(List<Reservation> scheduled)
        {
            var byId = scheduled.ToDictionary(x => x.Id);
            if(incoming is not null){
                foreach(var row in incoming){
                    var copy=row.SnapshotForChainRequest();
                    if(!byId.TryAdd(copy.Id,copy))return false;
                    scheduled.Add(copy);
                }
            }
            foreach (var pair in expectedVersions)
                if (!byId.TryGetValue(pair.Key, out var row) || row.DataVersion != pair.Value
                    || row.Source == ReservationSource.Epg || row.RecordingStartedAt.HasValue
                    || row.EndTime <= row.StartTime)
                    return false;
            foreach (var row in scheduled) previous.Add(row.Id, (row.IsEnabled, row.IsConflicted));
            ApplyEnabledIntent(scheduled);
            return true;
        }

        public void ApplyEnabledIntent(IEnumerable<Reservation> rows)
        {
            foreach (var row in rows)
                if (expectedVersions.ContainsKey(row.Id)) row.IsEnabled = true;
        }

        public void Complete(IReadOnlyList<Reservation> scheduled, IReadOnlySet<int> included,
            IReadOnlyList<AllocationRowUpdate> updates)
        {
            var changes = updates.ToDictionary(x => x.Id);
            ReservationAdmissionRow Project(Reservation row)
            {
                changes.TryGetValue(row.Id, out var update);
                return new(row.Id, row.DataVersion, update?.TunerName ?? row.TunerName,
                    update?.Conflicted ?? row.IsConflicted);
            }
            Rows = scheduled.Where(x => expectedVersions.ContainsKey(x.Id)).Select(Project).OrderBy(x => x.Id).ToArray();
            Displaced = scheduled.Where(x => !expectedVersions.ContainsKey(x.Id)
                && previous[x.Id].Enabled && !previous[x.Id].Conflicted && Project(x).Conflicted)
                .Select(x => x.Id).Order().ToArray();
            CanAdmit = Rows.Count == expectedVersions.Count && Rows.All(x => included.Contains(x.Id)
                && !x.Conflicted && !string.IsNullOrWhiteSpace(x.TunerName)) && Displaced.Count == 0;
            Reason = CanAdmit ? "available" : Displaced.Count > 0 ? "would_displace_existing_reservation" : "unavailable";
        }
    }
}
