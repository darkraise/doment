using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Core.Timing;
using Doment.Protocol.Media;
using Doment.Simulation;

namespace Doment.Core.Tests;

/// <summary>
/// Acceptance tests of the media sources spec that step the transport cores over the link model in virtual time.
/// </summary>
[Collection(TimedGroup.Name)]
public sealed class MediaSourcesAcceptance
{
    // Media transport's A7 (1% random loss, seed 7), A8 (5%, seed 8), A9 (Gilbert-Elliott 0.002 / 0.25 / 1.0, seed 9)
    // and A31 (frame 600 and the first recovery frame dropped, 1,200 frames) runs, at their settings in
    // media-transport.acceptance.cs.
    [Theory]
    [InlineData("a7")]
    [InlineData("a8")]
    [InlineData("a9")]
    [InlineData("a31")]
    public void decode_order_follows_references_under_loss(string run)
    {
        ScenarioResult result = new TransportScenario(Settings(run)).Run();
        IReadOnlyList<DecodedRecord> order = result.DecodeOrder;

        Assert.NotEmpty(order);
        Assert.Equal(FrameKind.Key, order[0].Kind);
        for (int i = 0; i < order.Count; i++)
        {
            DecodedRecord record = order[i];
            if (i > 0)
            {
                Assert.True(record.Frame > order[i - 1].Frame, $"{run}: frame {record.Frame} follows {order[i - 1].Frame}");
            }
            switch (record.Kind)
            {
                case FrameKind.Key:
                    Assert.True(
                        record.Reference == record.Frame,
                        $"{run}: key frame {record.Frame} references {record.Reference}"
                    );
                    break;
                case FrameKind.Delta:
                    Assert.True(i > 0, $"{run}: delta frame {record.Frame} is decoded first");
                    Assert.True(
                        record.Reference == order[i - 1].Frame,
                        $"{run}: delta frame {record.Frame} references {record.Reference}, previous {order[i - 1].Frame}"
                    );
                    break;
                default:
                    bool known = false;
                    for (int j = Math.Max(0, i - 64); j < i; j++)
                    {
                        known |= order[j].Frame == record.Reference;
                    }
                    Assert.True(
                        known && record.Reference < record.Frame,
                        $"{run}: recovery frame {record.Frame} references {record.Reference}"
                    );
                    break;
            }
        }
    }

    [Theory]
    [InlineData("desktop", 30000, new[] { "still", "typing", "scroll", "drag", "video" })]
    [InlineData("game", 50000, new[] { "motion", "cut" })]
    public void a3_trace_shapes(string content, int bitrateKbps, string[] labels)
    {
        string path = Path.Combine(RepositoryRoot(), "tools", "media-traces", $"{content}-1440p120.trace");
        TraceResult read = TraceReader.Read(path);
        Assert.True(read.Trace is not null, read.Rejection?.Message(path));
        Trace trace = read.Trace;

        Assert.Equal(
            (content, 2560, 1440, 120, bitrateKbps, "x264"),
            (trace.Content, trace.Width, trace.Height, trace.FramesPerSecond, trace.BitrateKbps, trace.Encoder)
        );
        Assert.Equal(3600, trace.Sizes.Length);
        Assert.NotNull(trace.Segments);
        Assert.All(trace.Segments, label => Assert.Contains(label, labels));
        Assert.Equal(labels.Order(), trace.Segments.Distinct().Order());

        long budget = trace.BudgetBytes;
        Assert.True(trace.Key[0], "the first frame is not a key frame");
        for (int i = 0; i < trace.Sizes.Length; i++)
        {
            long size = trace.Sizes[i];
            Assert.True(size <= 4 * budget, $"frame {i} is {size} bytes, above 4 x the budget {budget}");
            Assert.True(!trace.Key[i] || size >= 2 * budget, $"key frame {i} is {size} bytes, below 2 x the budget {budget}");
            Assert.True(
                trace.Segments[i] != "cut" || 2 * size >= 3 * budget,
                $"cut frame {i} is {size} bytes, below 1.5 x the budget {budget}"
            );
        }

        long[] sorted = [.. trace.Sizes.Select(size => (long)size).Order()];
        long median = Percentiles.NearestRank(sorted, 0.5);
        if (content == "desktop")
        {
            long p99 = Percentiles.NearestRank(sorted, 0.99);
            Assert.True(100 * median <= 5 * budget, $"median {median} is above 5% of the budget {budget}");
            Assert.True(2 * p99 >= budget, $"p99 {p99} is below 50% of the budget {budget}");
        }
        else
        {
            Assert.True(
                2 * median >= budget && 100 * median <= 110 * budget,
                $"median {median} is outside 50% to 110% of the budget {budget}"
            );
        }
    }

    internal static string RepositoryRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "doment.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("no doment.slnx above " + AppContext.BaseDirectory);
    }

    private static ScenarioSettings Settings(string run) =>
        run switch
        {
            "a7" => Minute(LinkProfile.Default with { Loss = 0.01 }, 7),
            "a8" => Minute(LinkProfile.Default with { Loss = 0.05 }, 8),
            "a9" => Minute(LinkProfile.Default with { Burst = new GilbertElliott(0.002, 0.25, 1.0) }, 9),
            _ => new ScenarioSettings { Frames = 1200, Drop = DroppedRecovery() },
        };

    private static ScenarioSettings Minute(LinkProfile link, ulong seed) =>
        new()
        {
            Frames = 7200,
            Down = link,
            Up = link,
            Seed = seed,
        };

    private static Func<ScenarioPacket, bool> DroppedRecovery()
    {
        uint? answer = null;
        return packet =>
        {
            if (!packet.Down || packet.Type != MediaType.Media)
            {
                return false;
            }
            if (packet.Recovery && answer is null)
            {
                answer = packet.Frame;
            }
            return packet.Frame == 600 || packet.Frame == answer;
        };
    }
}
