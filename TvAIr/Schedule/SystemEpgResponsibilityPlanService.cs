using TvAIr.Core;
using TvAIr.Epg;
using TvAIr.Tuner;
using TvAIr.Channel;

namespace TvAIr.Schedule;

/// <summary>
/// ①は3時間以内の対象予約、②は①がない放送波の先頭一件。担当は各チューナーに一件だけ。
/// 共通割当ルートが子予約の登録後に担当を確定する。読み取りは担当を更新しない。
/// ③④は①②を持たないチューナーへ割り当て、定時EPGの配置正本はEpgSchedulerを使う。
/// 物理占有予定は実行時と同じ候補選択を使い、実行中は取得済みリースを優先する。
/// </summary>
public sealed class SystemEpgResponsibilityPlanService
{
    public static bool IsPreRecordEnabled(IniSettingsService settings) => settings.EpgPreRecordMinutes > 0;

    private readonly object _dailyGate = new();
    private readonly Dictionary<DateTime, DailyEpgRunState> _dailyStates = new();
    private readonly IniSettingsService _ini;
    private readonly Database _db;
    private readonly ReservationStore _store;
    private readonly ReservationAllocationRouteService _allocationRoute;
    private readonly object _ownershipGate = new();
    private DateTime? _lastCommittedEvaluationTime;
    internal DateTime? LastCommittedEvaluationTime
    {
        get { lock (_ownershipGate) return _lastCommittedEvaluationTime; }
    }

    // EpgScheduler alone plans/commits Daily. Responsibility selection consumes that same state.
    internal void UpdateDailyState(DailyEpgRunState state)
    {
        lock (_dailyGate)
        {
            foreach (var date in _dailyStates.Keys.Where(d => d < DateTime.Today || d > DateTime.Today.AddDays(1)).ToArray())
                _dailyStates.Remove(date);
            // 翌日の暫定表示は当日terminal後にだけ必要。取得深度変更で当日が
            // 正式Plannedに戻った場合、既存の翌日表示を同時に退役させる。
            if (state.Date.Date == DateTime.Today && state.State == DailyEpgRunPhase.Planned)
            {
                foreach (var future in _dailyStates.Keys.Where(d => d > state.Date.Date).ToArray())
                    _dailyStates.Remove(future);
            }
            _dailyStates[state.Date.Date] = state;
        }
    }

    private SystemEpgDailyResponsibility? GetDailyResponsibility(DateTime now)
    {
        if (!_ini.EpgEnabled) return null;
        lock (_dailyGate)
        {
            var state = _dailyStates.Values
                .Where(s => s.Date.Date >= now.Date && s.Config.Enabled
                    && s.Config.CanonicalHour == _ini.EpgHour && s.Config.CanonicalMinute == _ini.EpgMinute
                    && s.Config.Depth == SettingsDefaults.NormalizeEpgDepth(_ini.EpgDepth)
                    && s.State is DailyEpgRunPhase.Planned or DailyEpgRunPhase.Running)
                .OrderBy(s => s.Date).FirstOrDefault();
            if (state is null) return null;
            var pending = state.Placement == DailyEpgPlacementState.Unplaced;
            return new(state.CanonicalStart, state.PlannedStart, state.PlannedEnd, state.MovementDeadline, pending, state.State == DailyEpgRunPhase.Running);
        }
    }
    private readonly IReadOnlyList<TunerProfile> _tunerProfiles;
    private readonly ChannelServiceAccessPolicy _serviceAccess;

    public SystemEpgResponsibilityPlanService(
        IniSettingsService ini,
        IReadOnlyList<TunerProfile> tunerProfiles,
        ChannelServiceAccessPolicy serviceAccess,
        Database db,
        ReservationStore store,
        ReservationAllocationRouteService allocationRoute)
    {
        _db = db;
        _store = store;
        _allocationRoute = allocationRoute;
        _ini = ini;
        _tunerProfiles = tunerProfiles;
        _serviceAccess = serviceAccess;
    }

    private IReadOnlySet<int> GetOperationalChainChildIds()
        => _store.GetPreRecordCoveredChainChildIds(_ini.UserChainRecordingEnabled,
            _allocationRoute.GetActiveSharedCaptureChainRootIds());

