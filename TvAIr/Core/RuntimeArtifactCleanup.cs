namespace TvAIr.Core;

internal sealed record RuntimeArtifactCleanupResult(int Deleted, IReadOnlyList<string> Failures)
{
    internal string Status => Failures.Count == 0 ? "OK" : "PARTIAL";
}

internal static class RuntimeArtifactCleanup
{
    internal static RuntimeArtifactCleanupResult DeleteReleasedFiles(IEnumerable<string> paths, string runtimeDirectory, Func<string, bool> isRetained)
    {
        var deleted = 0; var failures = new List<string>();
        var root = Path.GetFullPath(runtimeDirectory).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)+Path.DirectorySeparatorChar;
        foreach (var path in paths)
        {
            if (isRetained(path)) continue;
            try
            {
                var full = Path.GetFullPath(path);
                var extension = Path.GetExtension(full);
                if (!full.StartsWith(root,StringComparison.OrdinalIgnoreCase)
                    || !Path.GetFileName(full).StartsWith("record_",StringComparison.OrdinalIgnoreCase)
                    || extension is not (".json" or ".jsonl" or ".signal"))
                { failures.Add($"{Path.GetFileName(path)}:outside_runtime_artifact_scope"); continue; }
                if (Directory.Exists(full)) { failures.Add($"{Path.GetFileName(path)}:directory_owner_required"); continue; }
                if (File.Exists(full)) { File.Delete(full); deleted++; }
            }
            catch (Exception ex) { failures.Add($"{Path.GetFileName(path)}:{ex.GetType().Name}:0x{ex.HResult:X8}"); }
        }
        return new RuntimeArtifactCleanupResult(deleted, failures);
    }
}
