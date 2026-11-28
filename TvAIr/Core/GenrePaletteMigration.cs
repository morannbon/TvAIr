namespace TvAIr.Core;

/// <summary>
/// Reads previously persisted genre colors without resetting user-customized themes.
/// Historical values are isolated here and never participate in the current palette catalog.
/// </summary>
internal static class GenrePaletteMigration
{
    // Built-in dark genre defaults saved by schema v2. These are not active palette definitions.
    private static readonly IReadOnlyDictionary<string, string> PreviousDarkDefaults =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["g-news"] = "#365f40",
            ["g-sports"] = "#355d7a",
            ["g-info"] = "#347066",
            ["g-drama"] = "#7a4540",
            ["g-music"] = "#356b78",
            ["g-variety"] = "#756128",
            ["g-movie"] = "#654b7e",
            ["g-anime"] = "#49578c",
            ["g-docu"] = "#6b5540",
            ["g-other"] = "#535960",
        };

    internal static string MigrateDarkDefault(string genreKey, string savedColor, int savedSchemaVersion, string currentDefault)
    {
        if (savedSchemaVersion >= SettingsDefaults.GenrePaletteSchemaVersion)
            return savedColor;

        return PreviousDarkDefaults.TryGetValue(genreKey, out var previousDefault)
            && string.Equals(savedColor, previousDefault, StringComparison.OrdinalIgnoreCase)
            ? currentDefault
            : savedColor;
    }
}