    // All consumers (reservation list and wake planning included) read the last
    // committed logical owners. Reading must never allocate or delete an owner.
    public SystemEpgResponsibilityPlan Build(IReadOnlyList<Reservation> reservations, DateTime now)
        => BuildCore(reservations, now, advanceOwnership: false);

    // Calculation never mutates SQLite. The common allocation route alone
    // prepares a proposed ownership set and publishes it after its PreRec
    // reservation rows have converged.
    internal SystemEpgResponsibilityPlan Prepare(IReadOnlyList<Reservation> reservations, DateTime now)
        => BuildCore(reservations, now, advanceOwnership: true) with { EvaluatedAt = now };

    internal bool Publish(SystemEpgResponsibilityPlan prepared)
    {
        if (!prepared.IsPrepared)
            throw new InvalidOperationException("Only a prepared System EPG plan can be published.");

        lock (_ownershipGate)
        {
            using var con = _db.Open();
            using var tx = con.BeginTransaction();
            var prior = new Dictionary<int, (string Group, string Tuner, bool Feasible)>();
            using (var cmd = con.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT priority_name, group_name, parent_reservation_id, is_feasible FROM system_epg_priority_ownership";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    prior[reader.GetInt32(2)] = (reader.GetString(1), reader.GetString(0), reader.GetBoolean(3));
            }
            var owners = prepared.ProposedOwners;
            var changed = false;
            // Delete changed owners before insert, so UNIQUE(parent_id) is
            // preserved when a completed priority advances to a new parent.
            foreach (var previous in prior)
            {
                if (owners.TryGetValue(previous.Key, out var current) && current == previous.Value)
                    continue;
                using var cmd = con.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM system_epg_priority_ownership WHERE parent_reservation_id=$parent";
                cmd.Parameters.AddWithValue("$parent", previous.Key);
                changed |= cmd.ExecuteNonQuery() != 0;
            }
            foreach (var current in owners)
            {
                if (prior.TryGetValue(current.Key, out var previous) && previous == current.Value)
                    continue;
                using var cmd = con.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO system_epg_priority_ownership(priority_name,group_name,parent_reservation_id,is_feasible) VALUES ($name,$group,$parent,$feasible)";
                cmd.Parameters.AddWithValue("$name", current.Value.Tuner);
                cmd.Parameters.AddWithValue("$group", current.Value.Group);
                cmd.Parameters.AddWithValue("$parent", current.Key);
                cmd.Parameters.AddWithValue("$feasible", current.Value.Feasible);
                changed |= cmd.ExecuteNonQuery() != 0;
            }
            tx.Commit();
            _lastCommittedEvaluationTime = prepared.EvaluatedAt;
            return changed;
        }
    }

    // A reader must not observe ownership saved before its executable PreRec rows
    // have been registered/retired. This is a synchronization gate, not a second
    // responsibility store; SQLite remains the only persisted ownership source.
    public T ReadCommitted<T>(Func<T> reader)
    {
        lock (_ownershipGate) return reader();
    }

    internal T CommitWithReservationProjection<T>(Func<T> writer)
    {
        lock (_ownershipGate) return writer();
    }

