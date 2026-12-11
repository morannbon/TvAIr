using System.Collections.Concurrent;
using TvAIr.Core;

namespace TvAIr.Plugin;

/// <summary>
/// Creates plugin-scoped owners from one identity and data-directory contract.
/// Runtime capability contexts must not rebuild plugin identity, log ownership,
/// or plugin data-directory ownership independently.
/// </summary>
internal sealed class PluginScopedServiceFactory
{
    private readonly LogRepository _log;
    private readonly string _dataDirectory;
    private readonly UserEventLogService _userEvents;
    private readonly ConcurrentDictionary<string, TvAIr.Plugin.RuntimeHost.PersistentPluginStorage> _runtimeStorageByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    public PluginScopedServiceFactory(LogRepository log, Database database, UserEventLogService userEvents)
    {
        _userEvents=userEvents??throw new ArgumentNullException(nameof(userEvents));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _dataDirectory = database?.DataDirectory ?? throw new ArgumentNullException(nameof(database));
    }

    public string DataDirectory => _dataDirectory;

    public string NormalizePluginId(string? pluginId, string fallback = "UnknownPlugin")
        => PluginIdentity.Normalize(pluginId, fallback);

    public PluginLogService CreateLog(string? pluginId, string? pluginDisplayName = null)
    {
        var normalizedId = NormalizePluginId(pluginId);
        return new PluginLogService(_log, _userEvents, normalizedId, pluginDisplayName);
    }

    public string GetPluginDataDirectory(string? pluginId)
    {
        var root = Path.GetFullPath(Path.Combine(_dataDirectory, "Plugins"));
        var directory = Path.GetFullPath(Path.Combine(root, PluginIdentity.RequireOwnerId(pluginId)));
        if (!directory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Plugin data directory must remain within the plugin root.", nameof(pluginId));
        Directory.CreateDirectory(directory);
        return directory;
    }

    public TvAIr.Plugin.RuntimeHost.PersistentPluginStorage CreateRuntimeStorage(string? pluginId)
    {
        var normalizedId = PluginIdentity.RequireOwnerId(pluginId);
        return _runtimeStorageByPlugin.GetOrAdd(
            normalizedId,
            id => new TvAIr.Plugin.RuntimeHost.PersistentPluginStorage(id, _dataDirectory, _log));
    }
}
