using System.Diagnostics;
using System.Text.Json;
using TvAIr.Core;

namespace TvAIr.Schedule;

internal enum RecordingWorkerStopOutcome { Exited, Pending, TimedOut }

// One request and one monotonic deadline belong to the physical recording session.
// Pending means the owner still holds its process and lease; it is not stop failure.
internal sealed class RecordingWorkerShutdown
{
    internal const int AcknowledgementTimeoutMs = 4_000;
    // Includes native control IPC and thread teardown. This is a Host bound, not a
    // guarantee about arbitrary BonDriver internals. Repeated progress cannot renew it.
    internal const int CleanupTimeoutMs = 180_000;
    internal const int KillWaitTimeoutMs = 5_000;
    internal static readonly TimeSpan IdleExitTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan HostExitTimeout = TimeSpan.FromMilliseconds(CleanupTimeoutMs + KillWaitTimeoutMs + 10_000);
    internal static TimeSpan ObserveExitDeadline(TimeSpan elapsed, bool recordingOwned, TimeSpan current)
        => recordingOwned ? TimeSpan.FromTicks(Math.Min(HostExitTimeout.Ticks, (elapsed + IdleExitTimeout).Ticks)) : current;
    private readonly object gate = new();
    private readonly int acknowledgementTimeoutMs;
    private readonly int cleanupTimeoutMs;
    private Task? request;
    private long started;
    private int acknowledged;
    internal bool IsAcknowledged => Volatile.Read(ref acknowledged) != 0;
    internal long ElapsedMilliseconds => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    internal RecordingWorkerShutdown(int acknowledgementTimeoutMs = AcknowledgementTimeoutMs,
        int cleanupTimeoutMs = CleanupTimeoutMs)
    {
        if (acknowledgementTimeoutMs <= 0 || cleanupTimeoutMs < acknowledgementTimeoutMs)
            throw new ArgumentOutOfRangeException(nameof(cleanupTimeoutMs));
        this.acknowledgementTimeoutMs = acknowledgementTimeoutMs;
        this.cleanupTimeoutMs = cleanupTimeoutMs;
    }

    internal Task RequestAsync(Func<Task> send)
    {
        lock (gate) return request ??= SendAsync(send);
    }

    private async Task SendAsync(Func<Task> send)
    {
        started = Stopwatch.GetTimestamp();
        await send().ConfigureAwait(false);
    }

    internal async Task<RecordingWorkerStopOutcome> WaitAsync(Func<bool> hasExited,
        Func<int, Task<bool>> waitForExit, Func<bool> readAcknowledgement, bool yieldPending)
    {
        Task requested;
        lock (gate) requested = request ?? throw new InvalidOperationException("Stop was not requested.");
        await requested.ConfigureAwait(false);
        if (hasExited()) return RecordingWorkerStopOutcome.Exited;
        var remaining = acknowledgementTimeoutMs - (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (remaining > 0 && await waitForExit(remaining).ConfigureAwait(false))
            return RecordingWorkerStopOutcome.Exited;
        // A unique progress path, PID and process start identity must match before
        // accepting any shutdown evidence, including a naturally initiated teardown.
        if (Volatile.Read(ref acknowledged) == 0 && readAcknowledgement())
            Interlocked.Exchange(ref acknowledged, 1);
        if (hasExited()) return RecordingWorkerStopOutcome.Exited;
        remaining = cleanupTimeoutMs - (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (Volatile.Read(ref acknowledged) == 0 || remaining <= 0) return RecordingWorkerStopOutcome.TimedOut;
        if (yieldPending) return RecordingWorkerStopOutcome.Pending;
        return await waitForExit(remaining).ConfigureAwait(false) || hasExited()
            ? RecordingWorkerStopOutcome.Exited : RecordingWorkerStopOutcome.TimedOut;
    }

    internal static bool ReadAcknowledgement(string? progressPath, int processId, DateTime? processStartUtc)
    {
        if (string.IsNullOrWhiteSpace(progressPath) || !processStartUtc.HasValue) return false;
        try
        {
            foreach (var line in JsonlTailReader.Read(progressPath, 80))
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("Stage", out var stage)
                        && stage.GetString() == "common_route_record_shutdown_stage"
                        && root.TryGetProperty("ProcessId", out var pid) && pid.GetInt32() == processId
                        && root.TryGetProperty("Timestamp", out var time)
                        && time.TryGetDateTimeOffset(out var at) && at.UtcDateTime >= processStartUtc.Value.ToUniversalTime())
                        return true;
                }
                catch (JsonException) { }
                catch (InvalidOperationException) { }
                catch (FormatException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }
}
