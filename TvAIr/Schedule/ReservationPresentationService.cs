using TvAIr.Channel;
using TvAIr.Core;
using TvAIr.Epg;
using TvAIr.Epg.Projection;
using TvAIr.Tuner;

namespace TvAIr.Schedule;

public sealed class ReservationPresentationService
{
    private readonly ReservationStore _store;
    private readonly IniSettingsService _ini;
    private readonly IReadOnlyList<TunerProfile> _tunerProfiles;
    private readonly LogRepository _log;
    private readonly ChannelServiceAccessPolicy _serviceAccess;
    private readonly IProgramEventSource _programEvents;
    private readonly ReservationProjectionMetadataStore _projectionMetadata;
    private readonly SystemEpgResponsibilityPlanService _systemEpgResponsibilityPlan;

    public ReservationPresentationService(
        ReservationStore store,
        IniSettingsService ini,
        IReadOnlyList<TunerProfile> tunerProfiles,
        LogRepository log,
        ChannelServiceAccessPolicy serviceAccess,
        IProgramEventSource programEvents,
        ReservationProjectionMetadataStore projectionMetadata,
        SystemEpgResponsibilityPlanService systemEpgResponsibilityPlan)
    {
        _store = store;
        _ini = ini;
        _tunerProfiles = tunerProfiles;
        _log = log;
        _serviceAccess = serviceAccess;
        _programEvents = programEvents;
        _projectionMetadata = projectionMetadata;
        _systemEpgResponsibilityPlan = systemEpgResponsibilityPlan;
    }

    public ReservationPresentationItem? GetReservation(int id)
        => GetReservations().FirstOrDefault(x => x.Id == id);

    public IReadOnlyList<ReservationPresentationItem> GetReservations()
    {
        try
        {
            return _systemEpgResponsibilityPlan.ReadCommitted(() =>
            {
                var reservations = _store.GetAll();
                var projection = BuildSystemEpgVisibleProjection(reservations);
                var visible = reservations.Where(r => r.Source != ReservationSource.Epg
                    && _store.IsVisibleReservation(r)).ToList();
                visible.AddRange(projection.Rows
                    .OrderBy(r => r.StartTime)
                    .ThenBy(r => ResolveRecordingTunerOrder(projection.RecordingTuners, projection.PriorityNames.TryGetValue(r.Id, out var priority) ? priority : r.TunerName))
                    .ThenBy(r => r.Id));
                return BuildPresentationItems(visible, projection.PriorityNames, projection.PendingDailyIds);
            });
        }
        catch (Exception ex)
        {
            _log.Add("ReservationAPI", "GetReservations", $"予約一覧整形失敗: {ex}");
            // Never report a successful empty reservation list when the read failed.
            throw;
        }
    }

    public IReadOnlyList<KeywordRuleReservationPresentationGroup> GetKeywordRuleReservations()
    {
        try
        {
            var items = GetReservations()
                .Where(x => x.SourceKind == ReservationSource.Keyword)
                .Where(x => ReservationLifecycleContract.IsScheduledOrRuntimeOwned(x.StatusKind))
                .OrderBy(x => x.StartTime)
                .ThenBy(x => x.ServiceName)
                .ThenBy(x => x.Title)
                .ToList();

            if (items.Count == 0)
                return Array.Empty<KeywordRuleReservationPresentationGroup>();

            var ruleOrderMap = _store.GetKeywordRules()
                .Select((rule, index) => new { rule.Id, Order = rule.SortOrder > 0 ? rule.SortOrder : index + 1 })
                .GroupBy(x => x.Id)
                .ToDictionary(g => g.Key, g => g.First().Order);

            var groups = items
                .GroupBy(x => new { x.SourceRuleId, RuleName = string.IsNullOrWhiteSpace(x.SourceRuleName) ? "（ルール不明）" : x.SourceRuleName })
                .OrderBy(g => g.Key.SourceRuleId.HasValue && ruleOrderMap.TryGetValue(g.Key.SourceRuleId.Value, out var order) ? order : int.MaxValue)
                .ThenBy(g => g.Key.RuleName, StringComparer.Ordinal)
                .Select(g => new KeywordRuleReservationPresentationGroup
                {
                    RuleId = g.Key.SourceRuleId,
                    RuleName = g.Key.RuleName,
                    Count = g.Count(),
                    Items = g.ToList()
                })
                .ToList();

            return groups;
        }
        catch (Exception ex)
        {
            _log.Add("ReservationAPI", "GetKeywordRuleReservations", $"自動検索予約一覧整形失敗: {ex}");
            throw;
        }
    }


