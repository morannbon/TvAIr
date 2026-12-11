namespace TvAIrPlugin;

/// <summary>Host-owned execution authority. Preparation blocks local launch but does not authorize a receiver.
/// Requires ReadReservations for Read; ManageReservations and UseLocalNetwork for mutations.
/// Host Contract 1.1.25. A successful transport response is not recording-start evidence.</summary>
public interface ITvAirExecutionAuthorityApi
{
    TvAirReservationCommandReceiptDto RejectChangedCancellationCommand(TvAirReservationCommandRequestDto request)
        =>throw new NotSupportedException("Changed cancellation settlement requires Host Contract 1.1.43.");
    TvAirReservationCommandReceiptDto LookupCancellationCommand(TvAirReservationCommandRequestDto request)
        =>throw new NotSupportedException("Source cancellation requires Host Contract 1.1.42.");
    TvAirReservationCommandReceiptDto ExecuteCancellationCommand(TvAirReservationCommandRequestDto request)
        =>throw new NotSupportedException("Source cancellation requires Host Contract 1.1.42.");
    TvAirReservationCommandReceiptDto AcknowledgeCancellationCommand(TvAirReservationCommandRequestDto request)
        =>throw new NotSupportedException("Source cancellation requires Host Contract 1.1.42.");
    TvAirExecutionCancellationPlan InspectCancellation(TvAirExecutionStartPermit permit,int selectedReservationId)
        =>throw new NotSupportedException("Execution cancellation planning requires Host Contract 1.1.41.");
    TvAirExecutionImportState PrepareImport(TvAirExecutionManifest manifest,string stagingDirectory) => throw new NotSupportedException("Execution import requires Host Contract 1.1.33.");
    TvAirExecutionImportState? ReadImport(TvAirExecutionStartPermit permit) => throw new NotSupportedException("Execution import requires Host Contract 1.1.33.");
    TvAirExecutionOwnership Read(TvAirExecutionUnitIdentity unit);
    TvAirExecutionTransition Prepare(TvAirExecutionPreparationRequest request);
    TvAirExecutionTransition Commit(TvAirExecutionCommitRequest request);
    TvAirExecutionTransition Revoke(TvAirExecutionUnitIdentity unit,long expectedGeneration);
    TvAirExecutionTransition ObserveStart(TvAirExecutionStartProof proof);
    TvAirExecutionTransition ObserveFinish(TvAirExecutionFinishProof proof);
}

public sealed record TvAirExecutionMember(int ReservationId,long Version);
public sealed record TvAirExecutionPreparationRequest(TvAirExecutionUnitIdentity Unit,
    IReadOnlyList<TvAirExecutionMember> Members,bool SharedCapture,string ExecutorId,long ExpectedGeneration);
public sealed record TvAirExecutionCommitRequest(TvAirExecutionUnitIdentity Unit,
    IReadOnlyList<TvAirExecutionMember> Members,string ExecutorId,long ExpectedGeneration,string StartNonce);
