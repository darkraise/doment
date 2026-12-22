using System.Net;
using Doment.Core.Seams;
using Doment.Core.TestStream;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Media;

namespace Doment.Client;

// Auto sends the UDP ClientHello first and opens TCP when no HostHello came within 500 ms (media transport spec
// section 8).
public enum ClientTransportChoice
{
    Udp,
    Tcp,
    Auto,
}

// A session in the media format. Run plays it on a MediaClient, which holds the session's logic.
public sealed class ClientSession(
    IDatagramSocket socket,
    IPEndPoint host,
    StreamParameters requested,
    IFrameSink sink,
    Func<IVideoDecoder> decoders,
    Func<IFramePresenter> presenters,
    PresentOptions present,
    IMonotonicClock clock,
    TimeSpan timeout,
    ClientSecurity security
)
{
    private readonly ClientSecurity _security = security ?? throw new ArgumentNullException(nameof(security));
    private readonly MediaPath _media = new(requested, sink, decoders, presenters, present, clock);
    private MediaClient? _mediaClient;

    // The sink `connect` verifies frames with.
    public static VerifyingSink ConnectSink() => new(SinkChecks.All);

    // The transport of a session in the media format. Tcp and Auto need OpenTcp.
    public ClientTransportChoice Transport { get; init; }

    // Opens the TCP connection to the host, or null when it cannot be opened. The session closes what it opened. The
    // call blocks the handshake over UDP, which the host gives 5 s: it must return within about 4 s.
    public Func<CancellationToken, IStreamConnection?>? OpenTcp { get; init; }

    // The wait of a session over TCP for a record or a datagram. Null: one over the operating system's sockets.
    public IReadinessWait? Readiness { get; init; }

    // Gets the session's `session <id> transport udp|tcp` line, its `dscp` line and the sink's `sink refused frame` line.
    // Null: none is written.
    public TextWriter? Log { get; init; }

    // Read after Run returns.
    public FrameTimeline Timeline => _media.Timeline;

    public long? MainSteadyAllocatedBytes => Volatile.Read(ref _mediaClient)?.MainSteadyAllocatedBytes;

    public long? PresentSteadyAllocatedBytes => _media.PresentSteadyAllocatedBytes;

    public long? ReceiveSteadyAllocatedBytes => Volatile.Read(ref _mediaClient)?.ReceiveSteadyAllocatedBytes;

    // Read after Run returns: HostHellos that did not open or came after the accepted one.
    public long HostHellosDropped => _mediaClient?.HostHellosDropped ?? 0;

    // Read after Run returns: datagrams after the handshake that did not open, were replayed or were not Sealed, and
    // opened ones whose message a host does not send or the client ignores, such as a Denied for a channel other than
    // video.
    public long SealedDropped => _mediaClient?.SealedDropped ?? 0;

    // The socket stays open: it belongs to the caller.
    public ClientResult Run(CancellationToken interrupt)
    {
        var client = new MediaClient(socket, host, requested, _media, present, clock, timeout, _security)
        {
            Transport = Transport,
            OpenTcp = OpenTcp,
            Readiness = Readiness,
            Log = Log,
        };
        Volatile.Write(ref _mediaClient, client);
        return client.Run(interrupt);
    }
}
