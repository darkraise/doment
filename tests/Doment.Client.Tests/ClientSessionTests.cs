using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Doment.Core;
using Doment.Core.Transport;
using Doment.Protocol.Skeleton;
using Doment.Simulation;

namespace Doment.Client.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ClientGroup
{
    public const string Name = "Client";
}

public enum StallRule
{
    HostSilentAfterTenFrames,
    TimeoutOnLongerStream,
    InterruptBeforeAccept,
}

[Collection(ClientGroup.Name)]
public sealed class ClientSessionTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);
    private static readonly StreamParameters Three = new(3, 60, 64, 64);

    [Fact]
    public void BusyEndsSession()
    {
        using var pair = new ScriptedPair(Three);
        Received hello = pair.Host.WaitFor(MessageType.Hello, Generous);
        pair.Host.Busy(hello.Session, BusyReason.Busy);

        ClientResult result = pair.Finish(Generous);
        Thread.Sleep(300);

        Assert.Equal(5, result.ExitCode);
        Assert.Equal(BusyReason.Busy, result.Busy);
        Assert.False(result.Accepted);
        Assert.Equal(0, pair.Host.Count(MessageType.Keepalive));
        Assert.Equal(0, pair.Host.Count(MessageType.Bye));
    }

    [Fact]
    public void IgnoresAndRejects()
    {
        using var pair = new ScriptedPair(Three);
        uint id = pair.Host.WaitFor(MessageType.Hello, Generous).Session;
        var buffer = new byte[SkeletonLimits.MaxDatagram];

        pair.Rogue.Send(buffer.AsSpan(0, SkeletonWriter.WriteEnd(buffer, id, 0, 0, 0, EndReason.Done)), pair.ClientAddress);
        pair.Host.Raw(buffer.AsSpan(0, SkeletonWriter.WriteEnd(buffer, id + 1, 0, 0, 0, EndReason.Done)));
        pair.Host.Raw(buffer.AsSpan(0, SkeletonWriter.WriteBye(buffer, id)));
        pair.Host.Raw(buffer.AsSpan(0, SkeletonWriter.WriteAccept(buffer, id, Three with { Frames = 4 })));
        pair.Host.Accept(id, Three);
        pair.Host.Raw(buffer.AsSpan(0, Fragmenter.Write(buffer, id, 0, new byte[Three.FrameBytes - 4], 0)));
        for (uint f = 0; f < 3; f++)
        {
            pair.Host.Frame(id, f, Three);
        }

        pair.Host.End(id, 3, 0);
        ClientResult result = pair.Finish(Generous);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Ended);
        Assert.Equal(3, result.Complete);
        Assert.Equal(
            [new KeyValuePair<string, long>("frame-size", 1), new KeyValuePair<string, long>("accept-mismatch", 1)],
            result.Rejected
        );
    }

    [Fact]
    public void EndWithoutAcceptStopsHellos()
    {
        using var pair = new ScriptedPair(Three);
        uint id = pair.Host.WaitFor(MessageType.Hello, Generous).Session;
        pair.Host.End(id, 0, 0);
        pair.Host.WaitFor(MessageType.Bye, Generous);
        int hellos = pair.Host.Count(MessageType.Hello);
        ClientResult result = pair.Finish(Generous);

        Assert.True(result.Ended);
        Assert.Equal(0, result.ExitCode);
        // One Hello may already be on its way when the End arrives; the 500 ms Bye window would hold two more.
        Assert.InRange(pair.Host.Count(MessageType.Hello) - hellos, 0, 1);
    }

    [Fact]
    public void KeepalivesAndBye()
    {
        using var pair = new ScriptedPair(Three);
        uint id = pair.Host.WaitFor(MessageType.Hello, Generous).Session;
        pair.Host.Frame(id, 0, Three);
        Thread.Sleep(1800);
        pair.Host.End(id, 1, 0);
        pair.Host.WaitFor(MessageType.Bye, Generous);
        Thread.Sleep(200);
        pair.Host.End(id, 1, 0);
        pair.Host.WaitFor(MessageType.Bye, Generous, nth: 2);
        ClientResult result = pair.Finish(Generous);

        Assert.True(result.Ended);
        Assert.False(result.Accepted);
        List<long> keepalives = pair.Host.Times(MessageType.Keepalive);
        Assert.True(keepalives.Count >= 3, $"{keepalives.Count} keepalives");
        for (int i = 1; i < keepalives.Count; i++)
        {
            Assert.InRange(ScriptedHost.Seconds(keepalives[i - 1], keepalives[i]), 0.4, 0.6);
        }
    }

    [Theory]
    [InlineData(StallRule.HostSilentAfterTenFrames)]
    [InlineData(StallRule.TimeoutOnLongerStream)]
    [InlineData(StallRule.InterruptBeforeAccept)]
    public void StallTimeoutAndInterrupt(StallRule rule)
    {
        var parameters = new StreamParameters(600, 60, 64, 64);
        TimeSpan timeout = rule == StallRule.TimeoutOnLongerStream ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(30);
        using var pair = new ScriptedPair(parameters, timeout);
        uint id = pair.Host.WaitFor(MessageType.Hello, Generous).Session;
        ClientResult result;
        switch (rule)
        {
            case StallRule.HostSilentAfterTenFrames:
            {
                pair.Host.Accept(id, parameters);
                for (uint f = 0; f < 10; f++)
                {
                    pair.Host.Frame(id, f, parameters);
                }

                long last = Stopwatch.GetTimestamp();
                result = pair.Finish(Generous);
                Received bye = pair.Host.WaitFor(MessageType.Bye, Generous);
                Assert.InRange(ScriptedHost.Seconds(last, bye.At), 3.0, 4.0);
                Assert.True(result.Accepted);
                Assert.Equal(10, result.Complete);
                break;
            }

            case StallRule.TimeoutOnLongerStream:
            {
                pair.Host.Accept(id, parameters);
                var feeding = Stopwatch.StartNew();
                for (uint f = 0; !pair.Done && feeding.Elapsed < Generous; f++)
                {
                    pair.Host.Frame(id, f, parameters);
                    Thread.Sleep(50);
                }

                result = pair.Finish(Generous);
                Assert.InRange(feeding.Elapsed.TotalSeconds, 0.9, 2.0);
                break;
            }

            case StallRule.InterruptBeforeAccept:
                Thread.Sleep(300);
                pair.Interrupt();
                result = pair.Finish(Generous);
                Assert.False(result.Accepted);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(rule), rule, null);
        }

        Thread.Sleep(300);
        Assert.Equal(3, result.ExitCode);
        Assert.False(result.Ended);
        Assert.Equal(rule == StallRule.InterruptBeforeAccept ? 0 : 1, pair.Host.Count(MessageType.Bye));
    }

    [Fact]
    public void JsonLine()
    {
        using (var silent = new ScriptedPair(Three))
        {
            silent.Host.WaitFor(MessageType.Hello, Generous);
            silent.Interrupt();
            ClientResult interrupted = silent.Finish(Generous);
            string line = interrupted.ToJson();
            Assert.DoesNotContain('\n', line);
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            Assert.Equal(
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
                ],
                root.EnumerateObject().Select(p => p.Name)
            );
            Assert.Matches("^[0-9a-f]{8}$", root.GetProperty("session").GetString());
            Assert.Equal("10.0.0.1:7000", root.GetProperty("peer").GetString());
            Assert.Equal(3, root.GetProperty("requested").GetInt64());
            Assert.Equal(JsonValueKind.False, root.GetProperty("accepted").ValueKind);
            Assert.Equal(3, root.GetProperty("missing").GetInt64());
            Assert.Equal(0, root.GetProperty("ringDrops").GetInt64());
            Assert.Equal("{}", root.GetProperty("rejected").GetRawText());
            Assert.Equal(JsonValueKind.False, root.GetProperty("ended").ValueKind);
        }

        using var pair = new ScriptedPair(Three);
        uint id = pair.Host.WaitFor(MessageType.Hello, Generous).Session;
        var buffer = new byte[SkeletonLimits.MaxDatagram];
        pair.Host.Accept(id, Three);
        pair.Host.Raw(buffer.AsSpan(0, Fragmenter.Write(buffer, id, 0, new byte[Three.FrameBytes - 4], 0)));
        pair.Host.Frame(id, 0, Three);
        pair.Host.Frame(id, 1, Three, corruptByte: 100);
        pair.Host.Frame(id, 2, Three);
        pair.Host.End(id, 3, 2);
        ClientResult result = pair.Finish(Generous);

        Assert.Equal(1, result.Corrupt);
        Assert.True(result.Ended);
        Assert.Equal(1, result.ExitCode);
        using JsonDocument json = JsonDocument.Parse(result.ToJson());
        Assert.Equal("{\"frame-size\":1}", json.RootElement.GetProperty("rejected").GetRawText());
        Assert.Equal(2, json.RootElement.GetProperty("ringDrops").GetInt64());
        Assert.Equal(JsonValueKind.True, json.RootElement.GetProperty("accepted").ValueKind);
    }
}

