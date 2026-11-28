using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Doment.Bench.Tests;

namespace Doment.EndToEnd.Tests;

[Collection(EndToEndGroup.Name)]
public sealed partial class BenchScenarioTests(SimulationBuild build)
{
    private const string Agent = "agent";
    private const string Client = "client";
    private static readonly string[] AgentCommand = ["doment-agent", "listen", "--port", "9300"];

    [Fact]
    public void CleanPath()
    {
        JsonObject scenario = S.Scenario(
            [S.Net("lan", "10.0.0.0/24")],
            [
                S.Node(Agent, "lan", "10.0.0.1", AgentCommand),
                S.Node(Client, "lan", "10.0.0.2", ClientCommand("10.0.0.1"), wait: true),
            ]
        );

        using BenchRun run = Execute(scenario, []);

        run.AssertExit(0);
        JsonElement json = ClientJson(run);
        Assert.True(json.GetProperty("accepted").GetBoolean());
        Assert.True(json.GetProperty("ended").GetBoolean());
        long complete = json.GetProperty("complete").GetInt64();
        foreach (string field in new[] { "incomplete", "late", "corrupt", "outOfOrder" })
        {
            Assert.True(json.GetProperty(field).GetInt64() == 0, $"{field} in {json}");
        }

        foreach (string node in new[] { Agent, Client })
        {
            JsonElement counters = run.ReportNode(node).GetProperty("counters");
            foreach (string counter in new[] { "rcvbufErrors", "tunTxDropped" })
            {
                Assert.True(
                    counters.GetProperty(counter).GetInt64() == 0,
                    $"{node} {counter} is {counters.GetProperty(counter)}"
                );
            }
        }

        string[] log = AgentLines(run);
        Assert.Contains("listening 0.0.0.0:9300", log);
        string open = Assert.Single(log, l => l.Contains(" open peer ", StringComparison.Ordinal));
        Assert.Matches(@" open peer 10\.0\.0\.2:\d+ 64x64 fps 60 frames 300$", open);
        string close = Assert.Single(log, l => l.Contains(" close peer ", StringComparison.Ordinal));
        Assert.Contains(" end bye ", close, StringComparison.Ordinal);
        Assert.EndsWith(" worker done", close, StringComparison.Ordinal);
        Assert.Equal(FramesSent(close), complete);
        Assert.True(complete >= 270, $"complete {complete}");
    }

    [Fact]
    public void ImpairedPath()
    {
        JsonObject impaired = S.Profile(delayMs: 20, jitterMs: 10, lossPercent: 5);
        JsonArray nats =
        [
            new JsonObject
            {
                ["name"] = "home-nat",
                ["inside"] = "home",
                ["outside"] = "internet",
                ["address"] = "203.0.113.1",
                ["type"] = "port-restricted-cone",
                ["ports"] = "preserve",
            },
        ];
        JsonObject scenario = S.Scenario(
            [S.Net("internet", "203.0.113.0/24"), S.Net("home", "192.168.1.0/24")],
            [
                S.Node(Agent, "internet", "203.0.113.10", AgentCommand, up: impaired),
                S.Node(
                    Client,
                    "home",
                    "192.168.1.2",
                    ClientCommand("203.0.113.10"),
                    wait: true,
                    up: impaired.DeepClone().AsObject()
                ),
            ],
            nats
        );

        using BenchRun run = Execute(scenario, ["loss"]);

        run.AssertExit(0);
        JsonElement json = ClientJson(run);
        Assert.True(json.GetProperty("ended").GetBoolean());
        Assert.Equal(0, json.GetProperty("corrupt").GetInt64());
        long complete = json.GetProperty("complete").GetInt64();
        long incomplete = json.GetProperty("incomplete").GetInt64();
        string[] log = AgentLines(run);
        string open = Assert.Single(log, l => l.Contains(" open peer ", StringComparison.Ordinal));
        string close = Assert.Single(log, l => l.Contains(" close peer ", StringComparison.Ordinal));
        Assert.True(complete + incomplete <= FramesSent(close), $"complete {complete} + incomplete {incomplete}; {close}");
        Assert.InRange(complete, 90, 210);
        Assert.NotEmpty(run.Packets("agent/up", "loss"));
        Assert.Contains(" open peer 203.0.113.1:", open, StringComparison.Ordinal);
        Assert.Contains(" close peer 203.0.113.1:", close, StringComparison.Ordinal);
    }

    [GeneratedRegex(@" frames (\d+) ")]
    private static partial Regex FramesField();

    // The bench starts every node at once, so the client waits for the agent's listening line before connecting.
    private static string[] ClientCommand(string agentAddress) =>
        [
            "sh",
            "-c",
            "i=0; until grep -q '^listening ' ../agent.log 2>/dev/null; do i=$((i + 1)); [ \"$i\" -ge 200 ] && exit 9; "
                + $"sleep 0.05; done; exec doment connect {agentAddress}:9300 --frames 300",
        ];

    private BenchRun Execute(JsonObject scenario, string[] provoked)
    {
        Assert.NotNull(build.Directory);
        var environment = new Dictionary<string, string?> { ["PATH"] = Environment.GetEnvironmentVariable("PATH") };
        return BenchRun.Execute(scenario, provoked, seed: 1, environment: environment);
    }

    private static JsonElement ClientJson(BenchRun run)
    {
        string log = run.Log(Client);
        string line = Assert.Single(log.Split('\n'), l => l.StartsWith('{'));
        using JsonDocument document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    }

    private static string[] AgentLines(BenchRun run) => run.Log(Agent).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static long FramesSent(string close)
    {
        Match match = FramesField().Match(close);
        Assert.True(match.Success, close);
        return long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }
}
