using System.Text.Json;
using System.Text.Json.Nodes;
using Doment.Bench.Tests;
using Doment.Core.Timing;

namespace Doment.EndToEnd.Tests;

[Collection(EndToEndGroup.Name)]
public sealed class HarnessScenarioTests(SimulationBuild build)
{
    private const int Anchor = 30;
    private static readonly string[] Stages = ["encode", "send", "receive", "decode", "present", "endToEnd"];

    [Fact]
    public void Attribution()
    {
        JsonObject delayed = S.Profile(delayMs: 10);
        string[] client =
        [
            "sh",
            "-c",
            "i=0; until grep -q '^listening ' ../agent.log 2>/dev/null; do i=$((i + 1)); [ \"$i\" -ge 200 ] && exit 9; "
                + "sleep 0.05; done; exec doment connect 10.0.0.1:9300 --frames 600 --fps 60 --decode-ms 2 --report report.json",
        ];
        JsonObject scenario = S.Scenario(
            [S.Net("lan", "10.0.0.0/24")],
            [
                S.Node(
                    "agent",
                    "lan",
                    "10.0.0.1",
                    ["doment-agent", "listen", "--port", "9300", "--encode-ms", "4"],
                    up: delayed,
                    down: delayed.DeepClone().AsObject()
                ),
                S.Node("client", "lan", "10.0.0.2", client, wait: true),
            ]
        );

        JsonElement report = Run(scenario, seed: 1);

        Assert.Equal(0, report.GetProperty("exitCode").GetInt32());
        JsonElement stages = report.GetProperty("stages");
        AssertP50(stages, "encode", 4, 6);
        AssertP50(stages, "receive", 9.5, 12);
        AssertP50(stages, "decode", 2, 4);
        AssertP50(stages, "present", 0, 16.7);
        AssertP50(stages, "endToEnd", 16, 40);
        JsonElement delivery = report.GetProperty("delivery");
        long timed = delivery.GetProperty("onTime").GetInt64() + delivery.GetProperty("late").GetInt64();
        foreach (string stage in Stages)
        {
            Assert.True(stages.GetProperty(stage).GetProperty("count").GetInt64() == timed, $"{stage} count against {timed}");
        }
    }

    [Fact]
    public void Offset()
    {
        JsonElement report = Run(Scenario("offset.json"), seed: null);

        JsonElement clock = report.GetProperty("clock");
        long offset = clock.GetProperty("offsetNs").GetInt64();
        long bound = clock.GetProperty("boundNs").GetInt64();
        long maxBound = clock.GetProperty("maxBoundNs").GetInt64();
        Assert.True(Math.Abs(offset - -1_000_000_000_000) <= bound, $"offsetNs {offset}, boundNs {bound}");
        Assert.True(maxBound <= 2_000_000, $"maxBoundNs {maxBound}");
        AssertP50(report.GetProperty("stages"), "receive", -0.5, 2);
    }

    [Fact]
    public void Delivery()
    {
        JsonElement report = Run(Scenario("clean.json"), seed: null);

        JsonElement delivery = report.GetProperty("delivery");
        long Count(string name) => delivery.GetProperty(name).GetInt64();
        Assert.True(Count("onTime") * 100 >= Count("shown") * 99, $"onTime against shown: {delivery}");
        JsonElement[] frames = [.. report.GetProperty("frames").EnumerateArray()];
        JsonElement[] afterAnchor = [.. frames.Where(f => f.GetProperty("frame").GetInt64() >= Anchor)];
        long replacedAfter = afterAnchor.LongCount(f => Class(f) == "replaced");
        Assert.True(replacedAfter * 100 <= afterAnchor.Length, $"{replacedAfter} replaced of {afterAnchor.Length} from {Anchor}");
        long lost = Count("ringDrops") + Count("encodeFailed") + Count("lostInNetwork") + Count("decodeFailed");
        Assert.True(lost * 100 <= Count("captured"), $"lost against captured: {delivery}");

        Assert.Equal(
            frames.Select(f => f.GetProperty("frame").GetInt64()).Order(),
            frames.Select(f => f.GetProperty("frame").GetInt64())
        );
        foreach (string name in new[] { "onTime", "late", "untimed", "decodeFailed", "replaced" })
        {
            Assert.True(frames.LongCount(f => Class(f) == name) == Count(name), $"{name} records against {delivery}");
        }

        Assert.True(frames.LongCount(f => Class(f) == "lostInNetwork") <= Count("lostInNetwork"));
        Assert.DoesNotContain(frames, f => Class(f) is "ringDrops" or "encodeFailed");

        long[] endToEnd =
        [
            .. frames
                .Where(f => Class(f) is "onTime" or "late")
                .Select(f => f.GetProperty("presentedNs").GetInt64() - f.GetProperty("captureNs").GetInt64())
                .Order(),
        ];
        JsonElement stage = report.GetProperty("stages").GetProperty("endToEnd");
        Assert.Equal(endToEnd.Length, stage.GetProperty("count").GetInt32());
        Assert.NotEmpty(endToEnd);
        Assert.Equal(endToEnd[0], stage.GetProperty("minNs").GetInt64());
        Assert.Equal(endToEnd[^1], stage.GetProperty("maxNs").GetInt64());
        Assert.Equal(Percentiles.NearestRank(endToEnd, 0.5), stage.GetProperty("p50Ns").GetInt64());
        Assert.Equal(Percentiles.NearestRank(endToEnd, 0.99), stage.GetProperty("p99Ns").GetInt64());
    }

    private static string Class(JsonElement frame) => frame.GetProperty("class").GetString()!;

    private static void AssertP50(JsonElement stages, string stage, double lowMs, double highMs)
    {
        JsonElement p50 = stages.GetProperty(stage).GetProperty("p50Ns");
        Assert.True(p50.ValueKind == JsonValueKind.Number, $"{stage} has no p50: {stages}");
        double ms = p50.GetInt64() / 1e6;
        Assert.True(ms >= lowMs && ms <= highMs, $"{stage} p50 {ms} ms, expected {lowMs} to {highMs}");
    }

    private JsonObject Scenario(string file) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(build.Root, "tools", "harness", file)))!.AsObject();

    private static JsonElement Run(JsonObject scenario, ulong? seed)
    {
        var environment = new Dictionary<string, string?> { ["PATH"] = Environment.GetEnvironmentVariable("PATH") };
        using BenchRun run = BenchRun.Execute(scenario, [], seed: seed, environment: environment);
        run.AssertExit(0);
        string path = Path.Combine(run.Out, "nodes", "client", "report.json");
        Assert.True(File.Exists(path), $"no report at {path}\n{run.Log("client")}");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.Clone();
    }
}
