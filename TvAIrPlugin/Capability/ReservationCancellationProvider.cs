namespace TvAIrPlugin;

/// <summary>Host Contract 1.1.43. Optional external execution cancellation, independent of UI or transport.</summary>
public interface ITvAirReservationCancellationProvider
{
    // Read-only claim. Host rejects multiple claims before invoking any mutation.
    bool OwnsReservationCancellation(TvAirReservationCancellationRequest request);
    TvAirReservationCancellationReply RequestReservationCancellation(TvAirReservationCancellationRequest request);
}
public sealed record TvAirReservationCancellationRequest(int ReservationId,string OperationId);
public sealed record TvAirReservationCancellationReply(string State,string Message,IReadOnlyList<int> CancelledIds);
public static class TvAirReservationCancellationProviderContract
{
    public static void Validate(TvAirReservationCancellationRequest request)
    {
        if(request is null||request.ReservationId<=0||!Guid.TryParseExact(request.OperationId,"N",out var id)||id==Guid.Empty)
            throw new ArgumentException("Invalid cancellation operation.");
    }
    public static void Validate(TvAirReservationCancellationReply reply,int selected)
    {
        if(reply is null||reply.State is not ("Pending" or "Completed" or "Rejected")||reply.Message is null||reply.Message.Length>512
            ||reply.CancelledIds is null||reply.CancelledIds.Count>1000||reply.CancelledIds.Any(id=>id<=0)
            ||reply.CancelledIds.Distinct().Count()!=reply.CancelledIds.Count
            ||(reply.State=="Completed"?!reply.CancelledIds.Contains(selected):reply.CancelledIds.Count!=0))
            throw new ArgumentException("Invalid cancellation reply.");
    }
}
