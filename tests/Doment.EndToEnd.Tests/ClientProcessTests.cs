using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;

namespace Doment.EndToEnd.Tests;

[Collection(EndToEndGroup.Name)]
[UnsupportedOSPlatform("windows")]
public sealed partial class ClientProcessTests : IClassFixture<PairedState>, IDisposable
{
    private const string Usage =
        "usage: doment [--version | --help] | connect <ipv4>:<port> (--frames <n> | --duration <s>) [--fps <n>] [--size <w>x<h>] [--timeout <s>] [--refresh <hz>] [--deadline-ms <n>] [--decode-ms <n>] [--transport auto|udp|tcp] [--bitrate <kbps>] [--max-bitrate <kbps>] [--fixed-bitrate <kbps>] [--report <path> [--report-frames]] [--host <id>] [--state-dir <dir>]\n"
        + "       | pair <ipv4>:<port> [--name <text>] [--yes] [--state-dir <dir>] | hosts [remove <id>] [--state-dir <dir>]\n";
    private const string SinkAddress = "{sink}";
    private const string MissingDirectory = "{missing}";
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly SimulationBuild _build;
    private readonly string _root = Directory.CreateTempSubdirectory("doment-client-process-").FullName;
    private readonly string _agentState;
    private readonly string _clientState;
    private readonly string _agentId;

