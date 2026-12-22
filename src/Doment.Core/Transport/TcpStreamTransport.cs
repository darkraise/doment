using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Doment.Protocol.Media;

namespace Doment.Core.Transport;

public sealed class TcpStreamListener : IStreamListener
{
    private const int Backlog = 64;
    private const int RestMilliseconds = 100;

    private readonly Socket _socket;
    private SocketError _failure;
    private long _restUntil = long.MinValue;
    private volatile bool _disposed;

    private TcpStreamListener(Socket socket) => _socket = socket;

    internal Socket Socket => _socket;

    internal bool Disposed => _disposed;

    // After a failed accept the connection still waits, so the socket stays readable and a wait on it would return at
    // once. The listener is left alone for a moment instead, and the receive thread goes on with everything else.
    internal bool Resting => Stopwatch.GetTimestamp() < _restUntil;

    public SocketAddress LocalAddress => (_socket.LocalEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.Any, 0)).Serialize();

    public static TcpStreamListener Open(IPEndPoint bind)
    {
        ArgumentNullException.ThrowIfNull(bind);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                // A restarted host binds its port while old connections linger. On Windows the option would let
                // another process take the port.
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            }

            socket.Bind(bind);
            socket.Listen(Backlog);
            socket.Blocking = false;
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        return new TcpStreamListener(socket);
    }

    public bool TryAccept(out IStreamConnection? connection)
    {
        connection = null;
        if (_disposed || Resting)
        {
            return false;
        }

        Socket? accepted = null;
        try
        {
            if (!_socket.Poll(0, SelectMode.SelectRead))
            {
                return false;
            }

            try
            {
                accepted = _socket.Accept();
            }
            catch (SocketException e) when (IsListenerFault(e.SocketErrorCode))
            {
                _failure = e.SocketErrorCode;
                _restUntil = Stopwatch.GetTimestamp() + (RestMilliseconds * Stopwatch.Frequency / 1000);
                return false;
            }

            if (accepted.RemoteEndPoint is IPEndPoint peer)
            {
                connection = new TcpStreamConnection(accepted, peer.Serialize());
                return true;
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // The peer left between the poll and the accept, or while the socket's options were set.
        }

        accepted?.Dispose();
        return false;
    }

    public SocketError TakeFailure()
    {
        SocketError failure = _failure;
        _failure = SocketError.Success;
        return failure;
    }

    public TrafficClassStatus SetTrafficClass(int dscp) => TrafficClass.Mark(_socket, dscp);

    public void Dispose()
    {
        _disposed = true;
        _socket.Dispose();
    }

    // The others come from the peer or its network, or from a call to make again: accept(2) names the network errors
    // Linux passes on from the new connection.
    private static bool IsListenerFault(SocketError error) =>
        error
            is not (
                SocketError.WouldBlock
                or SocketError.ConnectionAborted
                or SocketError.Interrupted
                or SocketError.NetworkDown
                or SocketError.ProtocolOption
                or SocketError.HostDown
                or SocketError.HostUnreachable
                or SocketError.OperationNotSupported
                or SocketError.NetworkUnreachable
            );
}

public sealed class TcpStreamConnection : IStreamConnection
{
    private const int KernelSendBufferBytes = 64 * 1024;
    private const int NotSentLowWaterBytes = 16 * 1024;
    private const int ReceiveBytes = 16 * 1024;
    private const int RecordBytes = StreamTransport.PrefixBytes + MediaLimits.MaxDatagram;

    private readonly Socket _socket;

    // A monitor, not a Lock: a Lock's first contended entry allocates its wait event on the waiting thread, which may
    // be in its steady state by then.
    private readonly object _sendGate = new();
    private readonly byte[] _received = new byte[ReceiveBytes];

    // TryReceive takes every whole record before it reads again, so less than one record is held when a read is
    // pushed and the framer always has room for it.
    private readonly LengthPrefixFramer _framer = new(RecordBytes + ReceiveBytes);
    private byte[] _ring = new byte[StreamTransport.InitialBufferBytes];
    private int _bound = StreamTransport.InitialBufferBytes;
    private int _head;
    private int _queued;
    private volatile bool _closed;

