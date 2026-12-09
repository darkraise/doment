using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;

namespace Doment.Host;

// A sealed connection. The endpoint's receive thread uses every member; the sender thread of the connection's session
// seals with its own sealer made from SendDirection. The connection's one send history is the one inside its media
// session's transport: once that session exists, every datagram sealed here is posted to it.
public sealed class HostConnection : IDisposable
{
    private readonly SessionKeys? _keys;
    private readonly RecordSealer? _sealer;
    private readonly IDatagramSocket? _socket;
    private readonly IStreamConnection? _stream;
    private readonly byte[] _sealed = [];
    private ControlStream? _control;

    public HostConnection(DeviceId device)
    {
        Device = device;
        PeerText = "-";
    }

    internal HostConnection(
        SessionKeys keys,
        SocketAddress peer,
        IDatagramSocket socket,
        long now,
        IStreamConnection? stream = null
    )
    {
        _stream = stream;
        _keys = keys;
        _sealer = keys.Send.NewSealer();
        _socket = socket;
        _sealed = new byte[SecureLimits.MaxDatagram];
        Device = keys.Peer;
        Id = keys.ConnectionId;
        Peer = peer;
        PeerText = HostSession.Format(peer);
        LastHeard = now;
    }

    public DeviceId Device { get; }

    public uint Id { get; }

    internal SocketAddress? Peer { get; }

    internal string PeerText { get; }

    internal RecordDirection SendDirection => Keys.Send;

    // The TCP connection that carries this connection's records; null over UDP.
    internal IStreamConnection? Stream => _stream;

    // The last opened datagram from the client, for the idle rule of a connection without a session.
    internal long LastHeard { get; set; }

    internal long Opened { get; set; }

    internal long FailedOpen { get; set; }

    internal long Replayed { get; set; }

    internal long WrongPeer { get; set; }

    internal long Denied { get; set; }

    // The connection's media-format session, while it has one.
    internal HostSession? Media { get; set; }

    // The connection's control stream once a Control datagram has arrived or a record was enqueued.
    internal ControlStream? Control => _control;

    private SessionKeys Keys => _keys ?? throw new InvalidOperationException("the connection has no session keys");

    internal OpenStatus Open(ReadOnlySpan<byte> datagram, Span<byte> plaintext, out int length) =>
        Keys.Receive.Open(datagram, plaintext, out length);

    internal static ulong PacketNumber(ReadOnlySpan<byte> sealedDatagram) =>
        BinaryPrimitives.ReadUInt64BigEndian(sealedDatagram[(SecureLimits.SealedHeaderBytes - sizeof(ulong))..]);

    // One reliable ordered stream of control records per connection, called on the receive thread only.
    internal ControlStream OpenControl(long frequency) => _control ??= new ControlStream(frequency);

    // Seals with the receive thread's sealer: only the receive thread calls it. Over TCP everything this thread sends
    // (Control, ProbeReply, Closed, Denied) may use the send buffer's reserved room.
    internal void Send(ReadOnlySpan<byte> plaintext)
    {
        Debug.Assert(plaintext.Length <= MediaLimits.MaxPlaintext, "a sealed plaintext is at most 1,168 bytes");
        int length = _sealer!.Seal(Id, plaintext, _sealed);
        if (_stream is null)
        {
            _socket!.Send(_sealed.AsSpan(0, length), Peer!);
        }
        else if (_stream.Send(_sealed.AsSpan(0, length), reserved: true) != StreamSend.Queued)
        {
            // Not sent: in the send history its packet number would read as a loss no Feedback can clear.
            return;
        }

        Media?.Sent(PacketNumber(_sealed), length);
    }

    public void Dispose()
    {
        _sealer?.Dispose();
        _keys?.Dispose();
    }
}
