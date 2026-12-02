using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Doment.Bench.Tests.S;

namespace Doment.Bench.Tests;

[Collection("EndToEnd")]
public sealed class RunTests
{
    private const string Receiver0 = "10.0.0.3:4000";

    [Fact]
    public void CleanPathDeliversEverything()
    {
        using var run = BenchRun.Execute(OneNetwork(Sender(Receiver0, 10_000, 100)), []);

        run.AssertExit(0);
        Assert.Equal(Enumerable.Range(0, 10_000).Select(i => (long)i), ReceivedSeqs(run).Order());
        Assert.Equal(10_000, run.Packets("sender/up", "delivered").Count());
        Assert.Equal(10_000, run.Packets("receiver/down", "delivered").Count());
        AssertNoDrops(run);
        Assert.Equal("exited", run.ReportNode("sender").GetProperty("state").GetString());
        Assert.Equal(0, run.ReportNode("sender").GetProperty("exitCode").GetInt32());
        Assert.Equal("stopped", run.ReportNode("receiver").GetProperty("state").GetString());
    }

    [Fact]
    public void SeededLossCountsMatch()
    {
        using var run = BenchRun.Execute(
            OneNetwork(Sender(Receiver0, 20_000, 100), senderUp: Profile(lossPercent: 5)),
            ["loss"],
            seed: 42
        );

        run.AssertExit(0);
        var missing = Enumerable.Range(0, 20_000).Select(i => (long)i).Except(ReceivedSeqs(run)).ToHashSet();
        Assert.InRange(missing.Count, 900, 1_100);
        Assert.Equal(missing.Order(), run.Packets("sender/up", "loss").Select(p => p.GetProperty("seq").GetInt64()).Order());
        AssertNoDrops(run);
    }

