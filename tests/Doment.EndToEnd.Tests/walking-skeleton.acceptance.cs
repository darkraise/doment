using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Doment.Bench.Tests;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;

namespace Doment.EndToEnd.Tests;

/// <summary>
/// Acceptance tests of the walking skeleton spec that run the real executables: through the bench (A1, A2, A3) and
/// on loopback (A5, A6, A7, A11, A20, A25). A raw UDP socket stands in for the client or the host where a test needs to
/// see or withhold datagrams.
/// </summary>
[Collection(EndToEndGroup.Name)]
[UnsupportedOSPlatform("windows")]
public sealed partial class WalkingSkeletonAcceptance : IClassFixture<PairedState>, IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);
    private static readonly string[] AgentCommand = PairedNodes.Agent();

    private readonly SimulationBuild _build;
    private readonly string _root = Directory.CreateTempSubdirectory("doment-walking-skeleton-").FullName;
    private readonly string _agentState;
    private readonly string _clientState;
    private readonly string _agentId;

    public WalkingSkeletonAcceptance(SimulationBuild build, PairedState paired)
    {
        _build = build;
        (_agentState, _clientState) = paired.CopyTo(_root);
        _agentId = StateKey.Display(_agentState);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [GeneratedRegex(@" frames (\d+) ringDrops")]
    private static partial Regex FramesField();

    [GeneratedRegex(@" ringDrops (\d+) encodeFailed (\d+) ")]
    private static partial Regex WorkerDropsField();

    [GeneratedRegex(@"^listening (\S+):(\d+)$")]
    private static partial Regex ListeningLine();

    // ---------------------------------------------------------------------------------------------------------
    // Bench scenarios

    private static string[] ClientCommand(string agentAddress, int frames) =>
        PairedNodes.Client(agentAddress, $"--frames {frames} --report report.json");

    private BenchRun RunClean()
    {
        Assert.False(string.IsNullOrEmpty(_build.Directory));
        JsonObject scenario = S.Scenario(
            [S.Net("lan", "10.0.0.0/24")],
            [
                S.Node("agent", "lan", "10.0.0.1", AgentCommand),
                S.Node("client", "lan", "10.0.0.2", ClientCommand("10.0.0.1", 300), wait: true),
            ]
        );
        var environment = new Dictionary<string, string?> { ["PATH"] = Environment.GetEnvironmentVariable("PATH") };
        return BenchRun.Execute(scenario, [], seed: 1, environment: environment);
    }

    private static JsonElement SummaryOf(string log)
    {
        string line = Assert.Single(log.Split('\n'), l => l.StartsWith('{'));
        using JsonDocument document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    }

    private static JsonElement ReportOf(BenchRun run)
    {
        string path = Path.Combine(run.Out, "nodes", "client", "report.json");
        Assert.True(File.Exists(path), $"no report at {path}");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.Clone();
    }

    // Media transport spec section 10, replacing measurement-harness A17's five classes: captured is what the agent
    // sent plus what its worker dropped or skipped, and the seven classes sum to dropped.
    private static void AssertDeliverySums(JsonElement report, string closeLine)
    {
        JsonElement delivery = report.GetProperty("delivery");
        long congestionSkips = report.GetProperty("congestionSkips").GetInt64();
        Match drops = WorkerDropsField().Match(closeLine);
        Assert.True(drops.Success, closeLine);
        long ringDrops = long.Parse(drops.Groups[1].Value, CultureInfo.InvariantCulture);
        long encodeFailed = long.Parse(drops.Groups[2].Value, CultureInfo.InvariantCulture);
        Assert.Equal(
            FramesOf(closeLine) + ringDrops + encodeFailed + congestionSkips,
            delivery.GetProperty("captured").GetInt64()
        );
        long sum = new[] { "ringDrops", "encodeFailed", "lostInNetwork", "decodeFailed", "replaced" }.Sum(c =>
            delivery.GetProperty(c).GetInt64()
        );
        sum += congestionSkips + report.GetProperty("referenceLost").GetInt64();
        Assert.Equal(delivery.GetProperty("dropped").GetInt64(), sum);
    }

    private static long FramesOf(string closeLine)
    {
        Match match = FramesField().Match(closeLine);
        Assert.True(match.Success, closeLine);
        return long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    [Fact]
    public void a1_the_clean_scenario_delivers_every_frame_the_agent_sent_with_no_loss_of_its_own()
    {
        using BenchRun run = RunClean();

        run.AssertExit(0);
        JsonElement summary = SummaryOf(run.Log("client"));
        Assert.True(summary.GetProperty("accepted").GetBoolean());
        Assert.True(summary.GetProperty("ended").GetBoolean());
        long complete = summary.GetProperty("complete").GetInt64();
        string[] agent = run.Log("agent").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string close = Assert.Single(
            agent,
            l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains(" close ", StringComparison.Ordinal)
        );
        Assert.Equal(FramesOf(close), complete);
        Assert.True(complete >= 270, $"complete {complete}");
        foreach (string counter in new[] { "incomplete", "late", "corrupt", "outOfOrder" })
        {
            Assert.Equal(0, summary.GetProperty(counter).GetInt64());
        }

        // A port-less unsupported line is an ICMP error a node's kernel sent (network test bench A24, amendment A13).
        string[] allowed = ["delivered", "node-exited", "run-ended"];
        foreach (JsonElement packet in run.Packets())
        {
            string fate = packet.GetProperty("fate").GetString()!;
            Assert.True(
                allowed.Contains(fate) || (fate == "unsupported" && !packet.TryGetProperty("seq", out _)),
                $"unprovoked fate: {packet}"
            );
        }

        foreach (string node in new[] { "agent", "client" })
        {
            JsonElement counters = run.ReportNode(node).GetProperty("counters");
            Assert.Equal(0, counters.GetProperty("rcvbufErrors").GetInt64());
            Assert.Equal(0, counters.GetProperty("tunTxDropped").GetInt64());
        }

        JsonElement report = ReportOf(run);
        JsonElement delivery = report.GetProperty("delivery");
        AssertDeliverySums(report, close);
        Assert.Equal(0, delivery.GetProperty("lostInNetwork").GetInt64());
        Assert.Equal(0, report.GetProperty("referenceLost").GetInt64());
        Assert.Equal(0, delivery.GetProperty("decodeFailed").GetInt64());
    }

    [Fact]
    public void a2_the_agents_log_in_the_clean_scenario_holds_the_listening_open_and_close_lines()
    {
        using BenchRun run = RunClean();

        run.AssertExit(0);
        long complete = SummaryOf(run.Log("client")).GetProperty("complete").GetInt64();
        string[] agent = run.Log("agent").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("listening 0.0.0.0:9300", agent);
        string open = Assert.Single(
            agent,
            l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains(" open ", StringComparison.Ordinal)
        );
        Assert.Contains("10.0.0.2", open, StringComparison.Ordinal);
        Assert.Contains(" 64x64 ", open + " ", StringComparison.Ordinal);
        Assert.Contains(" fps 60 ", open, StringComparison.Ordinal);
        Assert.EndsWith(" frames 300", open, StringComparison.Ordinal);
        string close = Assert.Single(
            agent,
            l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains(" close ", StringComparison.Ordinal)
        );
        Assert.Equal(complete, FramesOf(close));
        Assert.Contains(" end bye ", close, StringComparison.Ordinal);
        Assert.EndsWith(" worker done", close, StringComparison.Ordinal);
    }

    // Superseded by the media transport spec, A28: error correction and the recovery loop deliver a frame that lost a
    // packet, so the impaired run completes at least 95% of its frames where version 0 completed 90 to 210 of 300.
    [Fact]
    public void a3_the_impaired_scenario_ends_with_loss_on_the_agents_up_queue_and_the_nat_address_as_peer()
    {
        JsonObject Impaired() => S.Profile(delayMs: 20, jitterMs: 10, lossPercent: 5);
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
                S.Node("agent", "internet", "203.0.113.10", AgentCommand, up: Impaired()),
                S.Node("client", "home", "192.168.1.2", ClientCommand("203.0.113.10", 300), wait: true, up: Impaired()),
            ],
            nats
        );
        var environment = new Dictionary<string, string?> { ["PATH"] = Environment.GetEnvironmentVariable("PATH") };

        using BenchRun run = BenchRun.Execute(scenario, ["loss"], seed: 1, environment: environment);

        run.AssertExit(0);
        JsonElement summary = SummaryOf(run.Log("client"));
        Assert.True(summary.GetProperty("ended").GetBoolean());
        Assert.Equal(0, summary.GetProperty("corrupt").GetInt64());
        long complete = summary.GetProperty("complete").GetInt64();
        long incomplete = summary.GetProperty("incomplete").GetInt64();
        string[] agent = run.Log("agent").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string close = Assert.Single(
            agent,
            l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains(" close ", StringComparison.Ordinal)
        );
        Assert.True(complete + incomplete <= FramesOf(close), $"{complete} + {incomplete} against {close}");
        Assert.True(complete >= 285, $"complete {complete}");
        Assert.NotEmpty(run.Packets("agent/up", "loss"));
        string[] sessionLines = [.. agent.Where(l => l.StartsWith("session ", StringComparison.Ordinal))];
        Assert.NotEmpty(sessionLines);
        Assert.All(sessionLines, l => Assert.Contains(" peer 203.0.113.1:", l, StringComparison.Ordinal));

        JsonElement report = ReportOf(run);
        JsonElement delivery = report.GetProperty("delivery");
        AssertDeliverySums(report, close);
        long referenceLost = report.GetProperty("referenceLost").GetInt64();
        Assert.True(
            delivery.GetProperty("lostInNetwork").GetInt64() + referenceLost <= 15,
            $"lostInNetwork in {delivery}, referenceLost {referenceLost}"
        );
        JsonElement clock = report.GetProperty("clock");
        long offset = clock.GetProperty("offsetNs").GetInt64();
        long bound = clock.GetProperty("boundNs").GetInt64();
        Assert.True(Math.Abs(offset) <= bound, $"offsetNs {offset}, boundNs {bound}");
    }

    // ---------------------------------------------------------------------------------------------------------
    // Loopback process tests

    private sealed record Agent(RunningProcess Process, int Port) : IDisposable
    {
        public void Dispose() => Process.Dispose();

        public string WaitForSessionLine(string word) =>
            Process.WaitForLine(
                l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains($" {word} ", StringComparison.Ordinal),
                Generous
            );
    }

    private Agent StartAgent(params string[] extra)
    {
        Assert.False(string.IsNullOrEmpty(_build.Directory));
        RunningProcess process = RunningProcess.Start(
            "doment-agent",
            ["listen", "--port", "0", "--state-dir", _agentState, .. extra]
        );
        try
        {
            string line = process.WaitForLine(l => l.StartsWith("listening ", StringComparison.Ordinal), Generous);
            Match match = ListeningLine().Match(line);
            Assert.True(match.Success, line);
            return new Agent(process, int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    // The agent listens on a port of its own, not the address recorded at pairing, so the client names it.
    private RunningProcess StartClient(int port, params string[] extra) =>
        RunningProcess.Start(
            "doment",
            ["connect", $"127.0.0.1:{port}", .. extra, "--state-dir", _clientState, "--host", _agentId]
        );

    private static JsonElement ClientSummary(RunningProcess client)
    {
        string line = Assert.Single(client.Output().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        using JsonDocument document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    }

    [Fact]
    public void a5_a_second_client_while_a_session_streams_gets_busy_1_and_exits_5_and_the_first_session_ends_cleanly()
    {
        using Agent agent = StartAgent();
        using RunningProcess first = StartClient(agent.Port, "--frames", "300");
        agent.WaitForSessionLine("open");

        using RunningProcess second = StartClient(agent.Port, "--frames", "30");
        int secondExit = second.WaitForExit(Generous);

        Assert.Equal(5, secondExit);
        Assert.Contains(second.ErrorLines(), l => l.Contains("busy", StringComparison.OrdinalIgnoreCase));
        agent.Process.WaitForLine(l => l.StartsWith("busy 1 ", StringComparison.Ordinal), Generous);
        Assert.Equal(0, first.WaitForExit(Generous));
        JsonElement summary = ClientSummary(first);
        Assert.True(summary.GetProperty("ended").GetBoolean());
        Assert.Equal(0, summary.GetProperty("incomplete").GetInt64());
        Assert.Equal(0, summary.GetProperty("corrupt").GetInt64());
    }

    private sealed class SilentSocket : IDisposable
    {
        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly byte[] _buffer = new byte[4096];

        public SilentSocket()
        {
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        }

        public int Port => ((IPEndPoint)_socket.LocalEndPoint!).Port;

        public List<byte[]> Received { get; } = [];

        public void Drain(TimeSpan window)
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < window)
            {
                if (_socket.Poll(20_000, SelectMode.SelectRead))
                {
                    int length = _socket.Receive(_buffer);
                    Received.Add(_buffer[..length]);
                }
            }
        }

        public void Dispose() => _socket.Dispose();
    }

    [Fact]
    public void a6_a_client_with_no_answer_sends_exactly_25_hellos_then_exits_4_in_4_5_to_7_seconds()
    {
        using var silent = new SilentSocket();
        var watch = Stopwatch.StartNew();
        using RunningProcess client = StartClient(silent.Port, "--frames", "10");
        while (watch.Elapsed < TimeSpan.FromSeconds(15) && !HasExited(client))
        {
            silent.Drain(TimeSpan.FromMilliseconds(50));
        }

        int exit = client.WaitForExit(TimeSpan.FromSeconds(5));
        double seconds = watch.Elapsed.TotalSeconds;
        silent.Drain(TimeSpan.FromMilliseconds(300));

        Assert.Equal(4, exit);
        Assert.InRange(seconds, 4.5, 7.0);
        Assert.Equal(25, silent.Received.Count);
        Assert.All(
            silent.Received,
            d =>
            {
                Assert.Equal(SecureLimits.PaddedBytes, d.Length);
                Assert.Equal(new byte[] { 0x44, 0x4D, 0x01, (byte)SecureType.ClientHello }, d[..4]);
            }
        );
        JsonElement summary = ClientSummary(client);
        Assert.False(summary.GetProperty("accepted").GetBoolean());
    }

    private static bool HasExited(RunningProcess process)
    {
        try
        {
            process.WaitForExit(TimeSpan.Zero);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    [Theory]
    [InlineData("--frames", "0")]
    [InlineData("--fps", "9")]
    [InlineData("--fps", "121")]
    [InlineData("--size", "7681x1")]
    public void a7_an_out_of_bounds_option_exits_2_with_a_usage_message_and_sends_no_datagram(string option, string value)
    {
        using var silent = new SilentSocket();
        string[] arguments = option == "--frames" ? ["--frames", value] : ["--frames", "10", option, value];

        using RunningProcess client = StartClient(silent.Port, arguments);
        int exit = client.WaitForExit(Generous);
        silent.Drain(TimeSpan.FromMilliseconds(700));

        Assert.Equal(2, exit);
        Assert.Contains(client.ErrorLines(), l => l.Contains("usage", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(silent.Received);
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.1:70000")]
    [InlineData("127.0.0.1:abc")]
    [InlineData(":9300")]
    public void a7_a_malformed_address_exits_2(string address)
    {
        Assert.False(string.IsNullOrEmpty(_build.Directory));
        using RunningProcess client = RunningProcess.Start("doment", ["connect", address, "--frames", "10"]);

        Assert.Equal(2, client.WaitForExit(Generous));
    }

    [Theory]
    [InlineData("TERM")]
    [InlineData("INT")]
    public void a20_a_signal_mid_session_exits_0_within_a_second_with_end_stopped_and_the_client_gets_end_stopped(string signal)
    {
        using Agent agent = StartAgent();
        using var client = new AgentProcessTests.ScriptedClient(new SecureUdpClient(_clientState, _agentState, agent.Port));
        client.Connect(Generous);
        client.Request(new StreamParameters(600, 60, 64, 64));
        client.Await(RecordKind.StreamAccept, TimeSpan.FromSeconds(10));
        int reason = -1;
        var reader = new Thread(() =>
        {
            try
            {
                Volatile.Write(ref reason, (int)client.Await(RecordKind.StreamEnd, TimeSpan.FromSeconds(15)));
            }
            catch (Xunit.Sdk.XunitException)
            {
                // No StreamEnd came: reason stays -1 and the assertion below fails.
            }
        })
        {
            IsBackground = true,
        };
        reader.Start();
        agent.WaitForSessionLine("open");
        Thread.Sleep(300);

        var watch = Stopwatch.StartNew();
        agent.Process.Signal(signal);
        int exit = agent.Process.WaitForExit(TimeSpan.FromSeconds(5));
        watch.Stop();

        Assert.Equal(0, exit);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"the agent took {watch.Elapsed} to exit");
        Assert.True(reader.Join(TimeSpan.FromSeconds(15)));
        Assert.Equal((int)EndReason.Stopped, Volatile.Read(ref reason));
        Assert.Contains(
            agent.Process.ErrorLines(),
            l => l.Contains(" close ", StringComparison.Ordinal) && l.Contains(" end stopped ", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void a20_a_client_of_a_stopped_agent_ends_with_ended_true()
    {
        using Agent agent = StartAgent();
        using RunningProcess client = StartClient(agent.Port, "--frames", "600");
        agent.WaitForSessionLine("open");
        Thread.Sleep(300);

        agent.Process.Signal("TERM");

        Assert.Equal(0, agent.Process.WaitForExit(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, client.WaitForExit(Generous));
        JsonElement summary = ClientSummary(client);
        Assert.True(summary.GetProperty("ended").GetBoolean());
        Assert.True(summary.GetProperty("complete").GetInt64() < 600);
    }

    [Fact]
    public void a20_after_a_session_ends_with_a_bye_a_second_client_exits_0_with_ended_true_against_the_same_agent()
    {
        using Agent agent = StartAgent();

        for (int i = 0; i < 2; i++)
        {
            using RunningProcess client = StartClient(agent.Port, "--frames", "30");
            Assert.Equal(0, client.WaitForExit(Generous));
            Assert.True(ClientSummary(client).GetProperty("ended").GetBoolean());
            agent.Process.WaitForLine(
                l => l.Contains(" close ", StringComparison.Ordinal) && l.Contains(" end bye ", StringComparison.Ordinal),
                Generous
            );
        }
    }

    [Theory]
    [InlineData("listen")]
    [InlineData("listen", "--bind", "127.0.0.1")]
    [InlineData("listen", "--port", "9300", "--bind", "not-an-address")]
    [InlineData("listen", "--port", "9300", "--bind", "300.1.1.1")]
    [InlineData("listen", "--port", "9300", "--bind", "1.2.3")]
    public void a20_listen_with_no_port_or_a_malformed_bind_exits_2(params string[] arguments)
    {
        Assert.False(string.IsNullOrEmpty(_build.Directory));
        using RunningProcess agent = RunningProcess.Start("doment-agent", arguments);

        Assert.Equal(2, agent.WaitForExit(Generous));
    }

    [Fact]
    public void a20_listen_on_a_port_already_bound_exits_1_naming_the_socket_error()
    {
        Assert.False(string.IsNullOrEmpty(_build.Directory));
        using var taken = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        taken.Bind(new IPEndPoint(IPAddress.Any, 0));
        int port = ((IPEndPoint)taken.LocalEndPoint!).Port;

        using RunningProcess agent = RunningProcess.Start(
            "doment-agent",
            ["listen", "--port", port.ToString(CultureInfo.InvariantCulture), "--state-dir", _agentState]
        );

        Assert.Equal(1, agent.WaitForExit(Generous));
        string error = string.Join('\n', agent.ErrorLines());
        Assert.True(
            error.Contains("in use", StringComparison.OrdinalIgnoreCase)
                || error.Contains("AddressAlreadyInUse", StringComparison.OrdinalIgnoreCase),
            $"standard error: {error}"
        );
    }

    [Fact]
    public void a11_sigint_mid_stream_sends_a_bye_and_exits_3_with_ended_false()
    {
        using Agent agent = StartAgent();
        using RunningProcess client = StartClient(agent.Port, "--frames", "600");
        agent.WaitForSessionLine("open");
        Thread.Sleep(500);

        client.Signal("INT");

        Assert.Equal(3, client.WaitForExit(Generous));
        JsonElement summary = ClientSummary(client);
        Assert.False(summary.GetProperty("ended").GetBoolean());
        Assert.True(summary.GetProperty("accepted").GetBoolean());
        string close = agent.Process.WaitForLine(l => l.Contains(" close ", StringComparison.Ordinal), TimeSpan.FromSeconds(2));
        Assert.Contains(" end bye ", close, StringComparison.Ordinal);
    }

    [Fact]
    public void a25_a_client_killed_with_sigkill_is_closed_2_to_4_seconds_later_and_the_host_serves_a_new_client()
    {
        using Agent agent = StartAgent();
        using RunningProcess doomed = StartClient(agent.Port, "--frames", "600");
        agent.WaitForSessionLine("open");
        Thread.Sleep(700);

        doomed.Signal("KILL");
        var watch = Stopwatch.StartNew();
        string close = agent.Process.WaitForLine(l => l.Contains(" close ", StringComparison.Ordinal), TimeSpan.FromSeconds(8));
        watch.Stop();

        Assert.InRange(watch.Elapsed.TotalSeconds, 2.0, 4.0);
        Assert.Contains(" end client-lost ", close, StringComparison.Ordinal);

        using RunningProcess next = StartClient(agent.Port, "--frames", "30");
        Assert.Equal(0, next.WaitForExit(Generous));
        Assert.True(ClientSummary(next).GetProperty("ended").GetBoolean());
    }
}
