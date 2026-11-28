using System.Collections.Concurrent;

namespace TvAIrEpgRec;

// BonDriver may retain thread-owned native resources between OpenTuner and CloseTuner.
// Awaited I/O may yield, but the native lifecycle must resume on its owning thread.
internal sealed class BonDriverExecutionThread : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _pending = new();

    public override void Post(SendOrPostCallback callback, object? state)
        => _pending.Add((callback, state));

    public override SynchronizationContext CreateCopy() => this;

    public static Task RunAsync(Func<Task> operation)
        => Task.Factory.StartNew(() =>
        {
            using var context = new BonDriverExecutionThread();
            var previous = Current;
            SetSynchronizationContext(context);
            try
            {
                var task = operation();
                _ = task.ContinueWith(_ => context._pending.CompleteAdding(),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                foreach (var item in context._pending.GetConsumingEnumerable())
                    item.Callback(item.State);
                task.GetAwaiter().GetResult();
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public void Dispose() => _pending.Dispose();
}
