using TvAIr.Channel;
using TvAIr.Core;
using TvAIr.Schedule;

namespace TvAIr.Plugin;

internal sealed record PluginReservationMutationResult(bool Success, int? ReservationId, string Message);

/// <summary>
/// Plugin reservation mutations shared by the Runtime capability API.
/// Normal reservation ownership and audit live here; chain topology commits belong to the common allocation route.
/// </summary>
internal sealed class PluginReservationOperationService
{
    internal ReservationStore ExecutionStore => _reservationStore;
    internal ReservationAllocationRouteService ExecutionRoute => _allocationRoute;
    private readonly ReservationStore _reservationStore;
    private readonly ReservationAllocationRouteService _allocationRoute;
    private readonly PluginTypedEventHub _typedEvents;
    private readonly LogRepository _log;
    private readonly IniSettingsService _ini;
    private readonly ChannelServiceAccessPolicy _serviceAccess;

    public PluginReservationOperationService(
        ReservationStore reservationStore,
        ReservationAllocationRouteService allocationRoute,
        PluginTypedEventHub typedEvents,
        LogRepository log,
        IniSettingsService ini,
        ChannelServiceAccessPolicy serviceAccess)
    {
        _reservationStore = reservationStore;
        _allocationRoute = allocationRoute;
        _typedEvents = typedEvents;
        _log = log;
        _ini = ini;
        _serviceAccess = serviceAccess;
    }

    public PluginReservationMutationResult Add(string pluginId, PluginReservationMutationDraft draft)
    {
        using var eventScope = _typedEvents.BeginOutboxScope(out var commitEvents);
        try
        {
            var owner = PluginIdentity.Normalize(pluginId);
            var access = _serviceAccess.Capture();
            var admissible = access.TryResolveRecordingAdmission(draft.NetworkId,
                draft.TransportStreamId, draft.ServiceId,
                out var resolvedServiceName, out var resolvedChannelArgument);
            if (!admissible)
            {
                var reason = access.GetRejectReason(draft.NetworkId, draft.TransportStreamId, draft.ServiceId);
                AddAuditLog(owner, "AddReservation",
                    $"result=REJECTED reason={reason} nid={draft.NetworkId} tsid={draft.TransportStreamId} sid={draft.ServiceId} rule=service_access_single_source_contract");
                return new PluginReservationMutationResult(false, null, $"serviceUnavailable:{reason}");
            }
            var reservation = new Reservation
            {
                NetworkId = draft.NetworkId,
                TransportStreamId = draft.TransportStreamId,
                ServiceId = draft.ServiceId,
                EventId = draft.EventId,
                Title = draft.Title,
                // SERVICE_IDENTITY_CONTRACT: plugin-supplied ServiceName/ChannelArgument are never authoritative.
                // Service-access admission above already resolved the exact active Host target, so persist that target only.
                ServiceName = string.IsNullOrWhiteSpace(resolvedServiceName) ? draft.ServiceName : resolvedServiceName,
                StartTime = draft.StartTime.AddMinutes(-Math.Max(0, draft.PreMarginMinutes)),
                EndTime = draft.EndTime.AddMinutes(Math.Max(0, draft.PostMarginMinutes)),
                // BROADCAST_SLOT_EVENT_REBIND_INVARIANT: Plugin固有の録画前マージンをStartTimeへ適用しても、
                // 同一番組の放送枠identityはHostへ渡された番組本来の開始時刻で保持する。
                ScheduledStartTime = draft.StartTime,
                Status = ReservationStatus.Scheduled,
                Source = MapIntentToSource(draft.Intent),
                Intent = draft.Intent,
                CreatedThrough = "Plugin",
                CreatedByPluginId = owner,
                ChannelArgument = resolvedChannelArgument,
                IsEnabled = true,
                SourceRuleName = string.Empty,
                IsUserChain = false,
                UserChainPreviousId = null,
                UserChainRootId = null,
            };

            int id;
            bool added;
            Reservation committedReservation;
            if (draft.AllowChain && draft.ChainPreviousReservationId.HasValue)
            {
                return AddChain(owner, draft, reservation, commitEvents);
            }
            else
            {
                var addResult = _reservationStore.AddOrGetActiveParent(reservation);
                id = addResult.ReservationId;
                added = addResult.Added;
                committedReservation = addResult.Reservation;
                if (addResult.RefreshedBroadcastSlot)
                {
                    ReevaluateAllocations(owner, "RefreshBroadcastSlot");
                    commitEvents();
                    AddAuditLog(owner, "AddReservation",
                        $"result=REFRESHED_EXISTING title={draft.Title} id=R{id} status={committedReservation.Status} dataVersion={committedReservation.DataVersion} action=rebind_same_reservation_id_then_common_allocation rule=release_contract");
                    return new PluginReservationMutationResult(true, id, "既存予約を現行番組へ更新しました。");
                }
            }

            if (!added)
            {
                AddAuditLog(owner, "AddReservation",
                    $"result=REUSE_EXISTING title={draft.Title} id=R{id} status={committedReservation.Status} intent={committedReservation.Intent} createdThrough={committedReservation.CreatedThrough} createdByPluginId={committedReservation.CreatedByPluginId} dataVersion={committedReservation.DataVersion} chain={committedReservation.IsUserChain} chainRoot={(committedReservation.UserChainRootId.HasValue ? $"R{committedReservation.UserChainRootId.Value}" : "-")} rule=release_contract");
                return new PluginReservationMutationResult(true, id, "既存の予約を使用しました。");
            }

            ReevaluateAllocations(owner, "AddReservation");
            commitEvents();
            AddAuditLog(owner, "AddReservation", $"result=ADDED title={draft.Title} id=R{id} source={reservation.Source} intent={reservation.Intent} createdThrough={reservation.CreatedThrough} createdByPluginId={reservation.CreatedByPluginId} chain={committedReservation.IsUserChain} chainRoot={(committedReservation.UserChainRootId.HasValue ? $"R{committedReservation.UserChainRootId.Value}" : "-")} events=OUTBOX_COMMITTED rule=release_contract");
            return new PluginReservationMutationResult(true, id, "予約を追加しました。");
        }
        catch (Exception ex)
        {
            return new PluginReservationMutationResult(false, null, ex.Message);
        }
    }

