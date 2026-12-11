namespace TvAIrPlugin;

/// <summary>Host Contract 1.1.21. Reads the same committed presentation as the Host reservation list.
/// A failed capture throws; it must never be interpreted as a successful empty list.
/// Requires ReadReservations. The caller owns transport and remote caching.</summary>
public interface ITvAirReservationPresentationApi
{
    TvAirReservationPresentationSnapshotDto Capture();
}

public sealed class TvAirReservationPresentationSnapshotDto
{
    public string DatabaseEpoch { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public long Sequence { get; init; }
    public DateTimeOffset CapturedAt { get; init; }
    public string ProductVersion { get; init; } = string.Empty;
    public string SdkVersion { get; init; } = string.Empty;
    public string HostContractVersion { get; init; } = string.Empty;
    public string ChainMode { get; init; } = string.Empty;
    public IReadOnlyList<TvAirReservationPresentationRowDto> Rows { get; init; } = Array.Empty<TvAirReservationPresentationRowDto>();
}

/// <summary>Display values and action availability are decided by the owning Host, not by a remote UI.
/// Id is local to DatabaseEpoch and must also be scoped by the authenticated peer identity.</summary>
public sealed class TvAirReservationPresentationRowDto
{
    public int Id { get; init; }
    public long DataVersion { get; init; }
    public int NetworkId { get; init; }
    public int TransportStreamId { get; init; }
    public int ServiceId { get; init; }
    public int EventId { get; init; }
    public string Title { get; init; } = string.Empty;
    public string TitleDisplay { get; init; } = string.Empty;
    public string ConflictPrefix { get; init; } = string.Empty;
    public IReadOnlyList<string> ConflictingWith { get; init; } = Array.Empty<string>();
    public DateTimeOffset StartTime { get; init; }
    public DateTimeOffset EndTime { get; init; }
    public string Status { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public bool IsSystemEpgPending { get; init; }
    public string SystemEpgKind { get; init; } = string.Empty;
    public string SourceLabel { get; init; } = string.Empty;
    public string DisplayStatusLabel { get; init; } = string.Empty;
    public bool IsConflicted { get; init; }
    public bool IsEnabled { get; init; }
    public bool IsServiceOperational { get; init; }
    public string ServiceAccessReason { get; init; } = string.Empty;
    public string TunerName { get; init; } = string.Empty;
    public string PriorityName { get; init; } = string.Empty;
    public string ActualTunerName { get; init; } = string.Empty;
    public bool HasRecordingStarted { get; init; }
    public DateTimeOffset? RecordingStartedAt { get; init; }
    public DateTimeOffset? RecordingFinishedAt { get; init; }
    public string ServiceName { get; init; } = string.Empty;
    public string GenreCodes { get; init; } = string.Empty;
    public DateTimeOffset? ScheduledStartTime { get; init; }
    public int? SourceRuleId { get; init; }
    public string SourceRuleName { get; init; } = string.Empty;
    public string ReservationOrigin { get; init; } = string.Empty;
    public string ReservationIdentity { get; init; } = string.Empty;
    public bool IsProgramGuideMissing { get; init; }
    public bool IsResolvedEventReservation { get; init; }
    public bool CanToggleEnabled { get; init; }
    public bool CanCancel { get; init; }
    public bool IsUserChain { get; init; }
    public bool ShowChainMark { get; init; }
    public string ChainRole { get; init; } = string.Empty;
    public string ChainLabel { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}
