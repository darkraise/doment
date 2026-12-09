using System.Net;
using Doment.Core.Security;
using Doment.Core.Transport;

namespace Doment.Host;

// One accepted TCP connection: unfinished until its handshake completes, then the carrier of one HostConnection, then
// lingering until what the host queued on it has left.
internal sealed class AcceptedStream(IStreamConnection connection, SocketAddress peer, SocketAddress source, long acceptedAt)
{
    public IStreamConnection Connection { get; } = connection;

    public SocketAddress Peer { get; } = peer;

    // The peer's address without its port.
    public SocketAddress Source { get; } = source;

    public long AcceptedAt { get; } = acceptedAt;

    // The handshake a ClientHello on this connection started.
    public uint HandshakeId { get; set; }

    public byte[]? ClientHello { get; set; }

    public byte[]? HostHello { get; set; }

    public HostHandshake? Handshake { get; set; }

    // Set when the connection's one handshake started; forgetting the handshake does not clear it.
    public bool HandshakeStarted { get; set; }

    // The connection this stream carries once its handshake completed.
    public HostConnection? Host { get; set; }

    // When the host closed its side and began waiting for the send buffer to empty.
    public long? LingeringSince { get; set; }

    public bool Unfinished => Host is null && LingeringSince is null;

    public void ForgetHandshake()
    {
        Handshake?.Dispose();
        Handshake = null;
        ClientHello = null;
        HostHello = null;
    }
}

// The accepted TCP connections and the limits on those without a completed handshake (spec section 8): 64 in all, 4
// per source address without its port, each closed 5 s after accept. UDP's pending handshakes are counted elsewhere.
// Handshake starts over TCP have a rate of their own, so a flood on one transport leaves the other its starts. An
// unfinished connection that ends sooner keeps counting against its source until 5 s after its accept: a source that
// connects, sends a ClientHello and closes would otherwise take every start.
internal sealed class StreamAdmission(long frequency, long now)
{
    public const int MaxUnfinished = 64;
    public const int MaxUnfinishedPerSource = 4;
    public const int HandshakeSeconds = 5;

    // A closed connection's queued records get this long to leave before the connection is dropped.
    public const int LingerSeconds = 5;

    private readonly List<AcceptedStream> _streams = [];

    // How many ended connections are remembered; past it the oldest is forgotten, which frees its source early.
    private const int MaxHeld = 1024;

    // The sources of unfinished connections that ended before their 5 s, oldest first.
    private readonly List<(SocketAddress Source, long AcceptedAt)> _held = [];
    private readonly HandshakeStartBucket _starts = new(frequency, now);

    public IReadOnlyList<AcceptedStream> Streams => _streams;

    // Null when a limit is reached: the caller closes the connection.
    public AcceptedStream? Admit(IStreamConnection connection, long now)
    {
        SocketAddress peer = connection.Peer;
        SocketAddress source = WithoutPort(peer);
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            if (now - _held[i].AcceptedAt >= HandshakeSeconds * frequency)
            {
                _held.RemoveAt(i);
            }
        }

        int unfinished = 0;
        int fromSource = 0;
        foreach ((SocketAddress held, _) in _held)
        {
            fromSource += held.Equals(source) ? 1 : 0;
        }

        foreach (AcceptedStream stream in _streams)
        {
            if (stream.Unfinished)
            {
                unfinished++;
                fromSource += stream.Source.Equals(source) ? 1 : 0;
            }
        }

        if (unfinished >= MaxUnfinished || fromSource >= MaxUnfinishedPerSource)
        {
            return null;
        }

        var admitted = new AcceptedStream(connection, peer, source, now);
        _streams.Add(admitted);
        return admitted;
    }

    public void Remove(AcceptedStream stream, long now)
    {
        if (stream.Unfinished && now - stream.AcceptedAt < HandshakeSeconds * frequency)
        {
            if (_held.Count == MaxHeld)
            {
                _held.RemoveAt(0);
            }

            _held.Add((stream.Source, stream.AcceptedAt));
        }

        _streams.Remove(stream);
    }

    public bool TakeStart(long now) => _starts.Take(now);

    public bool HandshakeExpired(AcceptedStream stream, long now) =>
        stream.Unfinished && now - stream.AcceptedAt >= HandshakeSeconds * frequency;

    public bool LingerOver(AcceptedStream stream, long now) =>
        stream.LingeringSince is { } since && (stream.Connection.QueuedBytes == 0 || now - since >= LingerSeconds * frequency);

    // Bytes 2 and 3 of an IPv4 or IPv6 socket address hold the port.
    private static SocketAddress WithoutPort(SocketAddress peer)
    {
        SocketAddress source = HostEndpoint.Copy(peer);
        if (source.Size >= 4)
        {
            source[2] = 0;
            source[3] = 0;
        }

        return source;
    }
}
