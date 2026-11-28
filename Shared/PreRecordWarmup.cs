namespace TvAIr.Epg.Shared;

// Count only reception after the target event was identified. Host owns stopping.
internal sealed class PreRecordWarmup
{
    internal const long RequiredAdditionalBytes = 32L * 1024 * 1024;
    private long? _targetBytes;
    private bool _completionPublished;
    private string? _observedStart;
    private string? _observedEnd;
    internal long AdditionalBytes { get; private set; }
    internal bool Ready => AdditionalBytes >= RequiredAdditionalBytes;

    internal bool Observe(long totalReceivedBytes, string? observedStart = null, string? observedEnd = null)
    {
        var timingChanged = _targetBytes.HasValue && (_observedStart != observedStart || _observedEnd != observedEnd);
        _observedStart = observedStart;
        _observedEnd = observedEnd;
        if (!_targetBytes.HasValue)
        {
            _targetBytes = totalReceivedBytes;
            return true;
        }
        AdditionalBytes = Math.Max(0, totalReceivedBytes - _targetBytes.Value);
        var newlyReady = Ready && !_completionPublished;
        if (Ready) _completionPublished = true;
        return timingChanged || newlyReady;
    }
}