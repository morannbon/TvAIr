using System.Threading;

namespace TvAIr.Core;

/// <summary>
/// Explicit user exit must not leave TvAIr.exe holding its own binaries indefinitely.
/// The normal host shutdown route is always attempted first.  This watchdog is only a
/// final bound for an explicit app-exit request when a hosted service / native callback
/// fails to converge in time.
/// </summary>
public static class ApplicationExitWatchdog
{
    private static int _armed;
    private static readonly TimeSpan GracefulDeadline = TvAIr.Schedule.RecordingWorkerShutdown.IdleExitTimeout;

    public static void Arm(LogRepository log, string source, Func<bool>? ownsRecordingResources = null)
    {
        if (Interlocked.Exchange(ref _armed, 1) != 0)
            return;

        var safeSource = string.IsNullOrWhiteSpace(source) ? "unknown" : source.Trim();
        var thread = new Thread(() =>
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var deadline = GracefulDeadline;
            var previouslyOwned = false;
            // Keep the ordinary exit allowance after lease release as well, so final
            // result persistence and subscriber completion are not cut off at release.
            while (true)
            {
                bool owned;
                try { owned = ownsRecordingResources?.Invoke() == true; }
                catch { owned = previouslyOwned; }
                previouslyOwned = owned;
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
                deadline = TvAIr.Schedule.RecordingWorkerShutdown.ObserveExitDeadline(elapsed, owned, deadline);
                if (elapsed >= deadline) break;
                Thread.Sleep(100);
            }
            try
            {
                log.Add("APP_EXIT_WATCHDOG", "FORCE_EXIT",
                    $"result=DEADLINE_REACHED source={safeSource} elapsedMs={(int)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds} recordingCleanupBoundMs={(int)TvAIr.Schedule.RecordingWorkerShutdown.HostExitTimeout.TotalMilliseconds} action=Environment.Exit rule=explicit_app_exit_process_termination_contract");
            }
            catch { }

            // This is reached only when the ordinary StopApplication -> ApplicationStopping ->
            // hosted-service StopAsync/Dispose path did not terminate the process within the bound.
            Environment.Exit(0);
        })
        {
            IsBackground = true,
            Name = "TvAIr.ExplicitExitWatchdog"
        };
        thread.Start();
    }
}
