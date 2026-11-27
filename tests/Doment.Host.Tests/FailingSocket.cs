using System.Net;
using System.Net.Sockets;
using Doment.Core.Transport;
using Doment.Protocol.Skeleton;

namespace Doment.Host.Tests;

// Passes everything through to `inner`, except that the nth sent datagram of type `failOn` throws a socket error that
// is not a loss, as UdpDatagramSocket.Send does.
internal sealed class FailingSocket(IDatagramSocket inner, MessageType failOn, int nth) : IDatagramSocket
{
    private int _seen;

    public SocketAddress LocalAddress => inner.LocalAddress;

    public void Send(ReadOnlySpan<byte> datagram, SocketAddress to)
    {
        if (
            SkeletonParser.Parse(datagram, out SkeletonMessage message) == Rejection.None
            && message.Type == failOn
            && Interlocked.Increment(ref _seen) == nth
        )
        {
            throw new SocketException((int)SocketError.Fault);
        }

        inner.Send(datagram, to);
    }

    public bool TryReceive(Span<byte> buffer, SocketAddress from, TimeSpan timeout, out int length) =>
        inner.TryReceive(buffer, from, timeout, out length);

    public void Dispose() => inner.Dispose();
}
