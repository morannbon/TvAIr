using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TvAIr.Storage;

// All recording timeline producers append one snapshot per physical line.
// Final results belong to their separate result files and never replace this history.
internal static class RecordingRuntimeJsonl
{
    private static readonly byte[] NewLine = Encoding.UTF8.GetBytes(Environment.NewLine);
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static void Append(string path, object snapshot)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, Options);
        using var stream = new FileStream(full, FileMode.Append, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
        stream.Write(bytes);
        stream.Write(NewLine);
    }
}
