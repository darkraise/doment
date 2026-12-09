using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Simulation;

namespace Doment.Core.Tests;

public sealed class ContentModelTests
{
    [Theory]
    [InlineData("desktop")]
    [InlineData("game")]
    public void a7_matches_trace_per_state(string content)
    {
        const int Frames = 432_000;
        Trace trace = ContentModelFitTests.Committed(content);
        ContentModelData data = Model(content);
        int budget = trace.BudgetBytes;
        var model = new ContentModel(data, 1);
        Dictionary<string, List<double>> drawn = data.States.ToDictionary(s => s.Label, _ => new List<double>());
        for (int i = 0; i < Frames; i++)
        {
            List<double> sizes = drawn[model.CurrentState];
            sizes.Add(model.Next(FrameKind.Delta, budget));
        }

        string[] labels = trace.Segments!;
        foreach (ContentState state in data.States)
        {
            double[] recorded =
            [
                .. Enumerable
                    .Range(0, labels.Length)
                    .Where(i => labels[i] == state.Label && !trace.Key[i])
                    .Select(i => (double)trace.Sizes[i])
                    .Order(),
            ];
            double[] synthetic = [.. drawn[state.Label].Order()];
            foreach (double p in (double[])[0.1, 0.5, 0.9, 0.99])
            {
                double expected = ContentModelFitTests.Quantile(recorded, p);
                double actual = ContentModelFitTests.Quantile(synthetic, p);
                double tolerance = expected < 1333 ? 200 : 0.15 * expected;
                Assert.True(
                    Math.Abs(actual - expected) <= tolerance,
                    $"{content} {state.Label} p{p * 100:0}: drawn {actual:0}, trace {expected:0}"
                );
            }

            double share = (double)synthetic.Length / Frames;
            double traceShare = (double)labels.Count(l => l == state.Label) / labels.Length;
            Assert.True(
                Math.Abs(share - traceShare) <= 0.05,
                $"{content} {state.Label}: share {share:P2}, trace {traceShare:P2}"
            );
        }
    }

    [Fact]
    public void a8_seeded_and_covers_states()
    {
        Assert.Equal(Run(ContentModels.Desktop, 1), Run(ContentModels.Desktop, 1));
        Assert.Equal(Run(ContentModels.Game, 1), Run(ContentModels.Game, 1));
        Assert.NotEqual(Run(ContentModels.Desktop, 1), Run(ContentModels.Desktop, 2));
        Assert.NotEqual(Run(ContentModels.Game, 1), Run(ContentModels.Game, 2));

        Assert.True(FirstFrameIn(ContentModels.Desktop, ["still", "typing", "scroll", "drag", "video"]) < 5400);
        Assert.True(FirstFrameIn(ContentModels.Game, ["cut"]) < 1200);
    }

    [Fact]
    public void a19_line_of_states_cycles()
    {
        string[] labels = [.. Enumerable.Repeat("a", 100), .. Enumerable.Repeat("b", 50), .. Enumerable.Repeat("c", 30)];
        int[] sizes = [.. labels.Select((_, i) => 1_000 + 13 * i)];
        bool[] key = [.. labels.Select((_, i) => i == 0)];
        var trace = new Trace("line", 64, 64, 120, 30_000, "x264", sizes, key, labels);
        var model = new ContentModel(ContentModelFitTests.Fit("line", trace), 1);

        var entries = new Dictionary<string, int>
        {
            ["a"] = 0,
            ["b"] = 0,
            ["c"] = 0,
        };
        string? previous = null;
        for (int i = 0; i < 36_000; i++)
        {
            if (model.CurrentState != previous)
            {
                previous = model.CurrentState;
                entries[previous]++;
            }
            model.Next(FrameKind.Delta, 31_250);
        }

        // 36,000 frames over a mean cycle of 180 frames: about 200 visits of each state.
        Assert.All(entries.Values, visits => Assert.True(visits >= 100, $"{visits} visits"));
    }

