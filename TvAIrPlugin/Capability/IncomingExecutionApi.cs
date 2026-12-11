namespace TvAIrPlugin;

/// <summary>Host Contract 1.1.26. Admission prepares reservations but never authorizes a Worker start.</summary>
public interface ITvAirIncomingExecutionApi
{
    TvAirIncomingCancellationPlan InspectCancellation(TvAirExecutionStartPermit permit,string destinationDatabaseEpoch,int selectedOriginReservationId,bool cancelSingle)
        =>throw new NotSupportedException("Incoming successor cancellation inspection requires Host Contract 1.1.45.");
    TvAirIncomingExecutionUnitSnapshot InspectControlUnit(TvAirExecutionStartPermit permit,string destinationDatabaseEpoch)
        =>throw new NotSupportedException("Incoming unit inspection requires Host Contract 1.1.44.");
    TvAirIncomingExecutionReceipt WithdrawBeforeLaunch(TvAirExecutionStartPermit permit,string destinationDatabaseEpoch) => throw new NotSupportedException("Authorized execution withdrawal requires Host Contract 1.1.40.");
    TvAirIncomingExecutionTargetSnapshot InspectControlTarget(TvAirIncomingExecutionTargetQuery query) => throw new NotSupportedException("Incoming control target inspection requires Host Contract 1.1.39.");
    /// <summary>After the coordinator has durably imported this exact manifest, release its closed TS files. Retry the same manifest after interruption.</summary>
    TvAirExecutionReleaseReceipt ReleaseFiles(TvAirExecutionManifest manifest) => throw new NotSupportedException("Execution file release requires Host Contract 1.1.36.");
    TvAirExecutionManifestState ReadManifest(TvAirExecutionStartPermit permit,string destinationDatabaseEpoch) => throw new NotSupportedException("Execution manifest requires Host Contract 1.1.32.");
    TvAirIncomingExecutionPreview Preview(TvAirIncomingExecutionOffer offer);
    TvAirIncomingExecutionReceipt Accept(TvAirIncomingExecutionOffer offer);
    TvAirIncomingExecutionReceipt? Read(TvAirIncomingExecutionOffer offer);
    TvAirIncomingExecutionReceipt Withdraw(TvAirIncomingExecutionOffer offer);
    TvAirIncomingExecutionReceipt Authorize(TvAirIncomingExecutionOffer offer,TvAirExecutionStartPermit permit) => throw new NotSupportedException("Incoming start authorization requires Host Contract 1.1.28.");
    TvAirExecutionReceiverState ReadState(TvAirExecutionStartPermit permit,string destinationDatabaseEpoch) => throw new NotSupportedException("Incoming execution state requires Host Contract 1.1.29.");
    TvAirExecutionFilePage ListFiles(TvAirExecutionStartPermit permit,string destinationDatabaseEpoch,TvAirFinalizedRecordingFileQueryDto? query=null) => throw new NotSupportedException("Execution file export requires Host Contract 1.1.30.");
    TvAirExecutionFileChunk ReadFile(TvAirExecutionStartPermit permit,string destinationDatabaseEpoch,string fileId,string version,long offset,int count) => throw new NotSupportedException("Execution file export requires Host Contract 1.1.30.");
    TvAirReservationCommandReceiptDto LookupCommand(TvAirReservationCommandRequestDto request) => throw new NotSupportedException("Incoming commands require Host Contract 1.1.27.");
    TvAirReservationCommandReceiptDto ExecuteCommand(TvAirReservationCommandRequestDto request) => throw new NotSupportedException("Incoming commands require Host Contract 1.1.27.");
    TvAirReservationCommandReceiptDto AcknowledgeCommand(TvAirReservationCommandRequestDto request) => throw new NotSupportedException("Incoming commands require Host Contract 1.1.27.");
}

public sealed record TvAirIncomingExecutionCommand(string Operation,TvAirIncomingExecutionOffer Offer,TvAirExecutionStartPermit? StartPermit=null)
{
    [System.Text.Json.Serialization.JsonConstructor]
    public TvAirIncomingExecutionCommand(string operation,TvAirIncomingExecutionOffer offer):this(operation,offer,null) { }
    public void Deconstruct(out string operation,out TvAirIncomingExecutionOffer offer){operation=Operation;offer=Offer;}
}

public sealed record TvAirIncomingExecutionOffer(TvAirExecutionUnitIdentity Unit,string ExecutorId,long Generation,
    string DestinationDatabaseEpoch,bool SharedCapture,IReadOnlyList<TvAirIncomingExecutionReservation> Reservations);
/// <summary>Foreign reservation identity only. Local tuner coordinates, paths and rule IDs are not transferable.</summary>
public sealed record TvAirIncomingExecutionReservation(int Id,long Version,ushort NetworkId,ushort TransportStreamId,
    ushort ServiceId,ushort EventId,string Title,string ServiceName,DateTimeOffset Start,DateTimeOffset End,
    string Source,TvAirReservationIntent Intent,bool IsUserChain,int? PreviousId,int? RootId,
    string SourceRuleName,DateTimeOffset? ScheduledStart,DateTimeOffset CreatedAt);
public sealed record TvAirIncomingExecutionMapping(int OriginId,long OriginVersion,int LocalId,long LocalVersion);
public sealed record TvAirIncomingExecutionPreview(bool CanAdmit,bool RetryRequired,string Reason);
public sealed record TvAirIncomingExecutionReceipt(bool Accepted,bool Withdrawn,string Reason,
    TvAirExecutionUnitIdentity Unit,string ExecutorId,long Generation,
    IReadOnlyList<TvAirIncomingExecutionMapping> Reservations)
{
    public bool RetryRequired { get; init; }
    public TvAirExecutionReceiverState? StartState { get; init; }
}
