using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Doment.Bench.Tests;
using Doment.Protocol.Secure;

namespace Doment.EndToEnd.Tests;

/// <summary>
/// Acceptance tests of the measurement harness spec that run the real executables: through the bench (A1, A3, A17,
/// A18) and on loopback (A2, A12, A14). The bench runs go through <c>doment-bench run</c>; the expected values are
/// the spec's own.
/// </summary>
[Collection(EndToEndGroup.Name)]
[UnsupportedOSPlatform("windows")]
public sealed partial class MeasurementHarnessAcceptance : IClassFixture<PairedState>, IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private readonly SimulationBuild _build;
    private readonly string _dir = Directory.CreateTempSubdirectory("harness-e2e-acc-").FullName;
    private readonly string _agentState;
    private readonly string _clientState;
    private readonly string _agentId;

    public MeasurementHarnessAcceptance(SimulationBuild build, PairedState paired)
    {
        _build = build;
        (_agentState, _clientState) = paired.CopyTo(Path.Combine(_dir, "state"));
        _agentId = StateKey.Display(_agentState);
    }

    [GeneratedRegex(@"^listening (\S+):(\d+)$")]
    private static partial Regex ListeningLine();

    [GeneratedRegex(@" frames (\d+) ringDrops (\d+) encodeFailed (\d+) ")]
    private static partial Regex CloseCounts();

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // ---------------------------------------------------------------------------------------------------------
    // Bench scenarios

    // connectArguments: the destination's address with port 9300 implied, then the options.
    private static string ClientShell(string agentAddress, string connectArguments) =>
        PairedNodes.ClientShell(agentAddress, connectArguments);

    private static JsonObject Node(
        string name,
        string network,
        string address,
        string[] command,
        bool wait = false,
        JsonObject? up = null,
        JsonObject? down = null
    )
    {
        var node = new JsonObject
        {
            ["name"] = name,
            ["network"] = network,
            ["address"] = address,
            ["command"] = new JsonArray([.. command.Select(c => JsonValue.Create(c))]),
            ["wait"] = wait,
        };
        if (up is not null)
        {
            node["up"] = up;
        }

        if (down is not null)
        {
            node["down"] = down;
        }

        return node;
    }

    private static JsonObject Network(string name, string subnet) => new() { ["name"] = name, ["subnet"] = subnet };

    private (BenchResult Result, string Out) RunBench(string scenarioPath, string name)
    {
        Assert.False(string.IsNullOrEmpty(_build.Directory));
        string output = Path.Combine(_dir, name + "-out");
        BenchResult result = BenchProcess.Run(
            ["run", scenarioPath, "--out", output, "--seed", "1"],
            null,
            TimeSpan.FromSeconds(240)
        );
        return (result, output);
    }

    private (BenchResult Result, string Out) RunBench(JsonObject scenario, string name)
    {
        string path = Path.Combine(_dir, name + ".json");
        File.WriteAllText(path, scenario.ToJsonString());
        return RunBench(path, name);
    }

    private static JsonElement ReadReport(string output)
    {
        string path = Path.Combine(output, "nodes", "client", "report.json");
        Assert.True(File.Exists(path), $"no report at {path}");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.Clone();
    }

    private static long Long(JsonElement element, string name) => element.GetProperty(name).GetInt64();

    private static double P50Ms(JsonElement stages, string stage) => Long(stages.GetProperty(stage), "p50Ns") / 1e6;

    [Fact]
    public void a1_each_stages_p50_matches_the_injected_encode_delay_and_decode_time_and_counts_equal_on_time_plus_late()
    {
        JsonObject delayed() => new() { ["delayMs"] = 10 };
        JsonObject scenario = new()
        {
            ["seed"] = 1,
            ["networks"] = new JsonArray(Network("lan", "10.0.0.0/24")),
            ["nodes"] = new JsonArray(
                Node("agent", "lan", "10.0.0.1", PairedNodes.Agent("--encode-ms", "4"), up: delayed(), down: delayed()),
                Node(
                    "client",
                    "lan",
                    "10.0.0.2",
                    ["sh", "-c", ClientShell("10.0.0.1", "--frames 600 --fps 60 --decode-ms 2 --report report.json")],
                    wait: true
                )
            ),
        };

        (BenchResult result, string output) = RunBench(scenario, "a1");

        Assert.True(result.ExitCode == 0, $"bench exit {result.ExitCode}: {result.StandardError}");
        JsonElement report = ReadReport(output);
        Assert.Equal(0, Long(report, "exitCode"));
        JsonElement stages = report.GetProperty("stages");
        Assert.InRange(P50Ms(stages, "encode"), 4, 6);
        Assert.InRange(P50Ms(stages, "receive"), 9.5, 12);
        Assert.InRange(P50Ms(stages, "decode"), 2, 4);
        Assert.InRange(P50Ms(stages, "present"), 0, 16.7);
        Assert.InRange(P50Ms(stages, "endToEnd"), 16, 40);
        JsonElement delivery = report.GetProperty("delivery");
        long timed = Long(delivery, "onTime") + Long(delivery, "late");
        Assert.True(timed > 0);
        foreach (string stage in new[] { "encode", "send", "receive", "decode", "present", "endToEnd" })
        {
            Assert.True(
                Long(stages.GetProperty(stage), "count") == timed,
                $"{stage} count {Long(stages.GetProperty(stage), "count")} against onTime + late {timed}"
            );
        }
    }

    [Fact]
    public void a3_the_offset_scenario_estimates_minus_1000_seconds_within_its_bound_and_receive_p50_is_near_zero()
    {
        string scenario = Path.Combine(_build.Root, "tools", "harness", "offset.json");

        (BenchResult result, string output) = RunBench(scenario, "a3");

        Assert.True(result.ExitCode == 0, $"bench exit {result.ExitCode}: {result.StandardError}");
        JsonElement report = ReadReport(output);
        JsonElement clock = report.GetProperty("clock");
        long offset = Long(clock, "offsetNs");
        long bound = Long(clock, "boundNs");
        Assert.True(
            Math.Abs(offset - -1_000_000_000_000) <= bound,
            $"offsetNs {offset} is not within boundNs {bound} of -1000 s"
        );
        Assert.InRange(Long(clock, "maxBoundNs"), 0, 2_000_000);
        Assert.InRange(P50Ms(report.GetProperty("stages"), "receive"), -0.5, 2);
    }

    private static void AssertCleanSums(string output, JsonElement report)
    {
        JsonElement delivery = report.GetProperty("delivery");
        string log = File.ReadAllText(Path.Combine(output, "nodes", "agent.log"));
        Match close = CloseCounts().Match(log);
        Assert.True(close.Success, "no agent close line in:\n" + log);
        long framesSent = long.Parse(close.Groups[1].Value, CultureInfo.InvariantCulture);
        long ringDrops = long.Parse(close.Groups[2].Value, CultureInfo.InvariantCulture);
        long encodeFailed = long.Parse(close.Groups[3].Value, CultureInfo.InvariantCulture);
        Assert.Equal(framesSent + ringDrops + encodeFailed + Long(report, "congestionSkips"), Long(delivery, "captured"));
        Assert.Equal(
            Long(delivery, "ringDrops")
                + Long(delivery, "encodeFailed")
                + Long(delivery, "lostInNetwork")
                + Long(delivery, "decodeFailed")
                + Long(delivery, "replaced")
                + Long(report, "congestionSkips")
                + Long(report, "referenceLost"),
            Long(delivery, "dropped")
        );
        Assert.Equal(Long(delivery, "captured") - Long(delivery, "shown"), Long(delivery, "dropped"));
    }

    [Fact]
    public void a17_a_clean_run_with_report_counts_captured_as_frames_plus_ring_drops_plus_encode_failures_and_loses_nothing()
    {
        JsonObject scenario = new()
        {
            ["seed"] = 1,
            ["networks"] = new JsonArray(Network("lan", "10.0.0.0/24")),
            ["nodes"] = new JsonArray(
                Node("agent", "lan", "10.0.0.1", PairedNodes.Agent()),
                Node(
                    "client",
                    "lan",
                    "10.0.0.2",
                    ["sh", "-c", ClientShell("10.0.0.1", "--frames 300 --report report.json")],
                    wait: true
                )
            ),
        };

        (BenchResult result, string output) = RunBench(scenario, "a17-clean");

        Assert.True(result.ExitCode == 0, $"bench exit {result.ExitCode}: {result.StandardError}");
        JsonElement report = ReadReport(output);
        JsonElement delivery = report.GetProperty("delivery");
        AssertCleanSums(output, report);
        Assert.Equal(0, Long(delivery, "lostInNetwork"));
        Assert.Equal(0, Long(report, "referenceLost"));
        Assert.Equal(0, Long(delivery, "decodeFailed"));
    }

    // Its impaired half is superseded by the media transport spec, A28: error correction and the recovery loop deliver
    // a frame that lost a packet, so at most 5% of the frames are lost in the network where version 0 lost some.
    [Fact]
    public void a17_an_impaired_run_with_report_loses_frames_in_the_network_and_keeps_the_offset_within_its_bound_of_zero()
    {
        static JsonObject Impaired() =>
            new()
            {
                ["delayMs"] = 20,
                ["jitterMs"] = 10,
                ["lossPercent"] = 5,
            };
        JsonObject scenario = new()
        {
            ["seed"] = 1,
            ["networks"] = new JsonArray(Network("internet", "203.0.113.0/24"), Network("home", "192.168.1.0/24")),
            ["nats"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = "home-nat",
                    ["inside"] = "home",
                    ["outside"] = "internet",
                    ["address"] = "203.0.113.1",
                    ["type"] = "port-restricted-cone",
                    ["ports"] = "preserve",
                }
            ),
            ["nodes"] = new JsonArray(
                Node("agent", "internet", "203.0.113.10", PairedNodes.Agent(), up: Impaired()),
                Node(
                    "client",
                    "home",
                    "192.168.1.2",
                    ["sh", "-c", ClientShell("203.0.113.10", "--frames 300 --report report.json")],
                    wait: true,
                    up: Impaired()
                )
            ),
        };

        (BenchResult result, string output) = RunBench(scenario, "a17-impaired");

        Assert.True(result.ExitCode == 0, $"bench exit {result.ExitCode}: {result.StandardError}");
        JsonElement report = ReadReport(output);
        JsonElement delivery = report.GetProperty("delivery");
        AssertCleanSums(output, report);
        Assert.True(
            Long(delivery, "lostInNetwork") + Long(report, "referenceLost") <= 15,
            $"lostInNetwork in {delivery}, referenceLost {Long(report, "referenceLost")}"
        );
        JsonElement clock = report.GetProperty("clock");
        long offset = Long(clock, "offsetNs");
        long bound = Long(clock, "boundNs");
        Assert.True(Math.Abs(offset) <= bound, $"offsetNs {offset} is not within boundNs {bound} of 0");
    }

    [Fact]
    public void a18_the_clean_scenarios_delivery_is_on_time_with_few_replaced_frames_and_almost_no_losses()
    {
        string scenario = Path.Combine(_build.Root, "tools", "harness", "clean.json");

        (BenchResult result, string output) = RunBench(scenario, "a18");

        Assert.True(result.ExitCode == 0, $"bench exit {result.ExitCode}: {result.StandardError}");
        JsonElement report = ReadReport(output);
        JsonElement delivery = report.GetProperty("delivery");
        long shown = Long(delivery, "shown");
        Assert.True(Long(delivery, "onTime") * 100 >= shown * 99, $"onTime {Long(delivery, "onTime")} of shown {shown}");
        const int anchor = 60 / 2;
        JsonElement[] after = [.. report.GetProperty("frames").EnumerateArray().Where(f => Long(f, "frame") >= anchor)];
        long replaced = after.Count(f => f.GetProperty("class").GetString() == "replaced");
        Assert.True(replaced * 100 <= after.Length, $"{replaced} replaced of {after.Length} records at or above frame {anchor}");
        long lost =
            Long(delivery, "ringDrops")
            + Long(delivery, "encodeFailed")
            + Long(delivery, "lostInNetwork")
            + Long(delivery, "decodeFailed")
            + Long(report, "referenceLost");
        Assert.True(lost * 100 <= Long(delivery, "captured"), $"{lost} lost of {Long(delivery, "captured")} captured");
    }

    // ---------------------------------------------------------------------------------------------------------
    // Loopback process tests

    private RunningProcess StartAgent(out string address, params string[] extra)
    {
        Assert.False(string.IsNullOrEmpty(_build.Directory));
        RunningProcess agent = RunningProcess.Start(
            "doment-agent",
            ["listen", "--port", "0", "--bind", "127.0.0.1", "--state-dir", _agentState, .. extra]
        );
        try
        {
            string line = agent.WaitForLine(l => l.StartsWith("listening ", StringComparison.Ordinal), Wait);
            Match match = ListeningLine().Match(line);
            Assert.True(match.Success, line);
            address = "127.0.0.1:" + match.Groups[2].Value;
            return agent;
        }
        catch
        {
            agent.Dispose();
            throw;
        }
    }

    // The paired client state, pinning the agent by its id: the agent listens on a port of its own, not the address
    // recorded at pairing.
    private ProcessResult Connect(string[] arguments, string? workingDirectory = null)
    {
        arguments = [.. arguments, "--state-dir", _clientState, "--host", _agentId];
        if (workingDirectory is null)
        {
            return SimulationBuild.Run("doment", ["connect", .. arguments], Generous);
        }

        return SimulationBuild.Run(
            "sh",
            ["-c", "cd \"$0\" && exec \"$@\"", workingDirectory, "doment", "connect", .. arguments],
            Generous
        );
    }

    // The thirteen fields of measurement-harness A12, the six the media transport spec adds (section 10), then the media
    // sources spec's two (section 7).
    private static readonly string[] SummaryFields =
    [
        "session",
        "peer",
        "requested",
        "accepted",
        "complete",
        "incomplete",
        "late",
        "missing",
        "corrupt",
        "outOfOrder",
        "ringDrops",
        "rejected",
        "ended",
        "transport",
        "keyFrames",
        "recoveryFrames",
        "fecRecoveredFrames",
        "referenceLost",
        "congestionSkips",
        "sink",
        "firstRefusal",
    ];

    [Fact]
    public void a12_without_report_no_file_is_written_and_with_report_the_standard_output_keeps_its_thirteen_fields()
    {
        using RunningProcess agent = StartAgent(out string address);
        string plain = Directory.CreateDirectory(Path.Combine(_dir, "plain")).FullName;
        string reported = Directory.CreateDirectory(Path.Combine(_dir, "reported")).FullName;

        ProcessResult without = Connect([address, "--frames", "60"], plain);
        ProcessResult with = Connect([address, "--frames", "60", "--report", "r.json", "--report-frames"], reported);

        Assert.True(without.ExitCode == 0, without.Error);
        Assert.True(with.ExitCode == 0, with.Error);
        Assert.Empty(Directory.GetFileSystemEntries(plain));
        Assert.True(File.Exists(Path.Combine(reported, "r.json")));
        Assert.False(File.Exists(Path.Combine(reported, "r.json.tmp")), "the temporary file was left behind");
        foreach (ProcessResult result in new[] { without, with })
        {
            string line = Assert.Single(result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            using JsonDocument document = JsonDocument.Parse(line);
            Assert.Equal(
                SummaryFields.Order(StringComparer.Ordinal),
                document.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)
            );
        }
    }

    [Fact]
    public void a14_fps_10_with_no_refresh_is_accepted_with_a_refresh_of_10()
    {
        using RunningProcess agent = StartAgent(out string address);
        string report = Path.Combine(_dir, "fps10.json");

        ProcessResult result = Connect([address, "--frames", "30", "--fps", "10", "--report", report]);

        Assert.True(result.ExitCode == 0, result.Error);
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(report));
        Assert.Equal(10, Long(document.RootElement, "refreshHz"));
        Assert.Equal(10, Long(document.RootElement, "fps"));
    }

    [Fact]
    public void a14_duration_5_at_60_fps_sends_a_hello_for_300_frames()
    {
        using var host = new SecureUdpHost(_agentState);
        using RunningProcess client = RunningProcess.Start(
            "doment",
            [
                "connect",
                $"127.0.0.1:{host.Port}",
                "--duration",
                "5",
                "--fps",
                "60",
                "--state-dir",
                _clientState,
                "--host",
                _agentId,
            ]
        );

        var buffer = new byte[SecureLimits.MaxDatagram];
        Assert.True(host.TryReceive(buffer, Wait, out int length), "no StreamRequest");
        byte[] request = buffer[..length];

        // A Control datagram (type 42) whose one record is a StreamRequest (kind 1) of 19 bytes.
        Assert.Equal(RequestBytes, request.Length);
        Assert.Equal(42, request[3]);
        Assert.Equal(1, request[12]);
        uint frames = (uint)((request[15] << 24) | (request[16] << 16) | (request[17] << 8) | request[18]);
        Assert.Equal(300u, frames);
        Assert.Equal(60, (request[19] << 8) | request[20]);
    }

    public static TheoryData<string> Rejected =>
        [
            "--duration 5 --frames 10",
            "--frames 10 --refresh 9",
            "--frames 10 --refresh 361",
            "--frames 10 --deadline-ms 0",
            "--frames 10 --deadline-ms 1001",
            "--frames 10 --decode-ms 9",
            "--frames 10 --report-frames",
            "--frames 432001",
            "--duration 3601",
            "--duration 0",
        ];

    [Theory]
    [MemberData(nameof(Rejected))]
    public void a14_out_of_bounds_options_exit_2_before_any_datagram_is_sent(string options)
    {
        using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)sink.Client.LocalEndPoint!).Port;

        ProcessResult result = Connect([$"127.0.0.1:{port}", .. options.Split(' ')]);

        Assert.Equal(2, result.ExitCode);
        Thread.Sleep(200);
        Assert.Equal(0, sink.Available);
    }

    [Fact]
    public void a14_a_report_in_a_missing_directory_exits_2_naming_the_error_before_any_datagram_is_sent()
    {
        using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)sink.Client.LocalEndPoint!).Port;
        string path = Path.Combine(_dir, "no-such-directory", "r.json");

        ProcessResult result = Connect([$"127.0.0.1:{port}", "--frames", "10", "--report", path]);

        Assert.Equal(2, result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Error), "nothing on standard error");
        Assert.True(
            result.Error.Contains("no-such-directory", StringComparison.Ordinal)
                || result.Error.Contains("Could not find", StringComparison.OrdinalIgnoreCase)
                || result.Error.Contains("No such file", StringComparison.OrdinalIgnoreCase)
                || result.Error.Contains("DirectoryNotFound", StringComparison.Ordinal),
            result.Error
        );
        Thread.Sleep(200);
        Assert.Equal(0, sink.Available);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void a14_listen_with_encode_ms_101_exits_2()
    {
        Assert.False(string.IsNullOrEmpty(_build.Directory));

        ProcessResult result = SimulationBuild.Run(
            "doment-agent",
            ["listen", "--port", "0", "--bind", "127.0.0.1", "--encode-ms", "101"],
            Generous
        );

        Assert.Equal(2, result.ExitCode);
    }

    // ---------------------------------------------------------------------------------------------------------
    // A2: the report file on each exit the command line can reach

    // The client's first Control datagram: the 12-byte head, then a StreamRequest record of 3 + 19 bytes.
    private const int RequestBytes = 34;

    // The host's first Control datagram, acknowledging the client's first, with one record of this kind and body.
    private static byte[] ControlDatagram(byte kind, ReadOnlySpan<byte> body)
    {
        byte[] reply = [0x44, 0x4D, 1, 42, 0, 0, 0, 1, 0, 0, 0, 1, kind, (byte)(body.Length >> 8), (byte)body.Length, .. body];
        return reply;
    }

    [Fact]
    public void a2_a_client_killed_with_sigkill_mid_session_leaves_no_file_at_the_report_path()
    {
        using RunningProcess agent = StartAgent(out string address);
        string path = Path.Combine(_dir, "killed.json");
        using RunningProcess client = RunningProcess.Start(
            "doment",
            ["connect", address, "--duration", "30", "--report", path, "--state-dir", _clientState, "--host", _agentId]
        );
        agent.WaitForLine(
            l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains(" open peer ", StringComparison.Ordinal),
            Wait
        );
        Thread.Sleep(1500);

        client.Signal("KILL");
        client.WaitForExit(Wait);

        Assert.False(File.Exists(path), "a killed client left a report");
    }

    [Fact]
    public void a2_a_client_ended_with_sigint_writes_the_report_and_leaves_no_temporary_file()
    {
        using RunningProcess agent = StartAgent(out string address);
        string path = Path.Combine(_dir, "interrupted.json");
        using RunningProcess client = RunningProcess.Start(
            "doment",
            ["connect", address, "--duration", "30", "--report", path, "--state-dir", _clientState, "--host", _agentId]
        );
        agent.WaitForLine(
            l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains(" open peer ", StringComparison.Ordinal),
            Wait
        );
        Thread.Sleep(1500);

        client.Signal("INT");
        int exit = client.WaitForExit(TimeSpan.FromSeconds(30));

        Assert.True(File.Exists(path), $"no report after SIGINT (exit {exit})");
        Assert.False(File.Exists(path + ".tmp"));
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("doment-harness-report/1", document.RootElement.GetProperty("schema").GetString());
        Assert.Equal(exit, Long(document.RootElement, "exitCode"));
    }

    [Fact]
    public void a2_exit_0_writes_the_report_and_exit_2_writes_none()
    {
        using RunningProcess agent = StartAgent(out string address);
        string good = Path.Combine(_dir, "exit0.json");
        string never = Path.Combine(_dir, "exit2.json");

        ProcessResult ok = Connect([address, "--frames", "30", "--report", good]);
        ProcessResult usage = Connect([address, "--frames", "30", "--refresh", "9", "--report", never]);

        Assert.Equal(0, ok.ExitCode);
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(good));
        Assert.Equal(0, Long(document.RootElement, "exitCode"));
        Assert.False(File.Exists(good + ".tmp"));
        Assert.Equal(2, usage.ExitCode);
        Assert.False(File.Exists(never));
        Assert.False(File.Exists(never + ".tmp"));
    }

    [Fact]
    public void a2_exit_4_with_no_answer_writes_the_report_with_exit_code_4_and_null_stage_values()
    {
        using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)sink.Client.LocalEndPoint!).Port;
        string path = Path.Combine(_dir, "exit4.json");

        ProcessResult result = Connect([$"127.0.0.1:{port}", "--frames", "10", "--report", path]);

        Assert.Equal(4, result.ExitCode);
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement report = document.RootElement;
        Assert.Equal(4, Long(report, "exitCode"));
        Assert.False(report.GetProperty("accepted").GetBoolean());
        Assert.Equal(0, Long(report.GetProperty("stages").GetProperty("endToEnd"), "count"));
        Assert.Equal(JsonValueKind.Null, report.GetProperty("stages").GetProperty("endToEnd").GetProperty("p50Ns").ValueKind);
        Assert.Equal(JsonValueKind.Null, report.GetProperty("clock").GetProperty("offsetNs").ValueKind);
    }

    [Fact]
    public async Task a2_exit_5_on_busy_and_exit_3_on_a_stall_write_the_report_with_the_exit_code()
    {
        // StreamBusy (record kind 3) of reason 1, or a StreamAccept (kind 2) of the request and nothing after it.
        foreach ((byte reply, string name, int exit) in new[] { ((byte)3, "busy", 5), ((byte)2, "stall", 3) })
        {
            using var host = new SecureUdpHost(_agentState);
            string path = Path.Combine(_dir, name + ".json");
            using var cancel = new CancellationTokenSource();
            Task script = Task.Run(() =>
            {
                var buffer = new byte[SecureLimits.MaxDatagram];
                while (!cancel.IsCancellationRequested)
                {
                    if (!host.TryReceive(buffer, TimeSpan.FromMilliseconds(100), out int length))
                    {
                        continue;
                    }

                    byte[] request = buffer[..length];
                    if (request.Length == RequestBytes && request[3] == 42 && request[12] == 1)
                    {
                        host.Send(reply == 3 ? ControlDatagram(3, [1]) : ControlDatagram(2, request.AsSpan(15)));
                        if (reply == 3)
                        {
                            return;
                        }
                    }
                }
            });

            ProcessResult result = Connect([$"127.0.0.1:{host.Port}", "--frames", "100", "--timeout", "2", "--report", path]);
            cancel.Cancel();
            await script;

            Assert.True(result.ExitCode == exit, $"{name}: exit {result.ExitCode}: {result.Error}");
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(exit, Long(document.RootElement, "exitCode"));
            if (exit == 3)
            {
                Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("workerEnd").ValueKind);
                Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("delivery").GetProperty("captured").ValueKind);
            }
        }
    }
}
