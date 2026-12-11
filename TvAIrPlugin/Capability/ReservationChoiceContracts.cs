namespace TvAIrPlugin;

/// <summary>Optional reservation-list column. Host Contract 1.1.38. No HTML or Host execution authority is delegated.</summary>
public interface ITvAirReservationChoiceProvider
{
    TvAirReservationChoiceSnapshot? CaptureReservationChoices();
    TvAirReservationChoiceResult ApplyReservationChoice(TvAirReservationChoiceRequest request);
}
public sealed record TvAirReservationChoiceOption(string Id,string Label,bool Enabled=true);
public sealed record TvAirReservationChoiceRow(int ReservationId,string SelectedId,string Token,bool CanChange);
public sealed record TvAirReservationChoiceSnapshot(string Label,IReadOnlyList<TvAirReservationChoiceOption> Options,IReadOnlyList<TvAirReservationChoiceRow> Rows);
public sealed record TvAirReservationChoiceColumn(string PluginId,TvAirReservationChoiceSnapshot Snapshot);
public sealed record TvAirReservationChoiceRequest(int ReservationId,string SelectedId,string Token);
public sealed record TvAirReservationChoiceResult(bool Succeeded,string Message="");
public static class TvAirReservationChoiceContract
{
    public static void Validate(TvAirReservationChoiceSnapshot value)
    {
        if(value is null||string.IsNullOrWhiteSpace(value.Label)||value.Label.Length>64||value.Options is null||value.Rows is null
            ||value.Options.Count is <1 or >256||value.Rows.Count>20000
            ||value.Options.Any(o=>o is null||string.IsNullOrWhiteSpace(o.Id)||o.Id.Length>256||string.IsNullOrWhiteSpace(o.Label)||o.Label.Length>128)
            ||value.Options.Select(o=>o.Id).Distinct(StringComparer.Ordinal).Count()!=value.Options.Count)
            throw new ArgumentException("Invalid reservation choice options.");
        var ids=value.Options.Select(o=>o.Id).ToHashSet(StringComparer.Ordinal);
        if(value.Rows.Any(r=>r is null||r.ReservationId<=0||!ids.Contains(r.SelectedId)||r.Token is null||r.Token.Length>128||r.CanChange&&r.Token.Length==0)
            ||value.Rows.Select(r=>r.ReservationId).Distinct().Count()!=value.Rows.Count)
            throw new ArgumentException("Invalid reservation choice rows.");
    }
    public static void Validate(TvAirReservationChoiceRequest request)
    {
        if(request is null||request.ReservationId<=0||string.IsNullOrWhiteSpace(request.SelectedId)||request.SelectedId.Length>256
            ||string.IsNullOrWhiteSpace(request.Token)||request.Token.Length>128)throw new ArgumentException("Invalid reservation choice request.");
    }
}
