#if TVAIR_DEVELOPER_DIAGNOSTICS
using System.Text.Json;
using TvAIr.Epg.Shared;

namespace TvAIr.Epg;

// Evidence only: never changes admission, reception completion, or the recording deadline.
internal sealed record PreRecordReceptionEvidence(bool TargetObserved, long? AdditionalBytes, string Measurement, string EndReason)
{
    internal string LogFields => $"targetObserved={TargetObserved} additionalReceivedBytes={AdditionalBytes?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"} requiredAdditionalBytes={PreRecordWarmup.RequiredAdditionalBytes} additionalReceptionComplete={(AdditionalBytes.HasValue ? (AdditionalBytes.Value >= PreRecordWarmup.RequiredAdditionalBytes).ToString() : "-")} measurement={Measurement} endReason={EndReason}";

    internal static PreRecordReceptionEvidence Read(PreRecordProbeResult? observation, string? resultPath, string endReason)
    {
        var evidence = new PreRecordReceptionEvidence(observation?.TargetFound == true,
            observation?.TargetFound == true ? observation.AdditionalReceivedBytes : null,
            observation?.TargetFound == true ? "progress_lower_bound" : "unavailable", endReason);
        if (observation?.TargetFound != true || observation.TargetReceivedBytes is not long baseline
            || string.IsNullOrWhiteSpace(resultPath)) return evidence;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(resultPath));
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("tsReadProbe", out var summary)
                && summary.ValueKind == JsonValueKind.Object && summary.TryGetProperty("bytesRead", out var bytes)
                && bytes.ValueKind == JsonValueKind.Number && bytes.TryGetInt64(out var total)
                && total >= baseline)
                return evidence with { AdditionalBytes = total - baseline, Measurement = "worker_final_result" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return evidence;
    }
}

#endif