    internal TcpStreamConnection(Socket socket, SocketAddress peer)
    {
        _socket = socket;
        Peer = peer;
        socket.Blocking = false;
        socket.NoDelay = true;
        socket.SendBufferSize = KernelSendBufferBytes;
        if (OperatingSystem.IsLinux())
        {
            try
            {
                // TCP_NOTSENT_LOWAT: bytes the kernel has not sent yet stay in the user-space buffer, where frames
                // can still be skipped.
                socket.SetRawSocketOption(6, 25, BitConverter.GetBytes(NotSentLowWaterBytes));
            }
            catch (SocketException) { }
        }
    }

    internal Socket Socket => _socket;

    internal bool Closed => _closed;

    public SocketAddress Peer { get; }

    public int QueuedBytes => Volatile.Read(ref _queued);

    // Null when the host does not answer in time, refuses, or the wait is stopped.
    public static TcpStreamConnection? Connect(IPEndPoint host, TimeSpan timeout, CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(host);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            // Waited on here: the caller is a thread of its own, and a connection is opened once per session.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(timeout);
            socket.ConnectAsync(host, limit.Token).AsTask().GetAwaiter().GetResult();
            return new TcpStreamConnection(socket, host.Serialize());
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            socket.Dispose();
            return null;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public StreamSend Send(ReadOnlySpan<byte> sealedRecord, bool reserved)
    {
        if (sealedRecord.Length is < 1 or > MediaLimits.MaxDatagram)
        {
            throw new ArgumentException("a record is 1 to 1,200 bytes", nameof(sealedRecord));
        }

        int whole = StreamTransport.PrefixBytes + sealedRecord.Length;
        lock (_sendGate)
        {
            if (_closed)
            {
                return StreamSend.Closed;
            }

            int limit = reserved ? _bound : _bound - StreamTransport.ReservedBytes;
            if (_queued + whole > limit && !FlushLocked())
            {
                return StreamSend.Closed;
            }

            if (_queued + whole > limit)
            {
                return StreamSend.Full;
            }

            Span<byte> prefix = stackalloc byte[StreamTransport.PrefixBytes];
            LengthPrefixFramer.WritePrefix(prefix, sealedRecord.Length);
            Append(prefix);
            Append(sealedRecord);
            return FlushLocked() ? StreamSend.Queued : StreamSend.Closed;
        }
    }

    public StreamReceive TryReceive(Span<byte> record, out int length)
    {
        length = 0;
        while (!_closed)
        {
            if (_framer.TryTake(record, out length))
            {
                return StreamReceive.Record;
            }

            int read;
            SocketError error;
            try
            {
                read = _socket.Receive(_received, SocketFlags.None, out error);
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            if (error == SocketError.WouldBlock)
            {
                return StreamReceive.None;
            }

            // An end of stream, a socket error, or a prefix of 0 or above 1,200 (spec section 12).
            if (
                error != SocketError.Success
                || read == 0
                || _framer.Push(_received.AsSpan(0, read), out _) == FramerStatus.Malformed
            )
            {
                break;
            }
        }

        Close();
        return StreamReceive.Closed;
    }

    public void SetBufferBytes(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bytes, StreamTransport.MinimumBufferBytes);
        lock (_sendGate)
        {
            if (bytes > _ring.Length)
            {
                var ring = new byte[bytes];
                int first = Math.Min(_queued, _ring.Length - _head);
                _ring.AsSpan(_head, first).CopyTo(ring);
                _ring.AsSpan(0, _queued - first).CopyTo(ring.AsSpan(first));
                _ring = ring;
                _head = 0;
            }

            _bound = bytes;
        }
    }

    public TrafficClassStatus SetTrafficClass(int dscp) => TrafficClass.Mark(_socket, dscp);

    public void Dispose() => Close();

    // Sends what the kernel takes now; the readiness wait calls it when the socket turns writable.
    internal void Flush()
    {
        lock (_sendGate)
        {
            if (!_closed)
            {
                FlushLocked();
            }
        }
    }

    private void Append(ReadOnlySpan<byte> bytes)
    {
        int tail = (_head + _queued) % _ring.Length;
        int first = Math.Min(bytes.Length, _ring.Length - tail);
        bytes[..first].CopyTo(_ring.AsSpan(tail));
        bytes[first..].CopyTo(_ring);
        Volatile.Write(ref _queued, _queued + bytes.Length);
    }

    // False when the connection failed and was closed.
    private bool FlushLocked()
    {
        while (_queued > 0)
        {
            int run = Math.Min(_queued, _ring.Length - _head);
            int sent;
            SocketError error;
            try
            {
                sent = _socket.Send(_ring.AsSpan(_head, run), SocketFlags.None, out error);
            }
            catch (ObjectDisposedException)
            {
                Close();
                return false;
            }

            if (error == SocketError.WouldBlock)
            {
                return true;
            }

            if (error != SocketError.Success)
            {
                Close();
                return false;
            }

            _head = (_head + sent) % _ring.Length;
            Volatile.Write(ref _queued, _queued - sent);
            if (sent < run)
            {
                return true;
            }
        }

        _head = 0;
        return true;
    }

    private void Close()
    {
        _closed = true;
        _socket.Dispose();
    }
}

// One wait over the UDP socket, the listener and every connection (spec section 8). The lists are kept between
// calls. A connection that is closed but still listed ends the wait at once with true: its end is there to be
// received. A closed UDP socket ends it with false.
public sealed class SocketReadiness : IReadinessWait
{
    // A wait cannot be woken by the token, so a stop is seen at the end of a slice.
    private const long SliceMicroseconds = 50_000;