    [Fact]
    public void SeededLossRepeats()
    {
        (HashSet<long> Missing, Dictionary<string, long> Delays) Once(ulong seed)
        {
            using var run = BenchRun.Execute(
                OneNetwork(
                    Sender(Receiver0, 2_000, 200),
                    senderUp: Profile(delayMs: 10, jitterMs: 10),
                    receiverDown: Profile(lossPercent: 5)
                ),
                ["loss"],
                seed: seed
            );
            run.AssertExit(0);
            return (
                [.. Enumerable.Range(0, 2_000).Select(i => (long)i).Except(ReceivedSeqs(run))],
                DelaysByIdentity(run, run.Packets())
            );
        }

        var first = Once(42);
        Assert.NotEmpty(first.Missing);
        for (int i = 0; i < 2; i++)
        {
            var again = Once(42);
            Assert.Equal(first.Missing.Order(), again.Missing.Order());
            Assert.Equal(first.Delays, again.Delays);
        }
        Assert.NotEqual(first.Missing.Order(), Once(43).Missing.Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepliesRepeat(bool behindNat)
    {
        JsonObject Scenario()
        {
            var echo = Node(
                "echo",
                "wan",
                "203.0.113.20",
                ["probe", "echo", "--port", "4000"],
                up: Profile(delayMs: 10, jitterMs: 10)
            );
            var sender = Node(
                "sender",
                behindNat ? "home" : "wan",
                behindNat ? "192.168.1.2" : "203.0.113.2",
                Sender("203.0.113.20:4000", 1_000, 200, "--listen-ms", "500", "--start-after-ms", "700"),
                wait: true,
                down: Profile(lossPercent: 5)
            );
            JsonArray networks = behindNat
                ? [Net("wan", "203.0.113.0/24"), Net("home", "192.168.1.0/24")]
                : [Net("wan", "203.0.113.0/24")];
            JsonArray? nats = behindNat
                ?
                [
                    new JsonObject
                    {
                        ["name"] = "nat",
                        ["inside"] = "home",
                        ["outside"] = "wan",
                        ["address"] = "203.0.113.10",
                        ["type"] = "port-restricted-cone",
                        ["ports"] = "preserve",
                    },
                ]
                : null;
            return S.Scenario(networks, [echo, sender], nats);
        }

        (HashSet<long> Missing, Dictionary<string, long> Delays) Once()
        {
            using var run = BenchRun.Execute(Scenario(), ["loss"], seed: 42);
            run.AssertExit(0);
            var replies = run.Tsv("sender", "s.tsv")
                .Where(r => r[0] == "recv")
                .Select(r => long.Parse(r[1], CultureInfo.InvariantCulture));
            var replyLines = run.Packets().Where(p => p.GetProperty("node").GetString() == "echo");
            return ([.. Enumerable.Range(0, 1_000).Select(i => (long)i).Except(replies)], DelaysByIdentity(run, replyLines));
        }

        var first = Once();
        Assert.NotEmpty(first.Missing);
        for (int i = 0; i < 2; i++)
        {
            var again = Once();
            Assert.Equal(first.Missing.Order(), again.Missing.Order());
            Assert.Equal(first.Delays, again.Delays);
        }
    }

    [Fact]
    public void DelaysWithinBounds()
    {
        using var run = BenchRun.Execute(
            OneNetwork(Sender(Receiver0, 2_000, 1_000), senderUp: Profile(delayMs: 40, jitterMs: 10)),
            []
        );

        run.AssertExit(0);
        var assigned = run.Packets("sender/up", "delivered").Select(p => p.GetProperty("delayUs").GetInt64()).ToList();
        Assert.All(assigned, d => Assert.InRange(d, 30_000, 50_000));
        var measured = run.Tsv("receiver", "r.tsv")
            .Select(r => long.Parse(r[4], CultureInfo.InvariantCulture) - long.Parse(r[3], CultureInfo.InvariantCulture))
            .ToList();
        Assert.Equal(2_000, measured.Count);
        Assert.All(measured, d => Assert.True(d >= 30_000, $"measured one-way delay {d} µs"));
        Assert.InRange(measured.Average() - assigned.Average(), -2_000, 2_000);
        Assert.True(run.ReportQueue("sender/up").GetProperty("latenessUs").GetProperty("p99").GetInt64() <= 5_000);
    }

    [Fact]
    public void RateLimitHolds()
    {
        using var run = BenchRun.Execute(
            OneNetwork(Sender(Receiver0, 10_000, 500, "--size", "1222"), senderUp: Profile(rateKbps: 10_000)),
            ["queue"]
        );

        run.AssertExit(0);
        var times = run.Tsv("receiver", "r.tsv").Select(r => long.Parse(r[4], CultureInfo.InvariantCulture)).Order().ToList();
        double mbps = 1_250.0 * 8 * (times.Count - 1) / (times[^1] - times[0]);
        Assert.InRange(mbps, 9.5, 10.5);
        int queued = run.Packets("sender/up", "queue").Count();
        Assert.True(queued > 0);
        Assert.Equal(10_000, queued + run.Packets("sender/up", "delivered").Count());
    }

    [Fact]
    public void NoRouteOutsideScenario()
    {
        IPAddress host =
            NetworkInterface
                .GetAllNetworkInterfaces()
                .Where(i =>
                    i.OperationalStatus == OperationalStatus.Up && i.NetworkInterfaceType != NetworkInterfaceType.Loopback
                )
                .SelectMany(i => i.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
            ?? throw new InvalidOperationException("the host has no up, non-loopback IPv4 address");
        string[] candidates = ["10.231.0.0/24", "10.232.0.0/24", "172.31.250.0/24", "192.168.251.0/24"];
        var subnets = candidates.Where(c => !IPNetwork.Parse(c).Contains(host)).Take(2).ToArray();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(host, 0));
        int port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        string b1 = subnets[1][..subnets[1].LastIndexOf('.')] + ".3";
        string a1 = subnets[0][..subnets[0].LastIndexOf('.')] + ".2";

        using var run = BenchRun.Execute(
            S.Scenario(
                [Net("a", subnets[0]), Net("b", subnets[1])],
                [
                    Node("b1", "b", b1, Receiver()),
                    Node(
                        "sender",
                        "a",
                        a1,
                        [
                            "probe",
                            "send",
                            "--to",
                            b1 + ":4000",
                            "--to",
                            $"{host}:{P(port)}",
                            "--count",
                            "20",
                            "--interval-us",
                            "1000",
                            "--out",
                            "s.tsv",
                        ],
                        wait: true
                    ),
                ]
            ),
            ["no-route"]
        );

        run.AssertExit(0);
        Assert.Equal(20, run.Packets("router", "no-route").Count());
        Assert.Empty(run.Tsv("b1", "r.tsv"));
        Assert.False(socket.Poll(1_000_000, SelectMode.SelectRead), "the host socket received a datagram");
    }

    [Fact]
    public void LateDeliveriesToExitedNode()
    {
        using var run = BenchRun.Execute(
            S.Scenario(
                [Net("lan", "10.0.0.0/24")],
                [
                    Node("receiver", "lan", "10.0.0.3", ["sh", "-c", "sleep 0.1"]),
                    Node(
                        "sender",
                        "lan",
                        "10.0.0.2",
                        Sender(Receiver0, 50, 1_000, "--start-after-ms", "200"),
                        wait: true,
                        up: Profile(delayMs: 300)
                    ),
                ]
            ),
            []
        );

        run.AssertExit(0);
        Assert.Equal(50, run.Packets("sender/up", "delivered").Count());
        var exited = run.Packets("router", "node-exited").ToList();
        Assert.Equal(50, exited.Count);
        var receiver = run.ReportNode("receiver");
        long endUs = receiver.GetProperty("endUs").GetInt64();
        Assert.All(exited, p => Assert.True(p.GetProperty("t").GetInt64() >= endUs + 100_000));
        Assert.Equal("exited", receiver.GetProperty("state").GetString());
        Assert.Equal(0, receiver.GetProperty("exitCode").GetInt32());
        Assert.Equal(JsonValueKind.Object, receiver.GetProperty("counters").ValueKind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailingNodeExitsOne(bool waited)
    {
        JsonArray nodes = waited
            ? [Node("failing", "lan", "10.0.0.2", ["sh", "-c", "echo hi; exit 3"], wait: true)]
            :
            [
                Node("failing", "lan", "10.0.0.2", ["sh", "-c", "exit 3"]),
                Node("sleeper", "lan", "10.0.0.3", ["sleep", "1"], wait: true),
            ];

        using var run = BenchRun.Execute(S.Scenario([Net("lan", "10.0.0.0/24")], nodes), []);

        run.AssertExit(1);
        Assert.Equal("exited", run.ReportNode("failing").GetProperty("state").GetString());
        Assert.Equal(3, run.ReportNode("failing").GetProperty("exitCode").GetInt32());
        if (waited)
        {
            Assert.Contains("hi", run.Log("failing"), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TimeoutExitsThree()
    {
        var started = Stopwatch.StartNew();
        using var run = BenchRun.Execute(
            S.Scenario(
                [Net("lan", "10.0.0.0/24")],
                [Node("sleeper", "lan", "10.0.0.2", ["sleep", "30"], wait: true)],
                timeoutSeconds: 2
            ),
            []
        );

        run.AssertExit(3);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), $"took {started.Elapsed}");
        Assert.Equal("running-at-timeout", run.ReportNode("sleeper").GetProperty("state").GetString());
        Assert.Equal(3, run.Report.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public void DeviceWriteFailureFailsRun()
    {
        // A TUN device whose link is down refuses writes with EIO; the delay lets the link go down first.
        using var run = BenchRun.Execute(
            S.Scenario(
                [Net("lan", "10.0.0.0/24")],
                [
                    Node(
                        "receiver",
                        "lan",
                        "10.0.0.3",
                        ["sh", "-c", "ip link set tun0 down && exec sleep 30"],
                        down: Profile(delayMs: 500)
                    ),
                    Node("sender", "lan", "10.0.0.2", Sender(Receiver0, 5, 1000), wait: true),
                ]
            ),
            []
        );

        run.AssertExit(6);
        Assert.Contains("inner bench exited 7", run.Result.StandardError, StringComparison.Ordinal);
        Assert.Contains("writing to node receiver's device failed", run.Result.StandardError, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(run.Out, "report.json")));
    }

    [Fact]
    public void IgnoredChildSignalStillReapsNodes()
    {
        using var run = BenchRun.Execute(
            S.Scenario([Net("lan", "10.0.0.0/24")], [Node("three", "lan", "10.0.0.2", ["sh", "-c", "exit 3"], wait: true)]),
            [],
            timeout: TimeSpan.FromSeconds(40),
            ignoreChildSignal: true
        );

        run.AssertExit(1);
        Assert.Equal("exited", run.ReportNode("three").GetProperty("state").GetString());
        Assert.Equal(3, run.ReportNode("three").GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public void DeviceReadFailureFailsRun()
    {
        // Deleting the device detaches the router's descriptor, so its next read fails with EBADFD.
        var started = Stopwatch.StartNew();
        using var run = BenchRun.Execute(
            S.Scenario(
                [Net("lan", "10.0.0.0/24")],
                [Node("gone", "lan", "10.0.0.2", ["sh", "-c", "sleep 0.5 && ip link delete tun0 && exec sleep 30"], wait: true)],
                timeoutSeconds: 20
            ),
            []
        );

        run.AssertExit(6);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(15), $"took {started.Elapsed}");
        Assert.Contains("inner bench exited 7", run.Result.StandardError, StringComparison.Ordinal);
        Assert.Contains("reading node gone's device failed", run.Result.StandardError, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(run.Out, "report.json")));
    }

    [Theory]
    [InlineData("TERM")]
    [InlineData("KILL")]
    public void SignalsStopNodes(string signal)
    {
        using var run = BenchRun.Execute(
            S.Scenario(
                [Net("lan", "10.0.0.0/24")],
                [Node("sleeper", "lan", "10.0.0.2", ["sleep", "30"], wait: true), Node("receiver", "lan", "10.0.0.3", Receiver())]
            ),
            [],
            during: (r, bench) =>
            {
                var waited = Stopwatch.StartNew();
                while (!r.Marked().Any(p => BenchRun.ReadProc(p, "cmdline") == "sleep\0" + "30\0"))
                {
                    Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "no marked sleep 30 within 10 s");
                    Thread.Sleep(20);
                }
                r.Signal(bench, signal);
            }
        );

        if (signal == "TERM")
        {
            run.AssertExit(3);
            Assert.Equal(3, run.Report.GetProperty("exitCode").GetInt32());
            Assert.Equal("stopped", run.ReportNode("sleeper").GetProperty("state").GetString());
        }
    }

    private static JsonObject OneNetwork(string[] sender, JsonObject? senderUp = null, JsonObject? receiverDown = null) =>
        S.Scenario(
            [Net("lan", "10.0.0.0/24")],
            [
                Node("receiver", "lan", "10.0.0.3", Receiver(), down: receiverDown),
                Node("sender", "lan", "10.0.0.2", AfterBind("receiver", sender), wait: true, up: senderUp, env: Binaries()),
            ]
        );

    private static List<long> ReceivedSeqs(BenchRun run) =>
        [.. run.Tsv("receiver", "r.tsv").Select(r => long.Parse(r[2], CultureInfo.InvariantCulture))];

    private static Dictionary<string, long> DelaysByIdentity(BenchRun run, IEnumerable<JsonElement> lines) =>
        lines
            .Where(p => p.TryGetProperty("delayUs", out _) && p.TryGetProperty("seq", out _))
            .ToDictionary(
                p => $"{p.GetProperty("queue").GetString()}|{p.GetProperty("id").GetString()}|{p.GetProperty("seq").GetInt64()}",
                p => p.GetProperty("delayUs").GetInt64()
            );

    private static void AssertNoDrops(BenchRun run)
    {
        foreach (string node in new[] { "sender", "receiver" })
        {
            var counters = run.ReportNode(node).GetProperty("counters");
            Assert.Equal(0, counters.GetProperty("tunTxDropped").GetInt64());
            Assert.Equal(0, counters.GetProperty("rcvbufErrors").GetInt64());
        }
    }
}
