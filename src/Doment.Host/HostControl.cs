using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Doment.Core.Security;
using Doment.Protocol.Control;

namespace Doment.Host;

public enum ControlStart
{
    Listening,
    PathTooLong,
    Failed,
}

// The agent's local control socket (spec section 10). One accept thread and one thread per connection; requests go to
// HostRequests, whose replies and observer calls arrive on the endpoint's receive thread and only queue frames here, so
// a control client that stops reading never holds up the receive thread.
public sealed class HostControl(
    string socketPath,
    HostRequests requests,
    Func<Socket, bool> admit,
    Action<string> restrictSocketFile,
    TextWriter log
) : IDisposable
{
    public const int MaxPathBytes = 107;
    private const int MaxConnections = 4;
    private const int TickMicroseconds = 20_000;
    private const int MaxTextBytes = 1000;
    private static readonly TimeSpan JoinWithin = TimeSpan.FromSeconds(2);

    private readonly HostRequests _requests = requests;
    private readonly TextWriter _log = log;
    private readonly Lock _gate = new();
    private readonly List<Connection> _connections = [];
    private readonly LineLimit _acceptFailures = new(Stopwatch.Frequency);
    private Socket? _listener;
    private Thread? _acceptThread;
    private volatile bool _stopping;

    public string? FailureDetail { get; private set; }

    public ControlStart Start()
    {
        if (Encoding.UTF8.GetByteCount(socketPath) > MaxPathBytes)
        {
            return ControlStart.PathTooLong;
        }

        var endPoint = new UnixDomainSocketEndPoint(socketPath);
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            if (!RemoveStale(endPoint))
            {
                listener.Dispose();
                return ControlStart.Failed;
            }

            listener.Bind(endPoint);
            if (!Restrict())
            {
                listener.Dispose();
                return ControlStart.Failed;
            }

            listener.Listen(MaxConnections);
        }
        catch (Exception e) when (e is SocketException or IOException or UnauthorizedAccessException)
        {
            listener.Dispose();
            FailureDetail = e.Message;
            return ControlStart.Failed;
        }

        _listener = listener;
        _acceptThread = new Thread(Accept) { IsBackground = true, Name = "doment-control-accept" };
        _acceptThread.Start();
        return ControlStart.Listening;
    }

    public void Dispose()
    {
        Connection[] open;
        lock (_gate)
        {
            _stopping = true;
            open = [.. _connections];
        }

        _listener?.Dispose();
        foreach (Connection connection in open)
        {
            connection.Socket.Dispose();
        }

        var watch = Stopwatch.StartNew();
        _acceptThread?.Join(Remaining(watch));
        foreach (Connection connection in open)
        {
            connection.Thread.Join(Remaining(watch));
        }
    }

    private static TimeSpan Remaining(Stopwatch watch)
    {
        TimeSpan left = JoinWithin - watch.Elapsed;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    // A control.sock nobody listens on is left over from an earlier run; one that answers belongs to a live agent.
    private bool RemoveStale(UnixDomainSocketEndPoint endPoint)
    {
        if (!File.Exists(socketPath))
        {
            return true;
        }

        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            probe.Connect(endPoint);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused)
        {
            File.Delete(socketPath);
            return true;
        }
        catch (SocketException e)
        {
            FailureDetail = $"cannot tell whether an agent is listening on it: {e.SocketErrorCode}";
            return false;
        }

        FailureDetail = "another agent is listening on it";
        return false;
    }

#pragma warning disable CA1031 // The contract maps any failure of the caller's delegate to Failed with its message.
    private bool Restrict()
    {
        try
        {
            restrictSocketFile(socketPath);
            return true;
        }
        catch (Exception e)
        {
            FailureDetail = e.Message;
            return false;
        }
    }
#pragma warning restore CA1031

    private void Accept()
    {
        Socket listener = _listener!;
        while (!_stopping)
        {
            Socket accepted;
            try
            {
                if (!listener.Poll(TickMicroseconds, SelectMode.SelectRead))
                {
                    continue;
                }

                accepted = listener.Accept();
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException e)
            {
                if (_stopping)
                {
                    return;
                }

                if (_acceptFailures.Take(Stopwatch.GetTimestamp(), out long heldBack))
                {
                    _log.WriteLine($"control accept failed {e.SocketErrorCode}{LineLimit.Suffix(heldBack)}");
                }

                Thread.Sleep(TickMicroseconds / 1000);
                continue;
            }

            Admit(accepted);
        }
    }

#pragma warning disable CA1031 // Any failure to take one connection costs that connection, never the agent.
    private void Admit(Socket accepted)
    {
        try
        {
            if (!admit(accepted))
            {
                accepted.Dispose();
                _log.WriteLine("control connection refused");
                return;
            }

            lock (_gate)
            {
                if (!_stopping && _connections.Count < MaxConnections)
                {
                    var connection = new Connection(this, accepted);
                    // Listed only once it runs: Dispose joins every listed thread. One that ends at once waits for
                    // the lock before it takes itself off the list.
                    connection.Thread.Start();
                    _connections.Add(connection);
                    return;
                }
            }

            accepted.Dispose();
            _log.WriteLine($"control connection refused limit {MaxConnections}");
        }
        catch (Exception e)
        {
            accepted.Dispose();
            _log.WriteLine($"control connection failed {e.GetType().Name}");
        }
    }