    private PluginReservationMutationResult AddChain(string owner, PluginReservationMutationDraft draft,
        Reservation reservation, Action commitEvents)
    {
        var command = new UserChainAllocationCommand(reservation, draft.ChainPreviousReservationId!.Value);
        try
        {
            var allocation = _allocationRoute.Run(new ReservationAllocationRouteRequest(
                Source: "Plugin", Action: "ChainReservation", SyncProgramRuleReservations: false,
                RefreshPreRecordEpgEntries: true, RefreshWakeTask: true,
                WakeRefreshMode: ReservationAllocationWakeRefreshMode.BoundedCoalesce,
                TopologyCommands: new[] { command }, RejectDeferredTopologyCommands: true));
            var mutation = command.Result;
            if (mutation is null)
                return new(false, null, "停止処理または別の予約処理が進行中のため保存していません。しばらくしてから再度操作してください。");
            commitEvents();
            if (!mutation.Applied)
                return new(false, mutation.ReservationId == 0 ? null : mutation.ReservationId, mutation.Reason);
            AddAuditLog(owner, "AddReservation",
                $"result=CHAIN_COMMITTED title={draft.Title} id=R{mutation.ReservationId} added={mutation.Added} allocationRetryRequired={allocation.RetryRequired} rule=common_allocation_route_contract");
            return new(true, mutation.ReservationId, allocation.RetryRequired
                ? "チェーン設定を保存しました。割当には再評価が必要です。"
                : mutation.Added ? "チェーン予約を追加しました。" : "既存予約のチェーン設定を更新しました。");
        }
        catch (Exception ex)
        {
            if (command.Result is { Applied: true } saved)
            {
                commitEvents();
                AddAuditLog(owner, "AddReservation",
                    $"result=CHAIN_COMMITTED_REFRESH_FAILED title={draft.Title} id=R{saved.ReservationId} errorType={ex.GetType().Name} rule=common_allocation_route_contract");
                return new(false, saved.ReservationId, "チェーン設定は保存済みですが、保存後の処理に失敗しました。");
            }
            return new(false, null, ex.Message);
        }
    }

