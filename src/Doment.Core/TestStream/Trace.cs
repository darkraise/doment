using System.Security;
using System.Text;
using System.Text.Unicode;
using Doment.Protocol.Media;

namespace Doment.Core.TestStream;

/// <summary>A recorded frame-size trace: its header and one size, key flag and optional segment label per frame.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Performance",
    "CA1819",
    Justification = "The field types are fixed by the media sources plan's Contracts; a trace is read once and replayed."
)]
public sealed record Trace(
    string Content,
    int Width,
    int Height,
    int FramesPerSecond,
    int BitrateKbps,
    string Encoder,
    int[] Sizes,
    bool[] Key,
    string[]? Segments
)
{
    public int BudgetBytes => BitrateKbps * 125 / FramesPerSecond;
}

public readonly record struct TraceRejection(string Reason, int? Line)
{
    public string Message(string path) => Line is { } line ? $"trace {path} line {line}: {Reason}" : $"trace {path}: {Reason}";
}

public readonly record struct TraceResult(Trace? Trace, TraceRejection? Rejection);

/// <summary>Reads a trace (media sources spec, sections 4 and 8); returns a trace or a rejection and never throws.</summary>
public static class TraceReader
{
    public const int MaxFileBytes = 32 * 1024 * 1024;

    private const int MaxLabelBytes = 32;
    private const int MinSide = 1;
    private const int MinBitrateKbps = 500;

    public static TraceResult Read(string path)
    {
        byte[] bytes;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > MaxFileBytes)
            {
                return Rejected("unreadable", null);
            }

            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        catch (Exception e)
            when (e
                    is IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or NotSupportedException
                        or SecurityException
            )
        {
            return Rejected("unreadable", null);
        }