    [Fact]
    public void dwell_and_key_rules()
    {
        // A mean dwell of 1 always lasts 1 frame.
        var alternating = new ContentModel(TwoStates(1, 1, 2.5), 1);
        for (int i = 0; i < 1000; i++)
        {
            Assert.Equal(i % 2 == 0 ? "x" : "y", alternating.CurrentState);
            alternating.Next(FrameKind.Delta, 1000);
        }

        // A mean of 10 gives dwells from 5 to 15.
        var tens = new ContentModel(TwoStates(10, 1, 2.5), 1);
        var dwells = new List<int>();
        int run = 0;
        for (int i = 0; i < 100_000; i++)
        {
            if (tens.CurrentState == "x")
            {
                run++;
            }
            else if (run > 0)
            {
                dwells.Add(run);
                run = 0;
            }
            tens.Next(FrameKind.Delta, 1000);
        }
        Assert.Equal(5, dwells.Min());
        Assert.Equal(15, dwells.Max());

        // A key frame is max(budget, KeyRelative × budget), draws no size and takes one frame of the state.
        Assert.Equal(2500, new ContentModel(TwoStates(1000, 1, 2.5), 1).Next(FrameKind.Key, 1000));
        Assert.Equal(1000, new ContentModel(TwoStates(1000, 1, 0.5), 1).Next(FrameKind.Key, 1000));
        var afterKey = new ContentModel(TwoStates(1000, 1, 2.5), 7);
        var noKey = new ContentModel(TwoStates(1000, 1, 2.5), 7);
        afterKey.Next(FrameKind.Key, 1000);
        Assert.Equal(noKey.Next(FrameKind.Delta, 1000), afterKey.Next(FrameKind.Delta, 1000));
        var keyed = new ContentModel(TwoStates(1, 1, 2.5), 1);
        keyed.Next(FrameKind.Key, 1000);
        Assert.Equal("y", keyed.CurrentState);

        // The model starts in the state of the trace's first frame.
        string[] labels = ["b", "b", "a", "a", "b"];
        var trace = new Trace(
            "start",
            64,
            64,
            120,
            30_000,
            "x264",
            [5000, 100, 200, 300, 400],
            [true, false, false, false, false],
            labels
        );
        Assert.Equal("b", new ContentModel(ContentModelFitTests.Fit("start", trace), 1).CurrentState);
    }

    // A16 for the encoder with each content source: no allocation after frame 120, over 5,400 frames for the desktop
    // (a state change and the replay's wrap are measured) and 1,200 for the game.
    [Theory]
    [InlineData("desktop", false, 5400)]
    [InlineData("desktop", true, 5400)]
    [InlineData("game", false, 1200)]
    [InlineData("game", true, 1200)]
    public void allocates_nothing_per_frame(string content, bool replay, int frames)
    {
        Trace trace = ContentModelFitTests.Committed(content);
        IFrameSizes sizes = replay ? new TraceReplay(trace) : new ContentModel(Model(content), 1);
        using var encoder = new ReferenceEncoder(new ManualClock(), TimeSpan.Zero, sizes);
        Assert.Equal(CodecStatus.Ok, encoder.Start(new VideoFormat(64, 64, 120)));
        var destination = new byte[4 * trace.BudgetBytes];
        var directive = new FrameDirective(trace.BitrateKbps, false, null);
        var surface = new Surface();
        long before = 0;
        int failed = 0;
        for (uint frame = 1; frame <= frames; frame++)
        {
            if (frame == 121)
            {
                before = GC.GetAllocatedBytesForCurrentThread();
            }
            var captured = new CapturedFrame(frame, 0, 64, 64, surface);
            if (encoder.Encode(captured, directive, destination, out EncodedFrame _) != CodecStatus.Ok)
            {
                failed++;
            }
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, failed);
        Assert.Equal(0, allocated);
    }

    private static ContentModelData Model(string content) => content == "desktop" ? ContentModels.Desktop : ContentModels.Game;

    // Sizes and states of 5,400 frames with a key request every 600 frames and a recovery request every 97.
    private static List<(int Size, string State)> Run(ContentModelData data, ulong seed)
    {
        var model = new ContentModel(data, seed);
        var frames = new List<(int, string)>();
        for (int i = 0; i < 5400; i++)
        {
            FrameKind kind =
                i % 600 == 0 ? FrameKind.Key
                : i % 97 == 0 ? FrameKind.Recovery
                : FrameKind.Delta;
            string state = model.CurrentState;
            frames.Add((model.Next(kind, 31_250), state));
        }
        return frames;
    }

    // The first frame by which the model has been in every one of the states.
    private static int FirstFrameIn(ContentModelData data, string[] states)
    {
        var model = new ContentModel(data, 1);
        var seen = new HashSet<string>();
        for (int i = 0; i < 100_000; i++)
        {
            seen.Add(model.CurrentState);
            if (states.All(seen.Contains))
            {
                return i;
            }
            model.Next(FrameKind.Delta, 31_250);
        }
        return int.MaxValue;
    }

    // x (dwell mean xDwell) and y (dwell mean yDwell), each moving to the other; x's sizes are 0.1 to 1 of the budget.
    private static ContentModelData TwoStates(double xDwell, double yDwell, double keyRelative)
    {
        double[] quantiles = [0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 0.9, 0.95, 0.99, 0.995, 0.999, 1];
        return new ContentModelData(
            "two",
            [new("x", quantiles, xDwell, [0, 1]), new("y", quantiles, yDwell, [1, 0])],
            keyRelative
        );
    }

    private sealed class Surface : IFrameSurface;
}
