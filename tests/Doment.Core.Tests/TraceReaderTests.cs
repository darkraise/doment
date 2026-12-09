using System.Text;
using Doment.Core.TestStream;

namespace Doment.Core.Tests;

public sealed class TraceReaderTests : IDisposable
{
    private const string Header = "doment-trace 1 game 2560x1440 120 50000 x264\n";

    private readonly string root = Directory.CreateTempSubdirectory("doment-trace-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Theory]
    [InlineData("bad-magic", "header", 1)]
    [InlineData("version-2", "header", 1)]
    [InlineData("width-7681", "header-bounds", 1)]
    [InlineData("height-0", "header-bounds", 1)]
    [InlineData("fps-121", "header-bounds", 1)]
    [InlineData("bitrate-499", "header-bounds", 1)]
    [InlineData("bitrate-100001", "header-bounds", 1)]
    [InlineData("kind-x-line-3", "frame", 3)]
    [InlineData("size-12a-line-2", "frame", 2)]
    [InlineData("label-upper-line-2", "frame", 2)]
    [InlineData("size-0-line-2", "frame-bytes", 2)]
    [InlineData("size-8388609-line-3", "frame-bytes", 3)]
    [InlineData("size-huge-line-4", "frame-bytes", 4)]
    [InlineData("labels-2-not-4", "segments", 4)]
    [InlineData("frames-432001", "frame-count", 432_002)]
    [InlineData("frames-432001-then-bad", "frame-count", 432_002)]
    [InlineData("header-only", "frame-count", null)]
    [InlineData("no-key", "no-key", null)]
    [InlineData("no-final-lf", "encoding", 3)]
    [InlineData("cr-line-2", "encoding", 2)]
    [InlineData("utf8-line-3", "encoding", 3)]
    [InlineData("too-large", "unreadable", null)]
    [InlineData("missing", "unreadable", null)]
    public void a1_rejections(string row, string reason, int? line)
    {
        TraceResult result = row switch
        {
            "too-large" => TraceReader.Read(FileOf(new byte[32 * 1024 * 1024 + 1])),
            "missing" => TraceReader.Read(Path.Combine(root, "missing.trace")),
            _ => TraceReader.Parse(Bytes(row)),
        };

        Assert.Null(result.Trace);
        TraceRejection rejection = Assert.NotNull(result.Rejection);
        Assert.Equal(new TraceRejection(reason, line), rejection);
        Assert.Equal(line is { } n ? $"trace p line {n}: {reason}" : $"trace p: {reason}", rejection.Message("p"));
    }

    [Fact]
    public void reads_well_formed_trace()
    {
        TraceResult result = TraceReader.Read(
            FileOf(Encoding.UTF8.GetBytes(Header + "k 30000 motion\nd 20000 motion\nd 41000 cut\n"))
        );

        Assert.Null(result.Rejection);
        Trace trace = Assert.IsType<Trace>(result.Trace);
        Assert.Equal("game", trace.Content);
        Assert.Equal(2560, trace.Width);
        Assert.Equal(1440, trace.Height);
        Assert.Equal(120, trace.FramesPerSecond);
        Assert.Equal(50000, trace.BitrateKbps);
        Assert.Equal("x264", trace.Encoder);
        Assert.Equal([30000, 20000, 41000], trace.Sizes);
        Assert.Equal([true, false, false], trace.Key);
        Assert.Equal(["motion", "motion", "cut"], Assert.IsType<string[]>(trace.Segments));
        Assert.Equal(52_083, trace.BudgetBytes);
    }

    [Fact]
    public void a_trace_without_labels_has_no_segments()
    {
        TraceResult result = TraceReader.Parse(Encoding.UTF8.GetBytes(Header + "k 30000\nd 20000\n"));

        Trace trace = Assert.IsType<Trace>(result.Trace);
        Assert.Null(trace.Segments);
        Assert.Equal([30000, 20000], trace.Sizes);
    }

    private static byte[] Bytes(string row)
    {
        string text = row switch
        {
            "bad-magic" => "doment-trac 1 game 2560x1440 120 50000 x264\nk 100\n",
            "version-2" => "doment-trace 2 game 2560x1440 120 50000 x264\nk 100\n",
            "width-7681" => "doment-trace 1 game 7681x1440 120 50000 x264\nk 100\n",
            "height-0" => "doment-trace 1 game 2560x0 120 50000 x264\nk 100\n",
            "fps-121" => "doment-trace 1 game 2560x1440 121 50000 x264\nk 100\n",
            "bitrate-499" => "doment-trace 1 game 2560x1440 120 499 x264\nk 100\n",
            "bitrate-100001" => "doment-trace 1 game 2560x1440 120 100001 x264\nk 100\n",
            "kind-x-line-3" => Header + "k 100\nx 100\n",
            "size-12a-line-2" => Header + "k 12a\n",
            "label-upper-line-2" => Header + "k 100 Still\n",
            "size-0-line-2" => Header + "k 0\n",
            "size-8388609-line-3" => Header + "k 100\nd 8388609\n",
            "size-huge-line-4" => Header + "k 100\nd 100\nd 99999999999999999999\n",
            "labels-2-not-4" => Header + "k 100 still\nd 100 still\nd 100\n",
            "frames-432001" => Header + "k 1\n" + string.Concat(Enumerable.Repeat("d 1\n", 432_000)),
            "frames-432001-then-bad" => Header + "k 1\n" + string.Concat(Enumerable.Repeat("d 1\n", 432_000)) + "x 1\n",
            "header-only" => Header,
            "no-key" => Header + "d 100\nd 100\n",
            "no-final-lf" => Header + "k 100\nd 100",
            "cr-line-2" => Header + "k 100\r\n",
            "utf8-line-3" => Header + "k 100\n\u0001\n",
            _ => throw new ArgumentOutOfRangeException(nameof(row), row, null),
        };
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (row == "utf8-line-3")
        {
            bytes[Array.IndexOf(bytes, (byte)1)] = 0xFF;
        }
        return bytes;
    }

    private string FileOf(byte[] bytes)
    {
        string path = Path.Combine(root, $"{Guid.NewGuid():N}.trace");
        File.WriteAllBytes(path, bytes);
        return path;
    }
}