internal sealed record Received(MessageType Type, uint Session, long At);

// A client running ClientSession on its own thread against a host scripted from SkeletonWriter.
internal sealed class ScriptedPair : IDisposable
{
    public static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);
    private static readonly IPEndPoint ClientEndpoint = new(IPAddress.Parse("10.0.0.2"), 40000);
    private static readonly IPEndPoint RogueEndpoint = new(IPAddress.Parse("10.0.0.9"), 7000);

    private readonly SimulatedDatagramNetwork _network = new();
    private readonly IDatagramSocket _clientSocket;
    private readonly CancellationTokenSource _interrupt = new();
    private readonly Thread _thread;
    private ClientResult? _result;

    public ScriptedPair(StreamParameters parameters, TimeSpan? timeout = null)
    {
        Host = new ScriptedHost(_network.Open(HostAddress), ClientAddress);
        Rogue = _network.Open(RogueEndpoint);
        _clientSocket = _network.Open(ClientEndpoint);
        var session = new ClientSession(
            _clientSocket,
            HostAddress,
            parameters,
            new VerifyingSink(parameters),
            SystemClock.Instance,
            timeout ?? TimeSpan.FromSeconds(30)
        );
        _thread = new Thread(() => Volatile.Write(ref _result, session.Run(_interrupt.Token))) { IsBackground = true };
        _thread.Start();
    }

    public ScriptedHost Host { get; }

    public IDatagramSocket Rogue { get; }

    public SocketAddress ClientAddress { get; } = ClientEndpoint.Serialize();

    public bool Done => !_thread.IsAlive;

    public void Interrupt() => _interrupt.Cancel();

    public ClientResult Finish(TimeSpan within)
    {
        Assert.True(_thread.Join(within), "the client session did not end");
        return Volatile.Read(ref _result)!;
    }

    public void Dispose()
    {
        _interrupt.Cancel();
        _thread.Join(TimeSpan.FromSeconds(10));
        _interrupt.Dispose();
        _clientSocket.Dispose();
        Rogue.Dispose();
        Host.Dispose();
    }
}

