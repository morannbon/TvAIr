using TvAIr.Core;
using TvAIr.Tuner;

namespace TvAIr.Schedule;

// Planning and admission share recording/pre-record windows and preference order.
internal static class PreRecordTunerSelection
{
    internal const int StopBeforeRecordingDueSeconds = 30;

    internal sealed record Candidate(TunerSlotStatus Slot, DateTime NextDue);

    internal static IReadOnlyList<Candidate> Candidates(
        Reservation parent, DateTime start, DateTime end, DateTime now,
        IReadOnlyList<TunerSlotStatus> slots, IReadOnlyList<Reservation> reservations,
        int preMarginSeconds, int postMarginSeconds,
        Func<TunerSlotStatus, bool> canTune, ISet<string>? excluded = null)
    {
        if (end <= start) return Array.Empty<Candidate>();
        var recordings = reservations.Where(r => (r.Source != ReservationSource.Epg || ReservationIntentContract.IsPreRecordEpg(r) && r.SourceRuleId != parent.Id)
            && r.IsEnabled && !r.IsConflicted
            && r.Status is ReservationStatus.Scheduled or ReservationStatus.Starting
                or ReservationStatus.Recording or ReservationStatus.Stopping).ToArray();
        return slots.Where(s => !string.Equals(IniSettingsService.NormalizeTunerRole(s.Role), "Viewing", StringComparison.OrdinalIgnoreCase)
                && canTune(s) && (excluded is null || !excluded.Contains(s.Name)))
            .Where(s => s.UsageKind == TunerUsageKind.Free
                || start > now && (s.UsageKind is TunerUsageKind.Recording or TunerUsageKind.Epg)
                    && s.PlannedEndTime is { } release && release < start)
            .Where(s => !recordings.Any(r => Matches(s, r)
                && r.StartTime.AddSeconds(r.Source == ReservationSource.Epg ? 0 : -preMarginSeconds) < end
                && r.EndTime.AddSeconds(r.Source == ReservationSource.Epg ? 0 : postMarginSeconds) > start))
            .Select(s => new Candidate(s, recordings.Where(r => Matches(s, r))
                .Select(r => r.StartTime.AddSeconds(r.Source == ReservationSource.Epg ? 0 : -preMarginSeconds))
                .Where(due => due >= end).DefaultIfEmpty(DateTime.MaxValue).Min()))
            .OrderByDescending(c => string.Equals(c.Slot.Name, parent.TunerName, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(c => c.NextDue).ThenBy(c => c.Slot.SlotIndex).ToArray();
    }

    private static bool Matches(TunerSlotStatus slot, Reservation reservation)
        => string.Equals(slot.Name,
            reservation.Status is ReservationStatus.Recording or ReservationStatus.Stopping
                && !string.IsNullOrWhiteSpace(reservation.ActualTunerName)
                ? reservation.ActualTunerName : reservation.TunerName,
            StringComparison.OrdinalIgnoreCase);
}