    private SystemEpgResponsibilityPlan BuildCore(
        IReadOnlyList<Reservation> reservations, DateTime now, bool advanceOwnership)
    {
        var localScheduled=_store.ForLocalExecution(reservations.Where(r=>r.Status==ReservationStatus.Scheduled).ToArray()).Select(r=>r.Id).ToHashSet();
        reservations=reservations.Where(r=>r.Status!=ReservationStatus.Scheduled||localScheduled.Contains(r.Id)).ToArray();
        var recordingTuners = _tunerProfiles
            .Where(t => !string.Equals(IniSettingsService.NormalizeTunerRole(t.Role), "Viewing", StringComparison.OrdinalIgnoreCase))
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(t => NormalizeGroup(t.Group), StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => LogicalPriorityOrder(t.Name))
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var daily = GetDailyResponsibility(now);
        var nextDailyStart = daily?.Start ?? ResolveNextDailyStart(now);
        if (recordingTuners.Count == 0)
        {
            // Empty ownership is committed only after executable PreRec rows are reconciled.
            return new SystemEpgResponsibilityPlan(
                Array.Empty<SystemEpgPreRecordResponsibility>(),
                recordingTuners,
                nextDailyStart,
                Array.Empty<string>(), daily) { IsPrepared = advanceOwnership };
        }

        if (!IsPreRecordEnabled(_ini))
        {
            // Empty ownership is committed only after executable PreRec rows are reconciled.
            var allDailyFallbackTuners = _ini.EpgEnabled
                ? recordingTuners.Select(t => t.Name).ToArray()
                : Array.Empty<string>();
            return new SystemEpgResponsibilityPlan(
                Array.Empty<SystemEpgPreRecordResponsibility>(),
                recordingTuners,
                nextDailyStart,
                allDailyFallbackTuners, daily) { IsPrepared = advanceOwnership };
        }

        var preMin = SettingsDefaults.ResolveEnabledEpgPreRecordMinutes(_ini.EpgPreRecordMinutes);
        var duration = TimeSpan.FromMinutes(Math.Max(1,
            (int)Math.Ceiling(EpgDurationPolicy.BaseSecondsForDepth(_ini.EpgDepth) / 60.0)));

        var completedParents = reservations
            .Where(IsPreRecordRow)
            .Where(r => r.Status == ReservationStatus.Completed)
            .Where(r => r.SourceRuleId.HasValue)
            .Select(r => r.SourceRuleId!.Value)
            .ToHashSet();

        var activeIntentParents = reservations
            .Where(IsPreRecordRow)
            .Where(r => r.Status is ReservationStatus.Scheduled or ReservationStatus.Recording)
            .Where(r => r.SourceRuleId.HasValue)
            .Where(r => r.Status == ReservationStatus.Recording || (r.StartTime <= now && r.EndTime > now))
            .Select(r => r.SourceRuleId!.Value)
            .ToHashSet();

        var channelSnapshot = _serviceAccess.Capture();
        var operationalChainChildren = GetOperationalChainChildIds();
        var candidates = reservations
            .Where(r => r.Source is ReservationSource.Manual or ReservationSource.KeywordSearch or ReservationSource.Keyword)
            .Where(r => r.Status == ReservationStatus.Scheduled)
            .Where(r => r.IsEnabled && !r.IsConflicted)
            .Where(r => !operationalChainChildren.Contains(r.Id))
            .Where(r => !completedParents.Contains(r.Id))
            .Select(r =>
            {
                var group = NormalizeGroup(channelSnapshot.ResolveSchedulingGroup(r, recordingTuners));
                var start = r.StartTime.AddMinutes(-preMin);
                var end = start.Add(duration);
                return new ParentWindow(
                    r,
                    group,
                    start,
                    end,
                    activeIntentParents.Contains(r.Id));
            })
            .Where(x => !string.IsNullOrWhiteSpace(x.Group))
            .Where(x => channelSnapshot.IsOperationalForRecording(x.Parent, recordingTuners))
            .Where(x => x.IsActiveIntent || x.Start > now)
            .ToList();

        if (candidates.Count == 0)
        {
            // No outstanding PreRec responsibility remains. Retire its persisted
            // owners as one canonical update rather than reviving stale ownership.
            // Empty ownership is committed only after executable PreRec rows are reconciled.
            var noCandidateDailyFallbackTuners = _ini.EpgEnabled
                ? recordingTuners.Select(t => t.Name).ToArray()
                : Array.Empty<string>();
            return new SystemEpgResponsibilityPlan(
                Array.Empty<SystemEpgPreRecordResponsibility>(),
                recordingTuners,
                nextDailyStart,
                noCandidateDailyFallbackTuners, daily) { IsPrepared = advanceOwnership };
        }

        var nearHorizon = now.AddHours(3);
        var selected = new List<SystemEpgPreRecordResponsibility>();

        Dictionary<int, (string Group, string Tuner, bool Feasible)>? proposed = null;
        lock (_ownershipGate)
        {
            var prior = new Dictionary<int, (string Group, string Tuner, bool Feasible)>();
            using (var con = _db.Open())
            using (var cmd = con.CreateCommand())
            {
                cmd.CommandText = "SELECT priority_name, group_name, parent_reservation_id, is_feasible FROM system_epg_priority_ownership";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    prior[reader.GetInt32(2)] = (reader.GetString(1), reader.GetString(0), reader.GetBoolean(3));
            }
            var owners = new Dictionary<int, (string Group, string Tuner, bool Feasible)>();
            var slots = _allocationRoute.GetPreRecordTunerSlots();
            var planned = new List<Reservation>();
            var assignedPriorities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var assignedParents = new Dictionary<string, ParentWindow>(StringComparer.OrdinalIgnoreCase);
            var targets = candidates.GroupBy(x => x.Group, StringComparer.OrdinalIgnoreCase)
                .SelectMany(g => {
                    var near = g.Where(x => x.IsActiveIntent || x.Parent.StartTime <= nearHorizon).ToArray();
                    return near.Length > 0 ? near : g.OrderBy(x => x.Parent.StartTime).ThenBy(x => x.Parent.Id).Take(1);
                }).OrderByDescending(x => x.IsActiveIntent).ThenBy(x => x.Start).ThenBy(x => x.Parent.Id);
            foreach (var candidate in targets)
            {
                if (daily?.IsRunning == true || !CanOwnPreRecordBeforeDaily(candidate, daily)) continue;
                var child = reservations.FirstOrDefault(r => IsPreRecordRow(r)
                    && r.SourceRuleId == candidate.Parent.Id
                    && (r.Status is ReservationStatus.Scheduled or ReservationStatus.Recording)
                    && (r.Status == ReservationStatus.Recording || r.EndTime > now));
                if (!advanceOwnership && (child is null || !prior.ContainsKey(candidate.Parent.Id))) continue;
                var active = child is null ? null : _allocationRoute.GetActivePreRecordTunerName(child.Id);
                string tuner;
                bool feasible;
                if (!advanceOwnership)
                {
                    tuner = active ?? prior[candidate.Parent.Id].Tuner;
                    feasible = active is not null || prior[candidate.Parent.Id].Feasible;
                }
                else
                {
                    // A near-window transition is eligibility, not a second responsibility on one tuner.
                    // Wait for the preceding responsibility when both recording slots are disjoint
                    // and its complete confirmation window ends before this configured PreRec start.
                    if (active is null && !string.IsNullOrWhiteSpace(candidate.Parent.TunerName)
                        && assignedParents.TryGetValue(candidate.Parent.TunerName, out var preceding)
                        && preceding.End <= candidate.Start
                        && preceding.Parent.EndTime.AddSeconds(_ini.PostEndMarginSeconds)
                            <= candidate.Parent.StartTime.AddSeconds(-_ini.PreStartMarginSeconds))
                        continue;
                    var safeCandidates = PreRecordTunerSelection.Candidates(candidate.Parent, candidate.Start,
                        new[] { candidate.End, candidate.Parent.StartTime.AddSeconds(-_ini.PreStartMarginSeconds - PreRecordTunerSelection.StopBeforeRecordingDueSeconds) }.Min(), now,
                        slots, reservations.Where(r => r.Source != ReservationSource.Epg).Concat(planned).ToArray(),
                        _ini.PreStartMarginSeconds, _ini.PostEndMarginSeconds,
                        slot => ChannelServiceAccessSnapshot.SupportsGroup(slot.Group, candidate.Group)
                            && recordingTuners.Any(t => t.Name.Equals(slot.Name, StringComparison.OrdinalIgnoreCase)
                                && channelSnapshot.CanTune(t, candidate.Parent)), assignedPriorities);
                    // Reevaluate unstarted owners against the recording preference on every common-route commit.
                    var safe = safeCandidates.FirstOrDefault();
                    // A responsibility remains pending when no physical slot is currently feasible.
                    // It must not claim another tuner's Daily responsibility or disappear.
                    tuner = active ?? safe?.Slot.Name
                        ?? recordingTuners.Where(t => !assignedPriorities.Contains(t.Name)
                            && channelSnapshot.CanTune(t, candidate.Parent))
                            .OrderByDescending(t => t.Name.Equals(candidate.Parent.TunerName, StringComparison.OrdinalIgnoreCase))
                            .Select(t => t.Name).FirstOrDefault() ?? "";
                    feasible = active is not null || safe is not null;
                }
                if (string.IsNullOrWhiteSpace(tuner) || !recordingTuners.Any(t =>
                    t.Name.Equals(tuner, StringComparison.OrdinalIgnoreCase) && channelSnapshot.CanTune(t, candidate.Parent))
                    || !assignedPriorities.Add(tuner)) continue;
                owners[candidate.Parent.Id] = (candidate.Group, tuner, feasible);
                assignedParents[tuner] = candidate;
                selected.Add(new(candidate.Parent.Id, candidate.Group, candidate.Start, candidate.End, tuner) { HasPhysicalPlan = feasible });
                if (feasible) planned.Add(new Reservation { Id = -candidate.Parent.Id, Source=ReservationSource.Epg,
                    Intent=ReservationIntent.SystemPreRecordEpg, SourceRuleId=candidate.Parent.Id,
                    TunerName=tuner, StartTime=candidate.Start, EndTime=candidate.End,
                    Status=ReservationStatus.Scheduled, IsEnabled=true });
            }
            if (advanceOwnership) proposed = owners;
        }

        var preRecordPriorityNames = selected
            .Select(x => x.PriorityName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dailyFallbackTuners = _ini.EpgEnabled
            ? recordingTuners
                .Where(t => !preRecordPriorityNames.Contains(t.Name))
                .Select(t => t.Name)
                .ToArray()
            : Array.Empty<string>();

        return new SystemEpgResponsibilityPlan(
            selected
                .OrderBy(x => NormalizeGroup(x.Group), StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => LogicalPriorityOrder(x.PriorityName))
                .ThenBy(x => x.Start)
                .ThenBy(x => x.ParentReservationId)
                .ToList(),
            recordingTuners,
            nextDailyStart,
            dailyFallbackTuners, daily)
        {
            IsPrepared = advanceOwnership,
            ProposedOwners = proposed ?? new Dictionary<int, (string Group, string Tuner, bool Feasible)>()
        };
    }

    // Daily placement is the sole scheduling authority. A missing projection row
    // must not convert an occupied Daily slot into an available PreRec slot.
    // Daily reservation integrity is checked at the projection boundary.
    private static bool CanOwnPreRecordBeforeDaily(
        ParentWindow candidate,
        SystemEpgDailyResponsibility? daily)
    {
        if (daily is not { IsPending: false, Start: not null, End: not null })
            return true;

        // A running PreRec intent is not interrupted by a planning refresh.
        if (candidate.IsActiveIntent)
            return true;

        if (daily.IsRunning)
            return false;

        // PreRec may run only when its complete interval precedes Daily.
        return candidate.End <= daily.Start.Value;
    }

    // Both absolute wake scheduling and crossing detection consume the same
    // eligible reservation boundary definition. A wake arriving immediately
    // after the three-hour threshold must not silently drop that threshold.
    private IEnumerable<DateTime> ResolveStage1Boundaries(
        IReadOnlyList<Reservation> reservations)
    {
        var operationalChainChildren = GetOperationalChainChildIds();
        var completedParents = reservations
            .Where(IsPreRecordRow)
            .Where(r => r.Status == ReservationStatus.Completed)
            .Where(r => r.SourceRuleId.HasValue)
            .Select(r => r.SourceRuleId!.Value).ToHashSet();

        return reservations
            .Where(r => r.Source is ReservationSource.Manual or ReservationSource.KeywordSearch or ReservationSource.Keyword)
            .Where(r => r.Status == ReservationStatus.Scheduled)
            .Where(r => r.IsEnabled && !r.IsConflicted)
            .Where(r => !operationalChainChildren.Contains(r.Id))
            .Where(r => !completedParents.Contains(r.Id))
            .Select(r => r.StartTime.AddHours(-3))
            .Distinct()
            .OrderBy(boundary => boundary);
    }

    public DateTime? ResolveNextStage1Boundary(IReadOnlyList<Reservation> reservations, DateTime now)
        => !IsPreRecordEnabled(_ini) ? null : ResolveStage1Boundaries(reservations)
            .Where(boundary => boundary > now)
            .Select(boundary => (DateTime?)boundary).FirstOrDefault();

    public DateTime? ResolveCrossedStage1Boundary(
        IReadOnlyList<Reservation> reservations, DateTime fromExclusive, DateTime toInclusive)
        => !IsPreRecordEnabled(_ini) ? null : ResolveStage1Boundaries(reservations)
            .Where(boundary => boundary > fromExclusive && boundary <= toInclusive)
            .Select(boundary => (DateTime?)boundary).FirstOrDefault();

    private DateTime? ResolveNextDailyStart(DateTime now)
    {
        if (!_ini.EpgEnabled)
            return null;

        var hour = SettingsDefaults.NormalizeEpgHour(_ini.EpgHour);
        var minute = SettingsDefaults.NormalizeEpgMinute(_ini.EpgMinute);
        var scheduled = new DateTime(now.Year, now.Month, now.Day, hour, minute, 0, now.Kind);
        if (scheduled <= now)
            scheduled = scheduled.AddDays(1);

        // 予約一覧上の定時EPG行はWake/準備境界を含め1分前から始まる。
        return scheduled.AddMinutes(-1);
    }

    private static bool IsPreRecordRow(Reservation r)
        => ReservationIntentContract.IsPreRecordEpg(r);

    private static bool IsDailyEpgRow(Reservation r)
        => ReservationIntentContract.IsDailyEpg(r);

    private static int LogicalPriorityOrder(string? tunerName)
    {
        var raw = (tunerName ?? string.Empty).Trim();
        if (raw.Length <= 1)
            return int.MaxValue;

        var digits = new string(raw.SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, out var n) ? n : int.MaxValue;
    }

    private static string NormalizeGroup(string? value)
    {
        var raw = (value ?? string.Empty).Trim().ToUpperInvariant();
        return raw switch
        {
            "BS" or "CS" or "BSCS" or "BS/CS" => "BSCS",
            "GR" => "GR",
            _ => raw
        };
    }

    private sealed record ParentWindow(
        Reservation Parent,
        string Group,
        DateTime Start,
        DateTime End,
        bool IsActiveIntent);
}

public sealed record SystemEpgResponsibilityPlan(
    IReadOnlyList<SystemEpgPreRecordResponsibility> PreRecordResponsibilities,
    IReadOnlyList<TunerProfile> RecordingTuners,
    DateTime? NextDailyStart,
    IReadOnlyList<string> DailyFallbackTunerNames,
    SystemEpgDailyResponsibility? Daily = null)
{
    internal bool IsPrepared { get; init; }
    internal DateTime EvaluatedAt { get; init; }
    internal IReadOnlyDictionary<int, (string Group, string Tuner, bool Feasible)> ProposedOwners { get; init; }
        = new Dictionary<int, (string Group, string Tuner, bool Feasible)>();

    public IReadOnlySet<int> ParentIds
        => PreRecordResponsibilities.Select(x => x.ParentReservationId).ToHashSet();

    public IReadOnlySet<string> DailyFallbackTuners
        => DailyFallbackTunerNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
}

public sealed record SystemEpgPreRecordResponsibility(
    int ParentReservationId,
    string Group,
    DateTime Start,
    DateTime End,
    string PriorityName)
{
    public bool HasPhysicalPlan { get; init; } = true;
}

/// <summary>Read-only projection of EpgScheduler's committed Daily plan; pending is never an execution interval.</summary>
public sealed record SystemEpgDailyResponsibility(
    DateTime CanonicalStart, DateTime? Start, DateTime? End, DateTime Deadline, bool IsPending, bool IsRunning = false)
{
    // PlannedEnd is an estimate. Only the scheduler retires the committed Daily slot.
    internal bool MatchesRegisteredRow(Reservation row)
        => !IsPending && ReservationIntentContract.IsDailyEpg(row)
            && row.Status is ReservationStatus.Scheduled or ReservationStatus.Recording
            && row.StartTime == Start && row.EndTime == End;
}
