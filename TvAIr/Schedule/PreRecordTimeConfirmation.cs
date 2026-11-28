using System.Collections.Concurrent;
using TvAIr.Core;
using TvAIr.Epg;
using TvAIr.Epg.Shared;

namespace TvAIr.Schedule;

// One reservation owns one before-start confirmation. Transport ownership is separate.
internal sealed class PreRecordTimeConfirmation
{
    private readonly ConcurrentDictionary<int, byte> settled = new();

    internal static bool IsPending(Reservation target)
        => target.IsEnabled && !target.IsConflicted
            && (target.Status is ReservationStatus.Scheduled or ReservationStatus.Starting)
            && (target.Source is ReservationSource.Manual or ReservationSource.Keyword or ReservationSource.KeywordSearch);

    internal static bool IsDue(Reservation target, int minutes, DateTime now)
        => minutes > 0 && IsPending(target) && target.Status == ReservationStatus.Scheduled
            && now >= target.StartTime.AddMinutes(-minutes) && now < target.StartTime;

    internal static EpgEvent? SelectObservation(Reservation target, IEnumerable<EpgEvent> events)
        => events.Where(e => e.NetworkId == target.NetworkId && e.TransportStreamId == target.TransportStreamId
                && e.ServiceId == target.ServiceId && e.EventId == target.EventId && e.End > e.Start)
            .OrderByDescending(e => e.UpdatedAt).FirstOrDefault();

    internal static EpgEvent? FromLiveSection(Reservation target, RecordingPfSection? section, int minutes, DateTime now,
        DateTime? systemNow = null)
    {
        var clockNow = systemNow ?? now;
        var offset = now - clockNow;
        if (!IsDue(target, minutes, now) || section is null || !section.IsFresh(clockNow)
            || section.NetworkId != target.NetworkId || section.TransportStreamId != target.TransportStreamId
            || section.ServiceId != target.ServiceId || section.SectionNumber is not (0 or 1)
            || section.ObservedAt.LocalDateTime + offset < target.StartTime.AddMinutes(-minutes)) return null;
        var matches = section.Events.Where(e => e.EventId == target.EventId).ToArray();
        if (matches.Length != 1) return null;
        var ev = matches[0];
        if (ev?.Start is not DateTimeOffset start || ev.End is not DateTimeOffset end || end <= start
            || now >= start.LocalDateTime || now < start.LocalDateTime.AddMinutes(-minutes)) return null;
        return new EpgEvent { NetworkId=target.NetworkId, TransportStreamId=target.TransportStreamId,
            ServiceId=target.ServiceId, EventId=target.EventId, Start=start.LocalDateTime, End=end.LocalDateTime,
            Title=target.Title, ServiceName=target.ServiceName, UpdatedAt=section.ObservedAt.LocalDateTime };
    }

    internal bool IsSettled(int id) => settled.ContainsKey(id);

    internal bool Publish(TimeFollowApplyResult result, Action publish)
    {
        if (result.NewStart is not DateTime start || result.NewEnd is not DateTime end || end <= start
            || (!result.Updated && !result.Reason.StartsWith("UNCHANGED", StringComparison.Ordinal))) return false;
        return PublishTerminal(result.ReservationId, publish);
    }

    internal bool PublishFailure(int id, Action publish) => PublishTerminal(id, publish);

    private bool PublishTerminal(int id, Action publish)
    {
        if (!settled.TryAdd(id, 0)) return false;
        try { publish(); return true; }
        catch { settled.TryRemove(id, out _); throw; }
    }

    internal void Prune(IReadOnlySet<int> pending)
    {
        foreach (var id in settled.Keys)
            if (!pending.Contains(id)) settled.TryRemove(id, out _);
    }
}
