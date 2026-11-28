using System.Text;
namespace TvAIr.Core;

// Read a snapshot of the requested tail without scanning its historical prefix.
internal static class JsonlTailReader
{
    internal static IReadOnlyList<string> Read(string path, int maxLines)
    {
        if (maxLines <= 0) return Array.Empty<string>();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Read(stream, maxLines);
    }
    internal static IReadOnlyList<string> Read(Stream stream, int maxLines)
    {
        if (maxLines <= 0) return Array.Empty<string>();
        var position = stream.Length;
        var chunks = new List<byte[]>();
        var content = false; var lines = 0;
        while (position > 0)
        {
            var length = (int)Math.Min(65536, position);
            position -= length; stream.Position = position;
            var bytes = new byte[length]; stream.ReadExactly(bytes);
            var start = 0;
            for (var i = length - 1; i >= 0; i--)
            {
                if (bytes[i] == 10)
                {
                    if (content) lines++;
                    content = false;
                    if (lines >= maxLines) { start = i + 1; break; }
                }
                else if (bytes[i] != 13 && bytes[i] != 32 && bytes[i] != 9) content = true;
            }
            chunks.Add(start == 0 ? bytes : bytes.AsSpan(start).ToArray());
            if (lines >= maxLines) break;
        }
        var payload = new byte[chunks.Sum(x => x.Length)]; var offset = 0;
        for (var i = chunks.Count - 1; i >= 0; i--)
        { chunks[i].CopyTo(payload, offset); offset += chunks[i].Length; }
        return Encoding.UTF8.GetString(payload).TrimStart('\uFEFF').Split('\n')
            .Select(x => x.TrimEnd('\r')).Where(x => !string.IsNullOrWhiteSpace(x)).TakeLast(maxLines).ToArray();
    }
}