    public PluginReservationMutationResult Update(string pluginId, int reservationId, bool? isEnabled)
    {
        using var eventScope = _typedEvents.BeginOutboxScope(out var commitEvents);
        try
        {
            var owner = PluginIdentity.Normalize(pluginId);
            var existing = _reservationStore.GetById(reservationId);
            if (existing is null)
                return new PluginReservationMutationResult(false, reservationId, "予約が見つかりません。");
            if (!IsOwnedByPlugin(existing, owner))
                return new PluginReservationMutationResult(false, reservationId, "このプラグインが作成した予約ではありません。");
            if (!isEnabled.HasValue)
            {
                AddAuditLog(owner, "UpdateReservation", $"id=R{reservationId} result=NO_CHANGE reason=no_mutation_requested allocationSkipped=True rule=release_contract");
                return new PluginReservationMutationResult(true, reservationId, "変更はありません。");
            }

            var enabledUpdate = _reservationStore.UpdateEnabledIfChanged(reservationId, isEnabled.Value);
            if (!enabledUpdate.Found)
                return new PluginReservationMutationResult(false, reservationId, "予約が見つかりません。");
            if (!enabledUpdate.Changed)
            {
                var success = enabledUpdate.Reason != "compare_and_set_failed";
                AddAuditLog(owner, "UpdateReservation", $"id=R{reservationId} result={(success ? "NO_CHANGE" : "CONFLICT")} enabled={enabledUpdate.CurrentEnabled} dataVersion={enabledUpdate.CurrentDataVersion} reason={enabledUpdate.Reason} allocationSkipped=True rule=release_contract");
                return new PluginReservationMutationResult(success, reservationId,
                    success ? "変更はありません。" : "予約状態が同時に変更されました。");
            }

            ReevaluateAllocations(owner, "UpdateReservation");
            commitEvents();
            AddAuditLog(owner, "UpdateReservation", $"id=R{reservationId} result=CHANGED enabled={isEnabled.Value} dataVersion={enabledUpdate.CurrentDataVersion} events=OUTBOX_COMMITTED rule=release_contract");
            return new PluginReservationMutationResult(true, reservationId, "予約を更新しました。");
        }
        catch (Exception ex)
        {
            return new PluginReservationMutationResult(false, reservationId, ex.Message);
        }
    }

    public PluginReservationMutationResult Delete(string pluginId, int reservationId, bool force)
    {
        using var eventScope = _typedEvents.BeginOutboxScope(out var commitEvents);
        TerminalReservationDeleteCommand? command = null;
        try
        {
            var owner = PluginIdentity.Normalize(pluginId);
            var existing = _reservationStore.GetById(reservationId);
            if (existing is null)
                return new PluginReservationMutationResult(false, reservationId, "予約が見つかりません。");
            if (!force && !IsOwnedByPlugin(existing, owner))
                return new PluginReservationMutationResult(false, reservationId, "このプラグインが作成した予約ではありません。");

            if (existing.Status == ReservationStatus.Scheduled)
                return CancelScheduled(owner, existing, force, commitEvents);

            // PLUGIN_PHYSICAL_DELETE_TERMINAL_CAS_INVARIANT:
            // force は所有者確認だけを迂回できる。Scheduled / Starting / Recording / Stopping を物理削除する権限にはしない。
            // 物理削除はUIと同じ終端予約Status＋DataVersion＋チェーントポロジーCASを必ず通す。
            if (existing.Status is not (ReservationStatus.Completed or ReservationStatus.Failed or ReservationStatus.Cancelled))
                return new PluginReservationMutationResult(false, reservationId, "未開始または実行中の予約は物理削除できません。先に正規の取消・停止操作を行ってください。");
            command = new TerminalReservationDeleteCommand(existing);
            var allocation = _allocationRoute.Run(new ReservationAllocationRouteRequest(
                Source: "Plugin", Action: "DeleteReservation", SyncProgramRuleReservations: false,
                RefreshPreRecordEpgEntries: true, RefreshWakeTask: true,
                WakeRefreshMode: ReservationAllocationWakeRefreshMode.BoundedCoalesce,
                TopologyCommands: new[] { command }, RejectDeferredTopologyCommands: true));
            if (command.Result is null)
                return new(false, reservationId, "別の予約処理が進行中のため削除していません。しばらくしてから再度操作してください。");
            if (!command.Result.Applied)
                return new(false, reservationId, "予約状態またはチェーン構造が同時に更新されました。");
            commitEvents();
            AddAuditLog(owner, "DeleteReservation", $"id=R{reservationId} force={force} terminalCas=True events=OUTBOX_COMMITTED rule=release_contract");
            return new PluginReservationMutationResult(true, reservationId, allocation.RetryRequired ? "予約は削除済みです。割当には再評価が必要です。" : "予約を削除しました。");
        }
        catch (Exception ex)
        {
            if (command?.Result is { Applied: true })
            {
                commitEvents();
                return new(false, reservationId, "予約は削除済みですが、保存後の処理に失敗しました。予約一覧を確認してください。");
            }
            return new PluginReservationMutationResult(false, reservationId, ex.Message);
        }
    }

