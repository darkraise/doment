using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;

namespace Doment.EndToEnd.Tests;

[Collection(EndToEndGroup.Name)]
[UnsupportedOSPlatform("windows")]
public sealed partial class AgentProcessTests(SimulationBuild build, PairedState paired) : IClassFixture<PairedState>, IDisposable
{
    private const string Usage =
        "usage: doment-agent [--version | --help] | listen --port <n> [--bind <ipv4>] [--encode-ms <n>] [--state-dir <dir>]\n"
        + "       | pair [--timeout <s>] [--yes] [--state-dir <dir>] | devices [revoke <id>] [--state-dir <dir>]\n";
    private const string HeldPort = "{held}";
    private const string AgentState = "{state}";
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly string _root = Directory.CreateTempSubdirectory("doment-agent-process-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("TERM")]
    [InlineData("INT")]
    public void StopsOnSignal(string signal)
    {
        (string agentState, string clientState) = paired.CopyTo(_root);
        using RunningProcess agent = StartAgent(agentState, out int port);
        using var client = new ScriptedClient(new SecureUdpClient(clientState, agentState, port));
        client.Connect(Wait);
        client.Request(new StreamParameters(MediaLimits.MaxFrames, 60, 64, 64));
        client.Await(RecordKind.StreamAccept, Wait);
        client.AwaitMedia(Wait);

        var watch = Stopwatch.StartNew();
        agent.Signal(signal);
        Assert.Equal(EndReason.Stopped, client.Await(RecordKind.StreamEnd, Wait));
        Assert.Equal(0, agent.WaitForExit(Wait));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"exited {watch.Elapsed} after SIG{signal}");
        // The session's id is the connection id the agent chose, so the one session's close line is matched by form.
        Assert.Contains(
            agent.ErrorLines(),
            l =>
                l.StartsWith("session ", StringComparison.Ordinal)
                && l.Contains(" close ", StringComparison.Ordinal)
                && l.Contains(" end stopped ", StringComparison.Ordinal)
        );
    }

    [Theory]
    [InlineData(2, "listen")]
    [InlineData(2, "listen", "--port", "70000")]
    [InlineData(2, "listen", "--port", "0", "--bind", "1.2.3")]
    [InlineData(2, "bogus")]
    [InlineData(1, "listen", "--port", HeldPort, "--state-dir", AgentState)]
    public void UsageAndBindErrors(int exitCode, params string[] arguments)
    {
        using UdpDatagramSocket held = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Any, 0));
        string heldPort = ((IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(held.LocalAddress)).Port.ToString(
            CultureInfo.InvariantCulture
        );

        string agentState = arguments.Contains(AgentState) ? paired.CopyTo(_root).Agent : AgentState;
        ProcessResult result = SimulationBuild.Run(
            "doment-agent",
            arguments.Select(a =>
                a switch
                {
                    HeldPort => heldPort,
                    AgentState => agentState,
                    _ => a,
                }
            ),
            Generous
        );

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

    private RunningProcess StartAgent(string agentState, out int port)
    {
        Assert.NotNull(build.Directory);
        RunningProcess agent = RunningProcess.Start(
            "doment-agent",
            ["listen", "--port", "0", "--bind", "127.0.0.1", "--state-dir", agentState]
        );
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

    // A client scripted message by message over a sealed connection on loopback, with the paired client's key. It
    // keeps its side of the control stream and sends no Feedback.
    internal sealed class ScriptedClient(SecureUdpClient secure) : IDisposable
    {
        private const int RecordHeaderBytes = 3;
        private readonly ControlStream _control = new(Stopwatch.Frequency);
        private readonly byte[] _send = new byte[MediaLimits.MaxPlaintext];
        private readonly byte[] _receive = new byte[SecureLimits.MaxDatagram];
        private readonly byte[] _record = new byte[MediaLimits.MaxPlaintext];

        public void Connect(TimeSpan timeout) => secure.Connect(timeout);

        public void Request(StreamParameters parameters)
        {
            int length = MediaWriter.WriteRecord(_record, RecordKind.StreamRequest, parameters);
            Assert.True(
                _control.Enqueue(RecordKind.StreamRequest, _record.AsSpan(RecordHeaderBytes, length - RecordHeaderBytes))
            );
            Pump();
        }

        // Receives until a record of this kind arrives on the control stream and returns its end reason (StreamEnd only).
        public EndReason Await(RecordKind kind, TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (true)
            {
                while (_control.TryTakeRecord(_record, out _, out int taken))
                {
                    var reader = new RecordReader(_record.AsSpan(0, taken));
                    if (
                        reader.Next(out ControlRecord record, out bool done) == MediaRejection.None
                        && !done
                        && record.Kind == kind
                    )
                    {
                        return record.End;
                    }
                }

                Assert.True(Receive(timeout - watch.Elapsed, out _), $"no {kind} within {timeout}");
            }
        }

        public void AwaitMedia(TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            MediaType type;
            do
            {
                Assert.True(Receive(timeout - watch.Elapsed, out type), $"no Media packet within {timeout}");
            } while (type != MediaType.Media);
        }

        public void Dispose() => secure.Dispose();

        // One message from the agent; a Control message goes to the control stream, which acknowledges it.
        private bool Receive(TimeSpan left, out MediaType type)
        {
            type = default;
            while (left > TimeSpan.Zero)
            {
                var watch = Stopwatch.StartNew();
                Pump();
                if (
                    secure.TryReceive(_receive, left, out int length)
                    && MediaParser.Parse(_receive.AsSpan(0, length), out MediaMessage message) == MediaRejection.None
                )
                {
                    type = message.Type;
                    if (type == MediaType.Control)
                    {
                        _control.OnControl(message, Stopwatch.GetTimestamp());
                        Pump();
                    }

                    return true;
                }

                left -= watch.Elapsed;
            }

            return false;
        }

        private void Pump()
        {
            while (_control.TryWrite(Stopwatch.GetTimestamp(), _send, out int length))
            {
                secure.Send(_send.AsSpan(0, length));
            }
        }
    }
}