        return Parse(bytes);
    }

    public static TraceResult Parse(ReadOnlySpan<byte> bytes)
    {
        string content = "";
        string encoder = "";
        int width = 0;
        int height = 0;
        int fps = 0;
        int bitrate = 0;
        var sizes = new List<int>();
        var keys = new List<bool>();
        List<string>? segments = null;
        bool labelled = false;
        bool anyKey = false;
        int lineNumber = 0;
        int frameLines = 0;
        Span<Range> tokens = stackalloc Range[8];

        while (!bytes.IsEmpty)
        {
            lineNumber++;
            int end = bytes.IndexOf((byte)'\n');
            ReadOnlySpan<byte> line = end < 0 ? bytes : bytes[..end];
            if (end < 0 || line.Contains((byte)'\r') || !Utf8.IsValid(line))
            {
                return Rejected("encoding", lineNumber);
            }
            bytes = bytes[(end + 1)..];

            int count = Split(line, tokens);
            if (lineNumber == 1)
            {
                string? headerRule = ParseHeader(
                    line,
                    tokens[..Math.Max(count, 0)],
                    out content,
                    out width,
                    out height,
                    out fps,
                    out bitrate,
                    out encoder
                );
                if (headerRule is not null)
                {
                    return Rejected(headerRule, 1);
                }
                continue;
            }

            frameLines++;
            if (count is < 2 or > 3)
            {
                return Rejected("frame", lineNumber);
            }

            ReadOnlySpan<byte> kind = line[tokens[0]];
            ReadOnlySpan<byte> label = count == 3 ? line[tokens[2]] : default;
            if (
                !(kind.SequenceEqual("k"u8) || kind.SequenceEqual("d"u8))
                || !TryDecimal(line[tokens[1]], MediaLimits.MaxFrameBytes + 1L, out long size)
                || (count == 3 && !IsLabel(label))
            )
            {
                return Rejected("frame", lineNumber);
            }

            if (size is 0 or > MediaLimits.MaxFrameBytes)
            {
                return Rejected("frame-bytes", lineNumber);
            }

            if (frameLines == 1)
            {
                labelled = count == 3;
                segments = labelled ? [] : null;
            }
            else if (labelled != (count == 3))
            {
                return Rejected("segments", lineNumber);
            }

            bool key = kind[0] == (byte)'k';
            anyKey |= key;
            if (frameLines <= MediaLimits.MaxFrames)
            {
                sizes.Add((int)size);
                keys.Add(key);
                segments?.Add(LabelString(label, segments));
            }
        }

        if (lineNumber == 0)
        {
            return Rejected("header", 1);
        }
        if (frameLines > MediaLimits.MaxFrames)
        {
            return Rejected("frame-count", MediaLimits.MaxFrames + 2);
        }
        if (frameLines == 0)
        {
            return Rejected("frame-count", null);
        }
        if (!anyKey)
        {
            return Rejected("no-key", null);
        }

        return new TraceResult(
            new Trace(content, width, height, fps, bitrate, encoder, [.. sizes], [.. keys], segments?.ToArray()),
            null
        );
    }

    private static string? ParseHeader(
        ReadOnlySpan<byte> line,
        ReadOnlySpan<Range> tokens,
        out string content,
        out int width,
        out int height,
        out int fps,
        out int bitrate,
        out string encoder
    )
    {
        content = "";
        encoder = "";
        width = 0;
        height = 0;
        fps = 0;
        bitrate = 0;
        if (
            tokens.Length != 7
            || !line[tokens[0]].SequenceEqual("doment-trace"u8)
            || !line[tokens[1]].SequenceEqual("1"u8)
            || !IsLabel(line[tokens[2]])
            || !IsLabel(line[tokens[6]])
        )
        {
            return "header";
        }

        ReadOnlySpan<byte> size = line[tokens[3]];
        int x = size.IndexOf((byte)'x');
        const long cap = int.MaxValue;
        if (
            x < 0
            || !TryDecimal(size[..x], cap, out long w)
            || !TryDecimal(size[(x + 1)..], cap, out long h)
            || !TryDecimal(line[tokens[4]], cap, out long f)
            || !TryDecimal(line[tokens[5]], cap, out long b)
        )
        {
            return "header";
        }

        if (
            w is < MinSide or > MediaLimits.MaxSide
            || h is < MinSide or > MediaLimits.MaxSide
            || f is < MediaLimits.MinFramesPerSecond or > MediaLimits.MaxFramesPerSecond
            || b is < MinBitrateKbps or > MediaLimits.MaxBitrateKbps
        )
        {
            return "header-bounds";
        }

        content = Encoding.ASCII.GetString(line[tokens[2]]);
        encoder = Encoding.ASCII.GetString(line[tokens[6]]);
        (width, height, fps, bitrate) = ((int)w, (int)h, (int)f, (int)b);
        return null;
    }

    // The ranges of the space-separated tokens, or -1 when there are more than the destination holds; two adjacent
    // spaces give an empty token, which no rule accepts.
    private static int Split(ReadOnlySpan<byte> line, Span<Range> tokens)
    {
        int count = 0;
        int start = 0;
        for (int i = 0; i <= line.Length; i++)
        {
            if (i < line.Length && line[i] != (byte)' ')
            {
                continue;
            }
            if (count == tokens.Length)
            {
                return -1;
            }
            tokens[count++] = new Range(start, i);
            start = i + 1;
        }
        return count;
    }

    // Saturates at cap, so a size of any digit count is read as a number rather than overflowing.
    private static bool TryDecimal(ReadOnlySpan<byte> text, long cap, out long value)
    {
        value = 0;
        if (text.IsEmpty)
        {
            return false;
        }
        foreach (byte c in text)
        {
            if (c is < (byte)'0' or > (byte)'9')
            {
                return false;
            }
            value = Math.Min(cap, value * 10 + (c - '0'));
        }
        return true;
    }

    private static bool IsLabel(ReadOnlySpan<byte> text)
    {
        if (text.IsEmpty || text.Length > MaxLabelBytes)
        {
            return false;
        }
        foreach (byte c in text)
        {
            if (c is not ((>= (byte)'a' and <= (byte)'z') or (>= (byte)'0' and <= (byte)'9') or (byte)'-'))
            {
                return false;
            }
        }
        return true;
    }

    // Consecutive frames usually share a label: reuse the previous string rather than allocate one per line.
    private static string LabelString(ReadOnlySpan<byte> label, List<string> segments)
    {
        if (segments.Count > 0 && Encoding.ASCII.GetByteCount(segments[^1]) == label.Length)
        {
            string previous = segments[^1];
            bool same = true;
            for (int i = 0; i < label.Length && same; i++)
            {
                same = previous[i] == label[i];
            }
            if (same)
            {
                return previous;
            }
        }
        return Encoding.ASCII.GetString(label);
    }

    private static TraceResult Rejected(string reason, int? line) => new(null, new TraceRejection(reason, line));
}
