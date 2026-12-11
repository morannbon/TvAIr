namespace TvAIrPlugin;

/// <summary>Host Contract 1.1.20. UseLocalNetwork plus the existing network/LAN policy.
/// Every listener/session must use the linked token and close its sockets on cancellation.
/// This permission does not authorize Internet access or arbitrary remote Host commands.</summary>
public interface ITvAirLocalNetworkApi
{
    TvAirLocalNetworkStateDto GetState();
    CancellationTokenSource CreateLinkedCancellation(CancellationToken cancellationToken = default);
}

public sealed class TvAirLocalNetworkStateDto
{
    public bool PluginDeclaredPermission { get; init; }
    public bool NetworkUsageEnabled { get; init; }
    public bool LanAccessEnabled { get; init; }
    public bool Effective => PluginDeclaredPermission && NetworkUsageEnabled && LanAccessEnabled;
}
