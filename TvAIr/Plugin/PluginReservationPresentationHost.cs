using System.Text.Json;
using System.Text.Json.Serialization;
using TvAIr.Core;
using TvAIr.Schedule;
using TvAIrPlugin;

namespace TvAIr.Plugin;

/// <summary>One presentation source for the browser and Plugins. No remote ownership or scheduler is created here.</summary>
public sealed class PluginReservationPresentationHost
{
    private readonly Database database;
    private readonly Func<IReadOnlyList<ReservationPresentationItem>> read;
    private readonly Func<string> chainMode;
    private static readonly JsonSerializerOptions transportOptions = new()
    {
        Converters = { new HostTimeConverter() }
    };
    public PluginReservationPresentationHost(Database database, ReservationPresentationService presentation, IniSettingsService settings)
        : this(database, presentation.GetReservations, () => settings.ChainReservationMode) { }
    internal PluginReservationPresentationHost(Database database, Func<IReadOnlyList<ReservationPresentationItem>> read, Func<string> chainMode)
    {
        this.database = database;
        this.read = read;
        this.chainMode = chainMode;
    }
    private readonly object gate = new();
    private readonly string sessionId = Guid.NewGuid().ToString("D");
    private string? databaseEpoch;
    private long sequence;

    public TvAirReservationPresentationSnapshotDto Capture()
    {
        lock (gate)
        {
            databaseEpoch ??= ReadOrCreateEpoch();
            // Copy the existing Host projection. Do not reconstruct responsibilities, marks or operation policies.
            var rows = JsonSerializer.Deserialize<TvAirReservationPresentationRowDto[]>(
                JsonSerializer.SerializeToUtf8Bytes(read(), transportOptions))
                ?? throw new InvalidDataException("Reservation presentation was not captured.");
            return new()
            {
                DatabaseEpoch = databaseEpoch,
                SessionId = sessionId,
                Sequence = checked(++sequence),
                CapturedAt = DateTimeOffset.Now,
                ProductVersion = TvAIrVersionContract.ProductVersion,
                SdkVersion = TvAIrVersionContract.PluginSdkVersion,
                HostContractVersion = TvAIrVersionContract.PluginHostContractVersion,
                ChainMode = chainMode(),
                Rows = rows
            };
        }
    }

    private string ReadOrCreateEpoch()
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var epoch = HostDatabaseIdentity.ReadOrCreate(connection,transaction);
        transaction.Commit();
        return epoch;
    }

    private sealed class HostTimeConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.GetDateTime();
        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
            => writer.WriteStringValue(value == DateTime.MinValue ? DateTimeOffset.MinValue : new DateTimeOffset(value));
    }
}