#pragma warning restore CA1031

    private void Closed(Connection connection)
    {
        lock (_gate)
        {
            _connections.Remove(connection);
        }
    }

    // Cuts a text field on a character boundary so that every frame stays within 4,096 bytes.
    private static byte[] Text(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= MaxTextBytes)
        {
            return bytes;
        }

        int cut = MaxTextBytes;
        while ((bytes[cut] & 0xC0) == 0x80)
        {
            cut--;
        }

        return bytes[..cut];
    }

    private sealed class Connection : IPairingObserver
    {
        private readonly HostControl _owner;
        private readonly ConcurrentQueue<byte[]> _outgoing = new();
        private readonly byte[] _in = new byte[ControlLimits.MaxFrameBytes];
        private int _filled;

        public Connection(HostControl owner, Socket socket)
        {
            _owner = owner;
            Socket = socket;
            Thread = new Thread(Run) { IsBackground = true, Name = "doment-control" };
        }

        public Socket Socket { get; }

        public Thread Thread { get; }

        public void Waiting(int seconds) =>
            Queue(f => ControlWriter.WritePairingWaiting(f, (ushort)Math.Clamp(seconds, 0, ushort.MaxValue)));

        public void Request(PairedPeer peer, int code) =>
            Queue(f => ControlWriter.WritePairingRequest(f, Encoding.ASCII.GetBytes(peer.Id.Full), (uint)code, Text(peer.Name)));

        public void Result(PairingOutcome outcome, string? path, string? cause) =>
            Queue(f => ControlWriter.WritePairingResult(f, outcome, Text(path), Text(cause)));

        private void Devices(IReadOnlyList<PairedEntry> entries)
        {
            foreach (PairedEntry entry in entries)
            {
                Queue(f =>
                    ControlWriter.WriteDevice(
                        f,
                        Encoding.ASCII.GetBytes(entry.Id.Full),
                        entry.PairedAt.ToUnixTimeSeconds(),
                        Text(entry.Name)
                    )
                );
            }

            Queue(f => ControlWriter.WriteDeviceListEnd(f));
        }

        private void Revoked(RevokeReply reply) =>
            Queue(f =>
                ControlWriter.WriteRevokeResult(
                    f,
                    reply.Outcome,
                    (ushort)Math.Clamp(reply.Sessions, 0, ushort.MaxValue),
                    reply.Device is { } device ? Encoding.ASCII.GetBytes(device.Id.Full) : [],
                    Text(reply.Device?.Name),
                    Text(reply.Path),
                    Text(reply.Cause)
                )
            );

        private void Queue(Func<byte[], int> write)
        {
            var frame = new byte[ControlLimits.MaxFrameBytes];
            int length = write(frame);
            _outgoing.Enqueue(frame[..length]);
        }

        private void Run()
        {
            try
            {
                while (!_owner._stopping)
                {
                    Flush();
                    if (!Socket.Poll(TickMicroseconds, SelectMode.SelectRead))
                    {
                        continue;
                    }

                    int read = Socket.Receive(_in.AsSpan(_filled));
                    if (read == 0)
                    {
                        break;
                    }

                    _filled += read;
                    if (Drain() is { } rejection)
                    {
                        _owner._log.WriteLine($"control connection closed {rejection.Identifier()}");
                        break;
                    }
                }
            }
            catch (SocketException e)
            {
                _owner._log.WriteLine($"control connection closed {e.SocketErrorCode}");
            }
            catch (ObjectDisposedException) { }
            finally
            {
                Socket.Dispose();
                _owner._requests.ClosePairing(this);
                _owner.Closed(this);
            }
        }

        private void Flush()
        {
            while (_outgoing.TryDequeue(out byte[]? frame))
            {
                Socket.Send(frame);
            }
        }

        // Handles every whole frame received; returns the rejection of the first malformed one.
        private ControlRejection? Drain()
        {
            int at = 0;
            while (_filled - at >= ControlLimits.PrefixBytes)
            {
                int length = ControlParser.FrameLength(_in.AsSpan(at));
                if (length < 0)
                {
                    return ControlRejection.Length;
                }

                int total = ControlLimits.PrefixBytes + length;
                if (_filled - at < total)
                {
                    break;
                }

                ControlRejection rejection = ControlParser.Parse(_in.AsSpan(at, total), out ControlMessage message);
                if (rejection != ControlRejection.None)
                {
                    return rejection;
                }

                if (Handle(message) is { } refused)
                {
                    return refused;
                }

                at += total;
            }

            _in.AsSpan(at, _filled - at).CopyTo(_in);
            _filled -= at;
            return null;
        }

        // Spec section 5: a pairing window is 10 to 600 seconds, whoever asks for it.
        private ControlRejection? Handle(in ControlMessage message)
        {
            switch (message.Type)
            {
                case ControlType.OpenPairing:
                    if (message.Seconds is < 10 or > 600)
                    {
                        return ControlRejection.Body;
                    }

                    _owner._requests.OpenPairing(TimeSpan.FromSeconds(message.Seconds), this);
                    return null;
                case ControlType.PairingAnswer:
                    _owner._requests.AnswerPairing(this, message.Accept);
                    return null;
                case ControlType.ListDevices:
                    _owner._requests.ListDevices(Devices);
                    return null;
                case ControlType.Revoke:
                    _owner._requests.Revoke(Encoding.UTF8.GetString(message.Text), Revoked);
                    return null;
                default:
                    return ControlRejection.Type;
            }
        }
    }
}
