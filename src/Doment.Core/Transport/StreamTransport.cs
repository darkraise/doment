using System.Net;
using System.Net.Sockets;
using Doment.Protocol.Media;

namespace Doment.Core.Transport;

public enum StreamSend
{
    Queued,
    Full,
    Closed,
}

public enum StreamReceive
{
    Record,
    None,
    Closed,
}

public interface IStreamListener : IDisposable
{
    SocketAddress LocalAddress { get; }

    bool TryAccept(out IStreamConnection? connection);

    // Why accepting itself failed since the last call, as when no more files can be opened; Success when it did not.
    // A connection that its peer gave up is not a failure of the listener.
    SocketError TakeFailure();

    TrafficClassStatus SetTrafficClass(int dscp);
}

// One connection carrying sealed records, each behind a u16 length (spec section 8). Send may be called from any
// thread; TryReceive from one thread at a time. Dispose drops the records still queued: a last record is delivered
// only once QueuedBytes is 0.
public interface IStreamConnection : IDisposable
{
    SocketAddress Peer { get; }

    // Bytes in the user-space send buffer, length prefixes included; what the kernel holds is not counted.
    int QueuedBytes { get; }

    // The record enters the send buffer whole or not at all. Reserved records (Control, ProbeReply, Closed) may use
    // the reserved room; the others get Full once only that room is left.
    StreamSend Send(ReadOnlySpan<byte> sealedRecord, bool reserved);

    // The record buffer holds at least 1,200 bytes.
    StreamReceive TryReceive(Span<byte> record, out int length);

    // The send buffer's bound, StreamTransport.StreamBufferBytes of a granted stream: anywhere from
    // StreamTransport.MinimumBufferBytes up. A connection starts with StreamTransport.InitialBufferBytes, so one that
    // never authenticates holds no more.
    void SetBufferBytes(int bytes);

    TrafficClassStatus SetTrafficClass(int dscp);
}

public interface IReadinessWait
{
    // True when something waits to be received or accepted; false at the timeout or when stopped.
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1716",
        Justification = "The parameter names are fixed by the media transport plan's Contracts; C# is the only consumer."
    )]
    bool Wait(TimeSpan timeout, CancellationToken stop);
}

public static class StreamTransport
{
    public const int PrefixBytes = 2;

    // Room only records sent as reserved may use.
    public const int ReservedBytes = 16 * 1024;

    public const int InitialBufferBytes = 2 * ReservedBytes;

    // The reserved room and one record of any kind.
    public const int MinimumBufferBytes = ReservedBytes + PrefixBytes + MediaLimits.MaxDatagram;

    // One key frame at the granted maximum bitrate and one frame interval at that bitrate, as sealed records with
    // their prefixes and no parity, plus the reserved room (spec section 8).
    public static int StreamBufferBytes(StreamParameters granted)
    {
        if (!granted.InBounds)
        {
            throw new ArgumentException("the parameters are out of bounds", nameof(granted));
        }

        long bytesPerSecond = granted.MaxBitrateKbps * 1000L / 8;
        int fps = granted.FramesPerSecond;
        int keyBytes = Packetiser.MaxFrameBytes(bytesPerSecond, fps, 0, errorCorrection: false, keyFrame: true);
        FramePlan key = Packetiser.Plan(keyBytes, 0, errorCorrection: false);
        long frameInterval = (bytesPerSecond + fps - 1) / fps;
        return checked((int)(key.SealedBytes + (long)key.Packets * PrefixBytes + frameInterval + ReservedBytes));
    }
}
