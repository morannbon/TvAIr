namespace TvAIrPlugin;

/// <summary>Stable request identity. The Host supplies the Plugin owner; it is not caller data.</summary>
public sealed record TvAirReservationCommandRequestDto(string Actor,long Sequence,string DatabaseEpoch,string CommandJson);

/// <summary>Completed includes the saved outcome, which may itself be a rejection.
/// Acknowledged has no outcome payload and must never be interpreted as a successful mutation.</summary>
public sealed record TvAirReservationCommandReceiptDto(string State,string DatabaseEpoch,string Actor,long Sequence,
    string BodyHash,string? ResultJson,bool Replayed=false);

public static class TvAirReservationCommandContract
{
    public const int MaxJsonBytes=256*1024;
}
