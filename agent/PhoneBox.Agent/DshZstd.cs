using System.Text;
using ZstdSharp;

namespace PhoneBox.Agent;

/// <summary>
/// Reads one zstd frame out of a DSH session log. DSH appends a frame per flush, so the newest events are at the end:
/// a log too large to read whole can still be read from its last frame, which is what keeps a big session's state and
/// conversation current instead of reporting whatever the beginning said.
/// </summary>
internal static class DshZstd
{
    /// <summary>The zstd frame magic, in the order the bytes appear in a file.</summary>
    private static readonly byte[] Magic = [0x28, 0xB5, 0x2F, 0xFD];

    /// <summary>How much decompressed text one read keeps; a session log's events are far smaller.</summary>
    internal const int MaxChars = 8 * 1024 * 1024;

    /// <summary>
    /// Decompress from <paramref name="offset"/> (a frame boundary) to the end of the file, keeping at most
    /// <paramref name="maxChars"/> characters. A frame still being written throws, as a truncated stream does.
    /// </summary>
    internal static string Read(FileStream file, long offset, int maxChars = MaxChars)
    {
        file.Position = offset;
        using var zstd = new DecompressionStream(file);
        var buffer = new byte[maxChars];
        var total = 0;
        int read;
        while (total < buffer.Length && (read = zstd.Read(buffer, total, buffer.Length - total)) > 0) total += read;
        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    /// <summary>
    /// Decompress from <paramref name="offset"/> to the end of the file and keep only the last
    /// <paramref name="maxChars"/> characters: the newest events, for a log whose decoded text is larger than the cap.
    /// The stream is walked once with a ring buffer, so the memory stays bounded whatever the log size.
    /// </summary>
    internal static string ReadLast(FileStream file, long offset, int maxChars = MaxChars)
    {
        file.Position = offset;
        using var zstd = new DecompressionStream(file);
        var ring = new byte[maxChars];
        var chunk = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = zstd.Read(chunk, 0, chunk.Length)) > 0)
        {
            for (var i = 0; i < read; i++) ring[(total + i) % maxChars] = chunk[i];
            total += read;
        }
        var len = (int)Math.Min(total, maxChars);
        var start = (int)((total - len) % maxChars);
        var buffer = new byte[len];
        if (start + len <= maxChars) Buffer.BlockCopy(ring, start, buffer, 0, len);
        else
        {
            var first = maxChars - start;
            Buffer.BlockCopy(ring, start, buffer, 0, first);
            Buffer.BlockCopy(ring, 0, buffer, first, len - first);
        }
        return Encoding.UTF8.GetString(buffer);
    }

    /// <summary>The first frame boundary at or after <paramref name="from"/>, or -1 when the window has none.</summary>
    internal static long FrameStartAtOrAfter(FileStream file, long from)
    {
        if (from < 0) from = 0;
        file.Position = from;
        var window = new byte[Math.Min(1 << 20, Math.Max(4, file.Length - from))];
        var got = file.Read(window, 0, window.Length);
        for (var i = 0; i + Magic.Length <= got; i++)
        {
            var match = true;
            for (var j = 0; j < Magic.Length; j++)
                if (window[i + j] != Magic[j]) { match = false; break; }
            if (match) return from + i;
        }
        return -1;
    }
}
