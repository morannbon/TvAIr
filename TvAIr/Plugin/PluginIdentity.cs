namespace TvAIr.Plugin;

/// <summary>
/// Canonical plugin identity used for ownership and plugin-scoped persistence.
/// Keep this projection stable across legacy and capability entry points.
/// </summary>
internal static class PluginIdentity
{
    public static string RequireOwnerId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("PluginId must not be empty.", nameof(value));
        var id = Normalize(value);
        // Windows removes trailing dots from directory names. Such IDs cannot
        // provide a distinct, stable owner for plugin-scoped persistence.
        if (id.EndsWith(".", StringComparison.Ordinal))
            throw new ArgumentException("PluginId must not end with a dot.", nameof(value));
        return id;
    }

    public static string Normalize(string? value, string fallback = "Plugin")
    {
        var raw = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        var chars = raw.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_').ToArray();
        return new string(chars);
    }
}