    private readonly UdpDatagramSocket _udp;
    private readonly TcpStreamListener? _listener;
    private readonly Func<IReadOnlyList<IStreamConnection>> _connections;
    private readonly List<Socket> _read = [];
    private readonly List<Socket> _write = [];

    public SocketReadiness(IDatagramSocket udp, IStreamListener? listener, Func<IReadOnlyList<IStreamConnection>> connections)
    {
        ArgumentNullException.ThrowIfNull(connections);
        _udp = udp as UdpDatagramSocket ?? throw new ArgumentException("not an operating-system socket", nameof(udp));
        _listener = listener is null
            ? null
            : listener as TcpStreamListener ?? throw new ArgumentException("not an operating-system socket", nameof(listener));
        _connections = connections;
    }

    public bool Wait(TimeSpan timeout, CancellationToken stop)
    {
        long deadline = Stopwatch.GetTimestamp() + Timeouts.Ticks(timeout, Stopwatch.Frequency);
        while (!stop.IsCancellationRequested)
        {
            if (_udp.Disposed)
            {
                return false;
            }

            IReadOnlyList<IStreamConnection> connections = _connections();
            _read.Clear();
            _write.Clear();
            _read.Add(_udp.Socket);
            if (_listener is { Disposed: false, Resting: false })
            {
                _read.Add(_listener.Socket);
            }

            for (int i = 0; i < connections.Count; i++)
            {
                var connection = (TcpStreamConnection)connections[i];
                if (connection.Closed)
                {
                    return true;
                }

                _read.Add(connection.Socket);
                if (connection.QueuedBytes > 0)
                {
                    _write.Add(connection.Socket);
                }
            }

            long remaining = Math.Max(0, deadline - Stopwatch.GetTimestamp());
            long micros = Math.Min(remaining * 1_000_000 / Stopwatch.Frequency, SliceMicroseconds);
            bool writable = _write.Count > 0;
            try
            {
                Socket.Select(_read, writable ? _write : null, null, (int)micros);
            }
            catch (ObjectDisposedException)
            {
                // Another thread closed a socket: the checks above find which.
                continue;
            }

            if (writable && _write.Count > 0)
            {
                for (int i = 0; i < connections.Count; i++)
                {
                    var connection = (TcpStreamConnection)connections[i];
                    if (connection.QueuedBytes > 0)
                    {
                        connection.Flush();
                    }
                }
            }

            if (_read.Count > 0)
            {
                // A socket closed during the wait reads as ready.
                return !_udp.Disposed;
            }

            if (remaining == 0)
            {
                return false;
            }
        }

        return false;
    }
}
