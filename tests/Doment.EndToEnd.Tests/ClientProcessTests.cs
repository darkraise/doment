using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Doment.Core.Transport;
using Doment.Protocol.Skeleton;

namespace Doment.EndToEnd.Tests;

[Collection(EndToEndGroup.Name)]
public sealed partial class ClientProcessTests(SimulationBuild build)
{
    private const string Usage =
        "usage: doment [--version | --help] | connect <ipv4>:<port> --frames <n> [--fps <n>] [--size <w>x<h>] [--timeout <s>]\n";
    private const string SinkAddress = "{sink}";
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public void StreamsOverLoopback()
    {
        using RunningProcess agent = StartAgent(out string address);
        for (int run = 0; run < 2; run++)
        {
            ProcessResult result = SimulationBuild.Run("doment", ["connect", address, "--frames", "120"], Generous);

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
        using RunningProcess first = RunningProcess.Start("doment", ["connect", address, "--frames", "600"]);
        agent.WaitForLine(l => l.Contains(" open peer ", StringComparison.Ordinal), Wait);

        ProcessResult second = SimulationBuild.Run("doment", ["connect", address, "--frames", "30"], Generous);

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
        using RunningProcess client = RunningProcess.Start("doment", ["connect", address, "--frames", "30"]);

        int exitCode = client.WaitForExit(TimeSpan.FromSeconds(20));
        TimeSpan elapsed = watch.Elapsed;

        Assert.Equal(4, exitCode);
        Assert.InRange(elapsed, TimeSpan.FromSeconds(4.5), TimeSpan.FromSeconds(7));
        Assert.False(JsonLine(client.Output()).GetProperty("accepted").GetBoolean());
        // The client has exited, so every Hello it sent is already queued on the sink.
        Assert.Equal(25, Drain(sink, MessageType.Hello));
    }

    [Theory]
    [InlineData(SinkAddress, "--frames", "0")]
    [InlineData(SinkAddress, "--frames", "30", "--fps", "9")]
    [InlineData(SinkAddress, "--frames", "30", "--fps", "121")]
    [InlineData(SinkAddress, "--frames", "30", "--size", "257x1")]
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
        using RunningProcess client = RunningProcess.Start("doment", ["connect", address, "--frames", "600"]);
        agent.WaitForLine(l => l.Contains(" open peer ", StringComparison.Ordinal), Wait);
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
        using (RunningProcess client = RunningProcess.Start("doment", ["connect", address, "--frames", "600"]))
        {
            agent.WaitForLine(l => l.Contains(" open peer ", StringComparison.Ordinal), Wait);
            Thread.Sleep(500);

            var watch = Stopwatch.StartNew();
            client.Signal("KILL");
            agent.WaitForLine(
                l => l.Contains(" close ", StringComparison.Ordinal) && l.Contains(" end client-lost ", StringComparison.Ordinal),
                Wait
            );
            Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
            client.WaitForExit(Wait);
        }

        ProcessResult next = SimulationBuild.Run("doment", ["connect", address, "--frames", "30"], Generous);
        Assert.True(next.ExitCode == 0, $"exited {next.ExitCode}: {next.Error}");
        Assert.True(JsonLine(next.Output).GetProperty("ended").GetBoolean());

        StopAgent(agent);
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
    private static int Drain(UdpDatagramSocket socket, MessageType? type)
    {
        var buffer = new byte[SkeletonLimits.MaxDatagram * 2];
        var from = new SocketAddress(AddressFamily.InterNetwork);
        int count = 0;
        while (socket.TryReceive(buffer, from, TimeSpan.FromMilliseconds(300), out int length))
        {
            if (
                type is null
                || (
                    SkeletonParser.Parse(buffer.AsSpan(0, length), out SkeletonMessage message) == Rejection.None
                    && message.Type == type
                )
            )
            {
                count++;
            }
        }

        return count;
    }

    private RunningProcess StartAgent(out string address)
    {
        Assert.NotNull(build.Directory);
        RunningProcess agent = RunningProcess.Start("doment-agent", ["listen", "--port", "0", "--bind", "127.0.0.1"]);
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