    private PluginReservationMutationResult CancelScheduled(string owner, Reservation existing, bool force,
        Action commitEvents)
    {
        var targets = _allocationRoute.GetReservationCancellationTargets(existing.Id);
        if (targets.Count == 0)
            return new(false, existing.Id, "予約状態が更新されました。再読み込みしてください。");
        // Manual chain cancellation may include a suffix. Preserve ownership for every affected booking.
        if (!force && targets.Any(r => !IsOwnedByPlugin(r, owner)))
            return new(false, existing.Id, "取消対象に別の作成元の予約が含まれています。");
        if (targets.Any(r => r.Status is ReservationStatus.Starting or ReservationStatus.Recording or ReservationStatus.Stopping))
            return new(false, existing.Id, "開始処理中または録画中の予約は取り消せません。");
        var command = new ReservationCancellationCommand(existing.Id, targets);
        try
        {
            var allocation = _allocationRoute.Run(new ReservationAllocationRouteRequest(
                Source: "Plugin", Action: "CancelReservation", SyncProgramRuleReservations: false,
                RefreshPreRecordEpgEntries: true, RefreshWakeTask: true,
                WakeRefreshMode: ReservationAllocationWakeRefreshMode.BoundedCoalesce,
                TopologyCommands: new[] { command }, RejectDeferredTopologyCommands: true));
            if (command.Result is not { Applied: true } outcome)
                return new(false, existing.Id, "予約状態が更新されたか別の処理が進行中のため取り消していません。再読み込みしてください。");
            commitEvents();
            AddAuditLog(owner, "CancelReservation",
                $"id=R{existing.Id} title={existing.Title} force={force} targetCount={outcome.Cancelled.Count} events=OUTBOX_COMMITTED commonRoute=ALLOC_ROUTE rule=release_contract");
            return new(true, existing.Id, allocation.RetryRequired
                ? "予約は取消済みです。割当には再評価が必要です。" : "予約を取り消しました。");
        }
        catch
        {
            if (command.Result is { Applied: true })
            {
                commitEvents();
                return new(false, existing.Id, "予約は取消済みですが保存後の処理に失敗しました。予約一覧を確認してください。");
            }
            throw;
        }
    }

    private ReservationAllocationRouteResult ReevaluateAllocations(string pluginId, string action)
    {
        // PLUGIN_RESERVATION_ALLOCATION_INPUT_INVARIANT:
        // Pluginの予約Mutationも本体UIと同じALLOC_ROUTE/TUNER_ALLOCを正本とする。
        // Add/Update/DeleteはProgramRule定義そのものを変更しないため、無関係なProgramRule全件同期を
        // クリティカルパスへ混載しない。一方、InteractiveProgramEvent/Keyword系はPreRec親候補になり得るため、
        // PreRec再評価を省略して本体UI予約と責務差を作ってはならない。System/ProgramはPreRec側のSource判定で除外される。
        return _allocationRoute.Run(new ReservationAllocationRouteRequest(
            Source: "Plugin",
            Action: action,
            RunKeywordMatcher: false,
            SyncProgramRuleReservations: false,
            ReevaluateAllocations: true,
            RefreshPreRecordEpgEntries: true,
            RefreshWakeTask: true,
            WakeRefreshMode: ReservationAllocationWakeRefreshMode.BoundedCoalesce));
    }

    private void AddAuditLog(string pluginId, string action, string message)
        => _log.Add("PLUGIN_AUDIT", action, $"plugin={pluginId} {message}");

    private static bool IsOwnedByPlugin(Reservation reservation, string pluginId)
        => string.Equals(reservation.CreatedThrough, "Plugin", StringComparison.OrdinalIgnoreCase)
           && string.Equals(reservation.CreatedByPluginId, pluginId, StringComparison.OrdinalIgnoreCase);

    private static ReservationSource MapIntentToSource(ReservationIntent intent)
        => intent switch
        {
            ReservationIntent.InteractiveProgramEvent => ReservationSource.Manual,
            ReservationIntent.ProgramTimeSlot => ReservationSource.Program,
            ReservationIntent.AutomaticSearch => ReservationSource.Keyword,
            ReservationIntent.KeywordRule => ReservationSource.Keyword,
            ReservationIntent.System or ReservationIntent.SystemDailyEpg or ReservationIntent.SystemPreRecordEpg => ReservationSource.Epg,
            _ => ReservationSource.Program
        };

}

internal sealed record PluginReservationMutationDraft(
    ushort NetworkId,
    ushort TransportStreamId,
    ushort ServiceId,
    ushort EventId,
    string Title,
    string ServiceName,
    DateTime StartTime,
    DateTime EndTime,
    int PreMarginMinutes,
    int PostMarginMinutes,
    string? ChannelArgument,
    bool AllowChain,
    int? ChainPreviousReservationId,
    ReservationIntent Intent);
