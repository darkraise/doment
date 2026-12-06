using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Doment.Core.Transport;
using Doment.Protocol.Skeleton;

namespace Doment.EndToEnd.Tests;

[Collection(EndToEndGroup.Name)]
public sealed partial class AgentProcessTests(SimulationBuild build)
{
    private const string Usage =
        "usage: doment-agent [--version | --help] | listen --port <n> [--bind <ipv4>] [--encode-ms <n>] [--state-dir <dir>]\n"
        + "       | pair [--timeout <s>] [--yes] [--state-dir <dir>] | devices [revoke <id>] [--state-dir <dir>]\n";
    private const string HeldPort = "{held}";
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("TERM")]
    [InlineData("INT")]
    public void StopsOnSignal(string signal)
    {
        using RunningProcess agent = StartAgent(out int port);
        using var client = new ScriptedClient(port, 0x0b0b0002);
        client.Hello(new StreamParameters(SkeletonLimits.MaxFrames, 60, 64, 64));
        client.Await(MessageType.Accept, Wait);
        client.Await(MessageType.Fragment, Wait);

        var watch = Stopwatch.StartNew();
        agent.Signal(signal);
        Assert.Equal(EndReason.Stopped, client.Await(MessageType.End, Wait));
        Assert.Equal(0, agent.WaitForExit(Wait));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"exited {watch.Elapsed} after SIG{signal}");
        Assert.Contains(
            agent.ErrorLines(),
            l =>
                l.StartsWith("session 0b0b0002 close ", StringComparison.Ordinal)
                && l.Contains(" end stopped ", StringComparison.Ordinal)
        );
    }

    [Theory]
    [InlineData(2, "listen")]
    [InlineData(2, "listen", "--port", "70000")]
    [InlineData(2, "listen", "--port", "0", "--bind", "1.2.3")]
    [InlineData(2, "bogus")]
    [InlineData(1, "listen", "--port", HeldPort)]
    public void UsageAndBindErrors(int exitCode, params string[] arguments)
    {
        using UdpDatagramSocket held = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Any, 0));
        string heldPort = ((IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(held.LocalAddress)).Port.ToString(
            CultureInfo.InvariantCulture
        );

        ProcessResult result = SimulationBuild.Run("doment-agent", arguments.Select(a => a == HeldPort ? heldPort : a), Generous);

        Assert.Equal(exitCode, result.ExitCode);
        if (exitCode == 2)
        {
            Assert.Equal(Usage, result.Error);
        }
        else
        {
            Assert.Contains(SocketError.AddressAlreadyInUse.ToString(), result.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("listening", result.Error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EncodeMsBounds()
    {
        ProcessResult result = SimulationBuild.Run("doment-agent", ["listen", "--port", "0", "--encode-ms", "101"], Generous);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(Usage, result.Error);
    }

    [GeneratedRegex(@"^listening 127\.0\.0\.1:(\d+)$")]
    private static partial Regex ListeningLine();

    private RunningProcess StartAgent(out int port)
    {
        Assert.NotNull(build.Directory);
        RunningProcess agent = RunningProcess.Start("doment-agent", ["listen", "--port", "0", "--bind", "127.0.0.1"]);
        try
        {
            string line = agent.WaitForLine(l => l.StartsWith("listening ", StringComparison.Ordinal), Wait);
            Match match = ListeningLine().Match(line);
            Assert.True(match.Success, line);
            port = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            Assert.InRange(port, 1, 65535);
            return agent;
        }
        catch
        {
            agent.Dispose();
            throw;
        }
    }

    // A client scripted datagram by datagram over a real UDP socket on loopback.
    private sealed class ScriptedClient(int port, uint session) : IDisposable
    {
        private readonly UdpDatagramSocket _socket = UdpDatagramSocket.Open(null);
        private readonly SocketAddress _host = new IPEndPoint(IPAddress.Loopback, port).Serialize();
        private readonly SocketAddress _from = new(AddressFamily.InterNetwork);
        private readonly byte[] _send = new byte[SkeletonLimits.MaxDatagram];
        private readonly byte[] _receive = new byte[SkeletonLimits.MaxDatagram * 2];

        public void Hello(StreamParameters parameters) =>
            _socket.Send(_send.AsSpan(0, SkeletonWriter.WriteHello(_send, session, parameters)), _host);

        // Receives until a datagram of this session and type arrives and returns its end reason (End only).
        public EndReason Await(MessageType type, TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (true)
            {
                TimeSpan left = timeout - watch.Elapsed;
                Assert.True(left > TimeSpan.Zero, $"no {type} of session {session:x8} within {timeout}");
                if (
                    _socket.TryReceive(_receive, _from, left, out int length)
                    && SkeletonParser.Parse(_receive.AsSpan(0, length), out SkeletonMessage message) == Rejection.None
                    && message.Session == session
                    && message.Type == type
                )
                {
                    return message.End;
                }
            }
        }

        public void Dispose() => _socket.Dispose();
    }
}