    private SystemEpgVisibleProjection BuildSystemEpgVisibleProjection(IReadOnlyList<Reservation> reservations)
    {
        var recordingTuners = GetRecordingTuners();
        if (recordingTuners.Count == 0)
            return new SystemEpgVisibleProjection(recordingTuners, Array.Empty<Reservation>(), new Dictionary<int, string>());

        var now = DateTime.Now;
        var preRecordEnabled = SystemEpgResponsibilityPlanService.IsPreRecordEnabled(_ini);
        var dailyEnabled = _ini.EpgEnabled;
        if (!preRecordEnabled && !dailyEnabled)
            return new SystemEpgVisibleProjection(recordingTuners, Array.Empty<Reservation>(), new Dictionary<int, string>());

        var plan = _systemEpgResponsibilityPlan.Build(reservations, now);
        var selectedByParent = plan.PreRecordResponsibilities
            .GroupBy(x => x.ParentReservationId)
            .ToDictionary(g => g.Key, g => g.First());

        var preRecordRowsByTuner = new Dictionary<string, List<Reservation>>(StringComparer.OrdinalIgnoreCase);
        if (preRecordEnabled)
        {
            // ①/②は確定した論理担当を読む。③は定時EPG正本に従う。
            // PriorityNameは共通の候補選択による占有予定。実行中は取得済みリースを使う。
            foreach (var row in reservations
                         .Where(r => IsActivePreRecordRow(r, now))
                         .Where(r => r.SourceRuleId.HasValue && selectedByParent.ContainsKey(r.SourceRuleId.Value)))
            {
                var responsibility = selectedByParent[row.SourceRuleId!.Value];
                if (string.IsNullOrWhiteSpace(responsibility.PriorityName))
                    continue;

                if (!preRecordRowsByTuner.TryGetValue(responsibility.PriorityName, out var rows))
                {
                    rows = new List<Reservation>();
                    preRecordRowsByTuner[responsibility.PriorityName] = rows;
                }
                rows.Add(row);
            }
        }

        var dailyRowsByTuner = new Dictionary<string, List<Reservation>>(StringComparer.OrdinalIgnoreCase);
        if (dailyEnabled)
        {
            // SYSTEM_EPG_DAILY_ENTRY_SINGLE_SOURCE:
            // 定時EPGの表示時刻はEpgSchedulerがPlanner結果から永続化したSystemDailyEpg行だけを正本とする。
            // Presentation層で設定時刻・深度・局数から仮想枠を再計算しない。
            dailyRowsByTuner = reservations
                .Where(r => plan.Daily?.MatchesRegisteredRow(r) == true)
                .Where(r => !string.IsNullOrWhiteSpace(r.TunerName))
                .GroupBy(r => r.TunerName!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        }

        var visibleRows = new List<Reservation>();
        var priorityNames = new Dictionary<int, string>();
        var pendingDailyIds = new HashSet<int>();

        // RESERVATION_LIST_SYSTEM_EPG_NEXT_RESPONSIBILITY:
        // SQLiteで確定した個別責務とDaily正本だけを表示する。
        // ①の実予約が欠落していれば異常として報告し、仮予約で隠さない。
        // ②は放送波単位、③は同期Daily、④は明示的な保留として扱う。
        var dailyFallbackTuners = plan.DailyFallbackTuners;
        var ownerByTuner = plan.PreRecordResponsibilities
            .GroupBy(x => x.PriorityName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        var orderedTuners = recordingTuners.ToList();
        foreach (var tuner in recordingTuners)
        {
            Reservation? next = null;
            var priorityIndex = orderedTuners.FindIndex(t =>
                string.Equals(t.Name, tuner.Name, StringComparison.OrdinalIgnoreCase));

            if (preRecordEnabled && ownerByTuner.TryGetValue(tuner.Name, out var owners))
            {
                foreach (var owner in owners)
                {
                    var row = preRecordRowsByTuner.GetValueOrDefault(tuner.Name)?.FirstOrDefault(r =>
                        r.SourceRuleId == owner.ParentReservationId);
                    if (row is null) throw new InvalidOperationException(
                        $"PreRec child missing for committed priority {tuner.Name}; parent={owner.ParentReservationId}.");
                    visibleRows.Add(row);
                    priorityNames[row.Id] = owner.HasPhysicalPlan ? tuner.Name : "";
                }
                continue;
            }

            if (next is null && dailyEnabled && dailyFallbackTuners.Contains(tuner.Name))
            {
                if (dailyRowsByTuner.TryGetValue(tuner.Name, out var dailyRows))
                    next = SelectVisibleDailyEpg(dailyRows);

                // ④ is the only display-only responsibility. A placed ③ must
                // have a real registered Daily row for this individual tuner.
                if (next is null)
                {
                    var isPlaced = plan.Daily is { IsPending: false, Start: not null, End: not null };
                    if (isPlaced)
                        throw new InvalidOperationException(
                            $"Daily reservation missing for committed priority {tuner.Name}; start={plan.Daily!.Start:O}; end={plan.Daily.End:O}.");

                    var at = plan.Daily?.CanonicalStart ?? plan.NextDailyStart ?? now;
                    var pendingId = -10000 - priorityIndex;
                    next = new Reservation
                    {
                        Id = pendingId,
                        Source = ReservationSource.Epg,
                        Intent = ReservationIntent.SystemDailyEpg,
                        Status = ReservationStatus.Scheduled,
                        IsEnabled = true,
                        TunerName = tuner.Name,
                        StartTime = at,
                        EndTime = at,
                        Title = "定時EPG：保留中"
                    };
                    pendingDailyIds.Add(pendingId);
                }
            }

            if (next is null) continue; // Both system EPG features are OFF.
            visibleRows.Add(next);
            priorityNames[next.Id] = tuner.Name;
        }

        // All committed PreRec windows are visible; Daily is their per-tuner complement.
        return new SystemEpgVisibleProjection(recordingTuners, visibleRows, priorityNames, pendingDailyIds);
    }

    private static Reservation? SelectVisibleDailyEpg(IEnumerable<Reservation> rows)
        => rows
            .OrderBy(r => r.Status == ReservationStatus.Recording ? 0 : 1)
            .ThenBy(r => r.StartTime)
            .ThenBy(r => r.Id)
            .FirstOrDefault();

    private IReadOnlyList<TunerProfile> GetRecordingTuners()
        => _tunerProfiles
            .Where(t => !string.Equals(IniSettingsService.NormalizeTunerRole(t.Role), "Viewing", StringComparison.OrdinalIgnoreCase))
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

    private static bool IsActivePreRecordRow(Reservation r, DateTime now)
        => IsPreRecordEpgRow(r)
        && (r.Status == ReservationStatus.Recording
            || r.Status == ReservationStatus.Scheduled && r.EndTime > now);

    private static bool IsPreRecordEpgRow(Reservation r)
        => ReservationIntentContract.IsPreRecordEpg(r);

    private static bool IsDailyEpgRow(Reservation r)
        => ReservationIntentContract.IsDailyEpg(r);

    private static int ResolveRecordingTunerOrder(IReadOnlyList<TunerProfile> tuners, string? tunerName)
    {
        if (string.IsNullOrWhiteSpace(tunerName)) return int.MaxValue;
        for (var i = 0; i < tuners.Count; i++)
        {
            if (string.Equals(tuners[i].Name, tunerName, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return int.MaxValue;
    }

    private sealed record SystemEpgVisibleProjection(
        IReadOnlyList<TunerProfile> RecordingTuners,
        IReadOnlyList<Reservation> Rows,
        IReadOnlyDictionary<int, string> PriorityNames,
        IReadOnlySet<int>? PendingDailyIds = null);

    private IReadOnlyList<ReservationPresentationItem> BuildPresentationItems(IReadOnlyList<Reservation> reservations, IReadOnlyDictionary<int, string>? priorityOverrides = null, IReadOnlySet<int>? pendingDailyIds = null)
    {
        var effectiveMode = _ini.UserChainRecordingEnabled ? _ini.ChainReservationMode : ChainModeContract.Disabled;
        var chainMap = BuildChainMap(_store.GetChainPredecessorsForPresentation(), effectiveMode);
#if TVAIR_DEVELOPER_DIAGNOSTICS
        var chainSettings = $"configured={_ini.ChainReservationMode} later={_ini.LaterProgramPriority} effective={effectiveMode}";
#endif
        var items = new List<ReservationPresentationItem>(reservations.Count);
        var serviceAccessSnapshot = _serviceAccess.Capture();
        var recordingTuners = GetRecordingTuners();
        // Resolve the immutable guide generation and channel catalogue once per API request.
        // Per-row GetByEventKey scans ExternalEpg and per-row GetDisplayTargets reloads
        // the service catalogue; neither may be repeated for each display field.
        var eventKeys = new HashSet<(ushort, ushort, ushort, ushort)>();
        // One request owns one metadata snapshot, including reservations with no metadata.
        var metadataByReservation = _projectionMetadata.GetByReservationIds(reservations.Select(r => r.Id));
        foreach (var reservation in reservations)
        {
            metadataByReservation.TryGetValue(reservation.Id, out var metadata);
            var key = metadata is not null && metadata.OverlayEventId != 0
                ? (metadata.OverlayNetworkId, metadata.OverlayTransportStreamId,
                    metadata.OverlayServiceId, metadata.OverlayEventId)
                : (reservation.NetworkId, reservation.TransportStreamId,
                    reservation.ServiceId, reservation.EventId);
            if (key.Item4 != 0) eventKeys.Add(key);
        }
        var projectedEvents = eventKeys.Count == 0
            ? new Dictionary<(ushort, ushort, ushort, ushort), ProjectedProgramEvent[]>()
            : _programEvents.GetAll()
                .Where(e => eventKeys.Contains((e.NetworkId, e.TransportStreamId, e.ServiceId, e.EventId)))
                .GroupBy(e => (e.NetworkId, e.TransportStreamId, e.ServiceId, e.EventId))
                .ToDictionary(g => g.Key, g => g.ToArray());
        var displayTargets = serviceAccessSnapshot.DisplayTargets;

        foreach (var r in reservations)
        {
            try
            {
                chainMap.TryGetValue(r.Id, out var chainInfo);

                var pendingDaily = pendingDailyIds?.Contains(r.Id) == true;
                var sourceLabel = ReservationOriginClassifier.GetUserSourceLabel(r);
                var serviceOperational = serviceAccessSnapshot.IsOperationalForRecording(r, recordingTuners);
                var serviceAccessReason = serviceOperational ? string.Empty : serviceAccessSnapshot.GetRejectReason(r);
                var displayStatusLabel = BuildDisplayStatusLabel(r, sourceLabel, serviceOperational);
                // RESERVATION_CONFLICT_PROJECTION_SINGLE_SOURCE:
                // IsConflicted is FinalAllocationCommit が永続化した競合正本。Presentation層で
                // 時刻重複やProgramGuideMissing重複から別の競合状態・競合相手を再計算しない。
                var conflictPrefix = string.Empty;
                var priorityName = priorityOverrides is not null && priorityOverrides.TryGetValue(r.Id, out var projectedPriority)
                    ? projectedPriority
                    : ResolvePresentationPriorityName(r, recordingTuners);
                ProjectedProgramEvent? projectedEvent = null;
                try
                {
                    metadataByReservation.TryGetValue(r.Id, out var metadata);
                    var key = metadata is not null && metadata.OverlayEventId != 0
                        ? (metadata.OverlayNetworkId, metadata.OverlayTransportStreamId,
                            metadata.OverlayServiceId, metadata.OverlayEventId)
                        : (r.NetworkId, r.TransportStreamId, r.ServiceId, r.EventId);
                    if (key.Item4 != 0 && projectedEvents.TryGetValue(key, out var matches))
                        projectedEvent = matches.FirstOrDefault(e => e.Start == r.StartTime) ?? matches[0];
                    // Preserve the existing overlay-identity fallback when the projected
                    // identity is not in the current immutable guide generation.
                    if (projectedEvent is null && key.Item4 != 0)
                        projectedEvent = ResolveProjectedEvent(r, metadata);
                }
                catch (Exception ex)
                {
                    _log.Add("ReservationAPI", "ResolveProjectedEvent", $"予約ID={r.Id} 番組情報解決失敗: {ex.Message}");
                }
                var title = ResolveReservationTitle(r, projectedEvent);
                if (IsPreRecordEpgRow(r) && !string.IsNullOrWhiteSpace(priorityName))
                    title = $"EPG確認（{priorityName}）";
                var resolvedServiceName = ResolveServiceName(r, projectedEvent, displayTargets);
                var genreCodes = projectedEvent?.GenreCodes ?? string.Empty;
                var origin = ReservationOriginClassifier.Classify(r);

                items.Add(new ReservationPresentationItem
                {
                    Id = r.Id,
                    DataVersion = r.DataVersion,
                    NetworkId = r.NetworkId,
                    TransportStreamId = r.TransportStreamId,
                    ServiceId = r.ServiceId,
                    EventId = r.EventId,
                    Title = title,
                    TitleDisplay = string.IsNullOrEmpty(conflictPrefix) ? title : $"{conflictPrefix}{title}",
                    ConflictPrefix = conflictPrefix,
                    ConflictTitles = Array.Empty<string>(),
                    StartTime = r.StartTime,
                    EndTime = r.EndTime,
                    Status = r.Status.ToString().ToLowerInvariant(),
                    Source = r.Source.ToString().ToLowerInvariant(),
                    StatusKind = r.Status,
                    SourceKind = r.Source,
                    IsSystemEpgPending = pendingDaily,
                    SystemEpgKind = pendingDaily ? "daily-epg-pending" : IsPreRecordEpgRow(r) ? "pre-record-epg" : IsDailyEpgRow(r) ? "daily-epg" : string.Empty,
                    SourceLabel = sourceLabel,
                    DisplayStatusLabel = displayStatusLabel,
                    ChannelArgument = r.ChannelArgument ?? string.Empty,
                    IsConflicted = r.IsConflicted,
                    IsEnabled = r.IsEnabled,
                    IsServiceOperational = serviceOperational,
                    ServiceAccessReason = serviceAccessReason,
                    TunerName = serviceOperational ? priorityName : string.Empty,
                    PriorityName = serviceOperational ? priorityName : string.Empty,
                    ActualTunerName = r.ActualTunerName ?? string.Empty,
                    HasRecordingStarted = r.RecordingStartedAt.HasValue,
                    RecordingStartedAt = r.RecordingStartedAt,
                    RecordingFinishedAt = r.RecordingFinishedAt,
                    ServiceName = resolvedServiceName,
                    GenreCodes = genreCodes,
                    ScheduledStartTime = r.ScheduledStartTime,
                    SourceRuleId = r.SourceRuleId,
                    SourceRuleName = r.SourceRuleName ?? string.Empty,
                    ReservationOrigin = origin.Origin.ToString(),
                    ReservationIdentity = origin.Identity.ToString(),
                    IsProgramGuideMissing = origin.IsProgramGuideMissingProgramRule,
                    IsResolvedEventReservation = origin.IsResolvedEventReservation,
                    CanToggleEnabled = ReservationOperationPolicy.CanToggleEnabled(r),
                    CanCancel = ReservationOperationPolicy.CanCancel(r),
                    IsUserChain = chainInfo is not null && r.IsUserChain,
                    ShowChainMark = chainInfo?.ShowMark ?? false,
#if TVAIR_DEVELOPER_DIAGNOSTICS
                    ChainSettingsTrace = chainSettings,
                    SavedChainPrevious = r.UserChainPreviousId ?? 0,
#endif
                    ChainRole = chainInfo?.Role ?? string.Empty,
                    ChainLabel = chainInfo?.Label ?? string.Empty,
                    CreatedAt = r.CreatedAt,
                    UpdatedAt = r.UpdatedAt
                });
            }
            catch (Exception ex)
            {
                _log.Add("ReservationAPI", "BuildPresentationItem", $"予約ID={r.Id} 整形失敗: {ex.Message}");
                throw;
            }
        }

        return items;
    }

    private static string ResolvePresentationPriorityName(Reservation reservation, IReadOnlyList<TunerProfile> tuners)
    {
        return ResolvePhysicalPriorityName(ResolvePresentationTunerName(reservation), tuners);
    }

    private static string ResolvePhysicalPriorityName(string physicalName, IReadOnlyList<TunerProfile> tuners)
    {
        var profile = tuners.FirstOrDefault(t => string.Equals(t.Name, physicalName, StringComparison.OrdinalIgnoreCase));
        if (profile is null) return physicalName;
        var peers = tuners.Where(t => TunerDisplayName.NormalizeGroup(t.Group) == TunerDisplayName.NormalizeGroup(profile.Group)).ToList();
        return TunerDisplayName.PrioritySlotName(profile.Group, peers.IndexOf(profile) + 1);
    }

    private static string ResolvePresentationTunerName(Reservation reservation)
    {
        if (reservation.Source == ReservationSource.Epg)
            return string.Empty;

        if (!reservation.IsEnabled || reservation.IsConflicted)
            return string.Empty;

        if (reservation.Status is ReservationStatus.Starting or ReservationStatus.Recording or ReservationStatus.Stopping)
            return !string.IsNullOrWhiteSpace(reservation.ActualTunerName)
                ? reservation.ActualTunerName
                : reservation.TunerName ?? string.Empty;

        if (reservation.Status == ReservationStatus.Scheduled)
            return reservation.TunerName ?? string.Empty;

        return string.Empty;
    }

    private ProjectedProgramEvent? ResolveProjectedEvent(Reservation reservation, ReservationProjectionMetadata? metadata)
    {
        if (metadata is not null && metadata.OverlayEventId != 0)
        {
            var byProjectionIdentity = _programEvents.GetByEventKey(
                metadata.OverlayNetworkId,
                metadata.OverlayTransportStreamId,
                metadata.OverlayServiceId,
                metadata.OverlayEventId);
            if (byProjectionIdentity is not null) return byProjectionIdentity;
        }

        if (reservation.EventId == 0) return null;
        return _programEvents.GetByEventKey(
            reservation.NetworkId,
            reservation.TransportStreamId,
            reservation.ServiceId,
            reservation.EventId);
    }

    internal static Dictionary<int, ReservationChainInfo> BuildChainMap(
        IReadOnlyDictionary<int, int> predecessors, string chainMode)
    {
        var result = new Dictionary<int, ReservationChainInfo>();
        if (chainMode == ChainModeContract.Disabled) return result;
        foreach (var pair in predecessors)
        {
            var successorId = pair.Key;
            var predecessorId = pair.Value;

            if (!result.TryGetValue(predecessorId, out var prevInfo))
            {
                result[predecessorId] = new ReservationChainInfo("head", "チェーン");
            }
            else if (prevInfo.Role == "tail")
            {
                result[predecessorId] = new ReservationChainInfo("mid", "チェーン");
            }

            if (!result.TryGetValue(successorId, out var nextInfo))
            {
                result[successorId] = new ReservationChainInfo("tail", "チェーン");
            }
            else if (nextInfo.Role == "head")
            {
                result[successorId] = new ReservationChainInfo("mid", "チェーン");
            }
        }
        // Role and mark share the same persisted topology projection. A mode change
        // changes this presentation only; recording linkage remains authoritative.
        var automatic = chainMode == ChainModeContract.Automatic;
        foreach (var id in result.Keys.ToArray())
            result[id] = result[id] with { ShowMark = automatic || result[id].Role != "head" };
        return result;
    }


    private static string ResolveReservationTitle(Reservation r, ProjectedProgramEvent? projectedEvent)
    {
        var title = NormalizeTitle(r.Title);
        if (!string.IsNullOrWhiteSpace(title)) return title;

        // 保存予約のタイトルが空の場合は、同じ番組イベント投影から表示用タイトルを補う。
        if (r.EventId != 0)
        {
            try
            {
                var ev = projectedEvent;
                if (ev is not null)
                {
                    var projected = NormalizeTitle(ev.Title);
                    if (!string.IsNullOrWhiteSpace(projected)) return projected;
                }
            }
            catch
            {
                // Presentation fallback below keeps raw Reservation.Title untouched.
            }
        }

        // 予約タイトル表示は次の優先順で解決する。
        // 保存値は書き換えず、空タイトルは番組表と同じ表示規則で補う。
        return ReservationTitleDisplayContract.ForUser(r.Title);
    }

    private static string NormalizeTitle(string? title)
    {
        var value = (title ?? string.Empty).TrimStart();

        while (true)
        {
            var updated = value;
            updated = System.Text.RegularExpressions.Regex.Replace(
                updated,
                @"^(?:【競合(?::\s*[^】]+)?】|\[競合(?::\s*[^\]]+)?\]|［競合(?::\s*[^］]+)?］)\s*",
                string.Empty);

            if (updated == value)
                break;

            value = updated.TrimStart();
        }

        return value;
    }

    private string ResolveServiceName(Reservation reservation, ProjectedProgramEvent? projectedEvent, IReadOnlyList<ChannelTarget> displayTargets)
    {
        var stored = reservation.ServiceName?.Trim() ?? string.Empty;

        // RECORDING_SERVICE_PRESENTATION_SINGLE_SOURCE:
        // The reservation owns the exact NID/TSID/SID recording identity. For its display label,
        // prefer the exact projected event metadata bound to that identity, then the persisted
        // reservation snapshot. ChannelTarget is physical-route metadata and is only the final
        // fallback, so a sibling-service route alias cannot relabel a reservation as another
        // service on the same transport.
        try
        {
            var projectedServiceName = projectedEvent?.ServiceName;
            return ServiceIdentityContract.ResolveReservationServiceName(
                displayTargets,
                reservation.NetworkId,
                reservation.TransportStreamId,
                reservation.ServiceId,
                projectedServiceName,
                stored);
        }
        catch (Exception ex)
        {
            _log.Add("ReservationAPI", "ResolveServiceName", $"予約ID={reservation.Id} 局名解決失敗: {ex.Message}");
            return stored;
        }
    }

    private static string BuildDisplayStatusLabel(Reservation reservation, string sourceLabel, bool serviceOperational)
    {
        if (reservation.Source != ReservationSource.Epg
            && reservation.Status == ReservationStatus.Scheduled
            && reservation.IsEnabled
            && !serviceOperational)
            return "サービス無効";
        return sourceLabel;
    }

}

public sealed class ReservationPresentationItem
{
    public long DataVersion { get; set; }
    public int Id { get; set; }
    public ushort NetworkId { get; set; }
    public ushort TransportStreamId { get; set; }
    public ushort ServiceId { get; set; }
    public ushort EventId { get; set; }
    public string Title { get; set; } = "";
    public string TitleDisplay { get; set; } = "";
    public string ConflictPrefix { get; set; } = "";
    public IReadOnlyList<string> ConflictTitles { get; set; } = Array.Empty<string>();
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }
    public string Status { get; set; } = "scheduled";
    public string Source { get; set; } = "manual";
    internal ReservationStatus StatusKind { get; set; }
    internal ReservationSource SourceKind { get; set; }
    /// <summary>System EPG行の表示種別。内部ReservationIntentをUIへ直接公開せず、表示に必要な分類だけを投影する。</summary>
    public bool IsSystemEpgPending { get; set; }
    public string SystemEpgKind { get; set; } = "";
    public string SourceLabel { get; set; } = "";
    public string DisplayStatusLabel { get; set; } = "";
    public string ChannelArgument { get; set; } = "";
    public bool IsConflicted { get; set; }
    public bool IsEnabled { get; set; }
    public bool IsServiceOperational { get; set; } = true;
    public string ServiceAccessReason { get; set; } = "";
    public string TunerName { get; set; } = "";
    public string PriorityName { get; set; } = "";
    public string ActualTunerName { get; set; } = "";
    public bool HasRecordingStarted { get; set; }
    public DateTime? RecordingStartedAt { get; set; }
    public DateTime? RecordingFinishedAt { get; set; }
    public string ServiceName { get; set; } = "";
    public string GenreCodes { get; set; } = "";
    public DateTime? ScheduledStartTime { get; set; }
    public int? SourceRuleId { get; set; }
    public string SourceRuleName { get; set; } = "";
    public string ReservationOrigin { get; set; } = "Unknown";
    public string ReservationIdentity { get; set; } = "Unknown";
    public bool IsProgramGuideMissing { get; set; }
    public bool IsResolvedEventReservation { get; set; }
    public bool CanToggleEnabled { get; set; }
    public bool CanCancel { get; set; }
    public bool IsUserChain { get; set; }
    public bool ShowChainMark { get; set; }
#if TVAIR_DEVELOPER_DIAGNOSTICS
    internal string ChainSettingsTrace { get; set; } = "";
    internal int SavedChainPrevious { get; set; }
#endif
    public string ChainRole { get; set; } = "";
    public string ChainLabel { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class KeywordRuleReservationPresentationGroup
{
    public int? RuleId { get; set; }
    public string RuleName { get; set; } = "";
    public int Count { get; set; }
    public IReadOnlyList<ReservationPresentationItem> Items { get; set; } = Array.Empty<ReservationPresentationItem>();
}

public sealed record ReservationChainInfo(string Role, string Label, bool ShowMark = false);