internal sealed class ScriptedHost : IDisposable
{
    private readonly IDatagramSocket _socket;
    private readonly SocketAddress _client;
    private readonly Lock _gate = new();
    private readonly List<Received> _received = [];
    private readonly Thread _receiver;
    private readonly byte[] _buffer = new byte[SkeletonLimits.MaxDatagram];
    private volatile bool _disposed;

    public ScriptedHost(IDatagramSocket socket, SocketAddress client)
    {
        _socket = socket;
        _client = client;
        _receiver = new Thread(Receive) { IsBackground = true };
        _receiver.Start();
    }

    public static double Seconds(long from, long to) => (double)(to - from) / Stopwatch.Frequency;

    public void Raw(ReadOnlySpan<byte> datagram) => _socket.Send(datagram, _client);

    public void Accept(uint id, StreamParameters parameters) =>
        Raw(_buffer.AsSpan(0, SkeletonWriter.WriteAccept(_buffer, id, parameters)));

    public void Busy(uint id, BusyReason reason) => Raw(_buffer.AsSpan(0, SkeletonWriter.WriteBusy(_buffer, id, reason)));

    public void End(uint id, uint framesSent, uint ringDrops) =>
        Raw(_buffer.AsSpan(0, SkeletonWriter.WriteEnd(_buffer, id, framesSent, ringDrops, 0, EndReason.Done)));

    public void Frame(uint id, uint number, StreamParameters parameters, int? corruptByte = null)
    {
        var frame = new byte[parameters.FrameBytes];
        SyntheticPattern.Fill(number, parameters.Width, parameters.Height, frame);
        if (corruptByte is int at)
        {
            frame[at] ^= 0xFF;
        }

        for (int i = 0; i < Fragmenter.Count(frame.Length); i++)
        {
            Raw(_buffer.AsSpan(0, Fragmenter.Write(_buffer, id, number, frame, i)));
        }
    }

    public int Count(MessageType type)
    {
        lock (_gate)
        {
            return _received.Count(r => r.Type == type);
        }
    }

    public List<long> Times(MessageType type)
    {
        lock (_gate)
        {
            return [.. _received.Where(r => r.Type == type).Select(r => r.At)];
        }
    }

    public Received WaitFor(MessageType type, TimeSpan timeout, int nth = 1)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            lock (_gate)
            {
                Received[] found = [.. _received.Where(r => r.Type == type)];
                if (found.Length >= nth)
                {
                    return found[nth - 1];
                }
            }

            if (watch.Elapsed > timeout)
            {
                Assert.Fail($"the host did not receive {type} #{nth}");
            }

            Thread.Sleep(5);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _receiver.Join();
        _socket.Dispose();
    }

    private void Receive()
    {
        var buffer = new byte[SkeletonLimits.MaxDatagram * 2];
        var from = new SocketAddress(_client.Family);
        while (!_disposed)
        {
            if (
                _socket.TryReceive(buffer, from, TimeSpan.FromMilliseconds(20), out int length)
                && SkeletonParser.Parse(buffer.AsSpan(0, length), out SkeletonMessage message) == Rejection.None
            )
            {
                lock (_gate)
                {
                    _received.Add(new Received(message.Type, message.Session, Stopwatch.GetTimestamp()));
                }
            }
        }
    }
}

internal sealed class LockedLog : TextWriter
{
    private readonly Lock _gate = new();
    private readonly StringBuilder _text = new();

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
        lock (_gate)
        {
            _text.Append(value);
        }
    }

    public List<string> Lines()
    {
        lock (_gate)
        {
            return [.. _text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)];
        }
    }
}