    public ClientProcessTests(SimulationBuild build, PairedState paired)
    {
        _build = build;
        (_agentState, _clientState) = paired.CopyTo(_root);
        _agentId = StateKey.Display(_agentState);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void StreamsOverLoopback()
    {
        using RunningProcess agent = StartAgent(out string address);
        for (int run = 0; run < 2; run++)
        {
            ProcessResult result = SimulationBuild.Run("doment", Connect(address, "--frames", "120"), Generous);

            Assert.True(result.ExitCode == 0, $"run {run} exited {result.ExitCode}: {result.Error}");
            JsonElement json = JsonLine(result.Output);
            Assert.True(json.GetProperty("ended").GetBoolean());
            Assert.Equal(0, json.GetProperty("corrupt").GetInt64());
            string close = CloseLine(agent, json);
            Assert.Contains(" end bye ", close, StringComparison.Ordinal);
            Assert.Equal(FramesSent(close), json.GetProperty("complete").GetInt64());
        }

        StopAgent(agent);
    }

    [Fact]
    public void SecondClientGetsBusy()
    {
        using RunningProcess agent = StartAgent(out string address);
        using RunningProcess first = RunningProcess.Start("doment", Connect(address, "--frames", "600"));
        agent.WaitForLine(IsSessionOpen, Wait);

        ProcessResult second = SimulationBuild.Run("doment", Connect(address, "--frames", "30"), Generous);

        Assert.Equal(5, second.ExitCode);
        Assert.Contains("busy 1", second.Error, StringComparison.Ordinal);
        Assert.False(JsonLine(second.Output).GetProperty("accepted").GetBoolean());
        agent.WaitForLine(l => l.StartsWith("busy 1 peer ", StringComparison.Ordinal), Wait);
        Assert.Equal(0, first.WaitForExit(TimeSpan.FromSeconds(30)));
        JsonElement json = JsonLine(first.Output());
        Assert.True(json.GetProperty("ended").GetBoolean());
        Assert.Equal(0, json.GetProperty("incomplete").GetInt64());
        Assert.Equal(0, json.GetProperty("corrupt").GetInt64());

        StopAgent(agent);
    }

    [Fact]
    public void NoAnswer()
    {
        using UdpDatagramSocket sink = OpenSink(out string address);
        var watch = Stopwatch.StartNew();
        using RunningProcess client = RunningProcess.Start("doment", Connect(address, "--frames", "30"));

        int exitCode = client.WaitForExit(TimeSpan.FromSeconds(20));
        TimeSpan elapsed = watch.Elapsed;

        Assert.Equal(4, exitCode);
        Assert.InRange(elapsed, TimeSpan.FromSeconds(4.5), TimeSpan.FromSeconds(7));
        Assert.False(JsonLine(client.Output()).GetProperty("accepted").GetBoolean());
        // The client has exited, so every ClientHello it sent is already queued on the sink.
        Assert.Equal(25, Drain(sink, SecureType.ClientHello));
    }

    [Theory]
    [InlineData(SinkAddress, "--frames", "0")]
    [InlineData(SinkAddress, "--frames", "30", "--fps", "9")]
    [InlineData(SinkAddress, "--frames", "30", "--fps", "121")]
    [InlineData(SinkAddress, "--frames", "30", "--size", "7681x1")]
    [InlineData("127.0.0.1", "--frames", "30")]
    public void UsageErrors(string target, params string[] options)
    {
        using UdpDatagramSocket sink = OpenSink(out string address);

        ProcessResult result = SimulationBuild.Run(
            "doment",
            ["connect", target == SinkAddress ? address : target, .. options],
            Generous
        );

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(Usage, result.Error);
        Assert.Equal(string.Empty, result.Output);
        Assert.Equal(0, Drain(sink, null));
    }

    [Fact]
    public void InterruptSendsBye()
    {
        using RunningProcess agent = StartAgent(out string address);
        using RunningProcess client = RunningProcess.Start("doment", Connect(address, "--frames", "600"));
        agent.WaitForLine(IsSessionOpen, Wait);
        Thread.Sleep(500);

        client.Signal("INT");

        Assert.Equal(3, client.WaitForExit(Wait));
        JsonElement json = JsonLine(client.Output());
        Assert.False(json.GetProperty("ended").GetBoolean());
        Assert.Contains(" end bye ", CloseLine(agent, json), StringComparison.Ordinal);

        StopAgent(agent);
    }

    [Fact]
    public void KilledClientIsLost()
    {
        using RunningProcess agent = StartAgent(out string address);
        using (RunningProcess client = RunningProcess.Start("doment", Connect(address, "--frames", "600")))
        {
            agent.WaitForLine(IsSessionOpen, Wait);
            Thread.Sleep(500);

            var watch = Stopwatch.StartNew();
            client.Signal("KILL");
            agent.WaitForLine(
                l =>
                    l.StartsWith("session ", StringComparison.Ordinal)
                    && l.Contains(" close ", StringComparison.Ordinal)
                    && l.Contains(" end client-lost ", StringComparison.Ordinal),
                Wait
            );
            Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
            client.WaitForExit(Wait);
        }

        ProcessResult next = SimulationBuild.Run("doment", Connect(address, "--frames", "30"), Generous);
        Assert.True(next.ExitCode == 0, $"exited {next.ExitCode}: {next.Error}");
        Assert.True(JsonLine(next.Output).GetProperty("ended").GetBoolean());

        StopAgent(agent);
    }

    [Theory]
    [InlineData("--frames", "30", "--duration", "5")]
    [InlineData("--frames", "30", "--refresh", "9")]
    [InlineData("--frames", "30", "--refresh", "361")]
    [InlineData("--frames", "30", "--deadline-ms", "0")]
    [InlineData("--frames", "30", "--deadline-ms", "1001")]
    [InlineData("--frames", "30", "--decode-ms", "9")]
    [InlineData("--frames", "30", "--report-frames")]
    [InlineData("--frames", "432001")]
    [InlineData("--frames", "30", "--report", MissingDirectory)]
    public void OptionBounds(params string[] options)
    {
        using UdpDatagramSocket sink = OpenSink(out string address);
        string missing = Path.Combine(Path.GetTempPath(), "doment-missing-" + Guid.NewGuid().ToString("N"), "r.json");

        ProcessResult result = SimulationBuild.Run(
            "doment",
            ["connect", address, .. options.Select(o => o == MissingDirectory ? missing : o)],
            Generous
        );

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(string.Empty, result.Output);
        if (options.Contains(MissingDirectory))
        {
            Assert.StartsWith("report " + missing + ".tmp: ", result.Error, StringComparison.Ordinal);
            Assert.EndsWith(Usage, result.Error, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(Usage, result.Error);
        }

        Assert.Equal(0, Drain(sink, null));
    }

    [Fact]
    public void DurationAndDefaults()
    {
        using (var host = new SecureUdpHost(_agentState))
        using (
            RunningProcess client = RunningProcess.Start(
                "doment",
                Connect($"127.0.0.1:{host.Port}", "--duration", "5", "--fps", "60")
            )
        )
        {
            var buffer = new byte[SecureLimits.MaxDatagram];
            Assert.True(host.TryReceive(buffer, Wait, out int length), "no StreamRequest");
            Assert.Equal(MediaRejection.None, MediaParser.Parse(buffer.AsSpan(0, length), out MediaMessage control));
            Assert.Equal(MediaType.Control, control.Type);
            var records = new RecordReader(control.Records);
            Assert.Equal(MediaRejection.None, records.Next(out ControlRecord request, out bool done));
            Assert.False(done);
            Assert.Equal(RecordKind.StreamRequest, request.Kind);
            Assert.Equal(300u, request.Parameters.Frames);
            client.Signal("KILL");
            client.WaitForExit(Wait);
        }

        using RunningProcess agent = StartAgent(out string address);
        using var directory = new TemporaryDirectory();
        string path = Path.Combine(directory.Path, "r.json");
        ProcessResult result = SimulationBuild.Run(
            "doment",
            Connect(address, "--frames", "20", "--fps", "10", "--report", path),
            Generous
        );

        Assert.True(result.ExitCode == 0, $"exited {result.ExitCode}: {result.Error}");
        using (JsonDocument report = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(10, report.RootElement.GetProperty("refreshHz").GetInt32());
            Assert.Equal(10, report.RootElement.GetProperty("fps").GetInt32());
        }

        StopAgent(agent);
    }

    // A rename that fails (the report path is a directory) prints the error, keeps the exit code and leaves no
    // temporary file.
    [Fact]
    public void ReportRenameFails()
    {
        using RunningProcess agent = StartAgent(out string address);
        using var directory = new TemporaryDirectory();
        string path = Path.Combine(directory.Path, "r.json");
        Directory.CreateDirectory(path);

        ProcessResult result = SimulationBuild.Run("doment", Connect(address, "--frames", "20", "--report", path), Generous);

        Assert.True(result.ExitCode == 0, $"exited {result.ExitCode}: {result.Error}");
        Assert.Contains("report " + path + ": ", result.Error, StringComparison.Ordinal);
        Assert.True(Directory.Exists(path), "the report path changed");
        Assert.False(File.Exists(path + ".tmp"), "the temporary file is left");
    }

    [Fact]
    public void ReportFile()
    {
        using RunningProcess agent = StartAgent(out string address);
        using var directory = new TemporaryDirectory();
        string path = Path.Combine(directory.Path, "r.json");

        ProcessResult result = SimulationBuild.Run("doment", Connect(address, "--frames", "60", "--report", path), Generous);

        Assert.True(result.ExitCode == 0, $"exited {result.ExitCode}: {result.Error}");
        Assert.Equal(21, JsonLine(result.Output).EnumerateObject().Count());
        Assert.False(File.Exists(path + ".tmp"), "the temporary file is left");
        using (JsonDocument report = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal("doment-harness-report/1", report.RootElement.GetProperty("schema").GetString());
            Assert.Equal(0, report.RootElement.GetProperty("exitCode").GetInt32());
        }

        // The client inherits this process's working directory.
        string[] before = Directory.GetFileSystemEntries(Environment.CurrentDirectory);
        ProcessResult plain = SimulationBuild.Run("doment", Connect(address, "--frames", "30"), Generous);
        Assert.True(plain.ExitCode == 0, $"exited {plain.ExitCode}: {plain.Error}");
        Assert.Equal(before.Order(), Directory.GetFileSystemEntries(Environment.CurrentDirectory).Order());

        string killed = Path.Combine(directory.Path, "killed.json");
        int opens = Count(agent, " open peer ");
        using (RunningProcess client = RunningProcess.Start("doment", Connect(address, "--frames", "600", "--report", killed)))
        {
            WaitForCount(agent, " open peer ", opens + 1);
            Thread.Sleep(500);
            client.Signal("KILL");
            client.WaitForExit(Wait);
        }

        Assert.False(File.Exists(killed), "a killed client wrote its report");
        WaitForCount(agent, " end client-lost ", 1);

        string interrupted = Path.Combine(directory.Path, "interrupted.json");
        opens = Count(agent, " open peer ");
        using (
            RunningProcess client = RunningProcess.Start("doment", Connect(address, "--frames", "600", "--report", interrupted))
        )
        {
            WaitForCount(agent, " open peer ", opens + 1);
            Thread.Sleep(500);
            client.Signal("INT");
            Assert.Equal(3, client.WaitForExit(Wait));
        }

        using (JsonDocument report = JsonDocument.Parse(File.ReadAllText(interrupted)))
        {
            Assert.Equal(3, report.RootElement.GetProperty("exitCode").GetInt32());
        }

        StopAgent(agent);
    }

    // Session lines only: each connection also prints its own open and close lines.
    private static int Count(RunningProcess agent, string text) =>
        agent
            .ErrorLines()
            .Count(l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains(text, StringComparison.Ordinal));

    private static bool IsSessionOpen(string line) =>
        line.StartsWith("session ", StringComparison.Ordinal) && line.Contains(" open peer ", StringComparison.Ordinal);

    // The paired client state, pinning the agent by its id: the agent listens on a port of its own, not the address
    // recorded at pairing.
    private string[] Connect(string address, params string[] options) =>
        ["connect", address, .. options, "--state-dir", _clientState, "--host", _agentId];

    private static void WaitForCount(RunningProcess agent, string text, int count)
    {
        var watch = Stopwatch.StartNew();
        while (Count(agent, text) < count)
        {
            Assert.True(watch.Elapsed < Wait, $"fewer than {count} lines with '{text}'");
            Thread.Sleep(10);
        }
    }

    [GeneratedRegex(@"^listening 127\.0\.0\.1:(\d+)$")]
    private static partial Regex ListeningLine();

    [GeneratedRegex(@" frames (\d+) ")]
    private static partial Regex FramesField();

    private static JsonElement JsonLine(string output)
    {
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        using JsonDocument document = JsonDocument.Parse(lines[0]);
        return document.RootElement.Clone();
    }

    private static string CloseLine(RunningProcess agent, JsonElement json)
    {
        string prefix = "session " + json.GetProperty("session").GetString() + " close ";
        return agent.WaitForLine(l => l.StartsWith(prefix, StringComparison.Ordinal), Wait);
    }

    private static long FramesSent(string close)
    {
        Match match = FramesField().Match(close);
        Assert.True(match.Success, close);
        return long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private static UdpDatagramSocket OpenSink(out string address)
    {
        UdpDatagramSocket sink = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        var bound = (IPEndPoint)new IPEndPoint(IPAddress.Loopback, 0).Create(sink.LocalAddress);
        address = "127.0.0.1:" + bound.Port.ToString(CultureInfo.InvariantCulture);
        return sink;
    }

    // Counts the datagrams already queued on the socket (of one type, or all when type is null).
    private static int Drain(UdpDatagramSocket socket, SecureType? type)
    {
        var buffer = new byte[SecureLimits.MaxDatagram * 2];
        var from = new SocketAddress(AddressFamily.InterNetwork);
        int count = 0;
        while (socket.TryReceive(buffer, from, TimeSpan.FromMilliseconds(300), out int length))
        {
            if (
                type is null
                || (
                    SecureParser.Parse(buffer.AsSpan(0, length), out SecureMessage message) == SecureRejection.None
                    && message.Type == type
                )
            )
            {
                count++;
            }
        }

        return count;
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("doment-report-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private RunningProcess StartAgent(out string address)
    {
        Assert.NotNull(_build.Directory);
        RunningProcess agent = RunningProcess.Start(
            "doment-agent",
            ["listen", "--port", "0", "--bind", "127.0.0.1", "--state-dir", _agentState]
        );
        try
        {
            string line = agent.WaitForLine(l => l.StartsWith("listening ", StringComparison.Ordinal), Wait);
            Match match = ListeningLine().Match(line);
            Assert.True(match.Success, line);
            address = "127.0.0.1:" + match.Groups[1].Value;
            return agent;
        }
        catch
        {
            agent.Dispose();
            throw;
        }
    }

    private static void StopAgent(RunningProcess agent)
    {
        agent.Signal("TERM");
        Assert.Equal(0, agent.WaitForExit(Wait));
    }
}
