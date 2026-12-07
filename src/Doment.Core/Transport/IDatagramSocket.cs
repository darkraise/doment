using System.Net;

namespace Doment.Core.Transport;

public interface IDatagramSocket : IDisposable
{
    SocketAddress LocalAddress { get; }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1716",
        Justification = "The parameter names are fixed by the walking skeleton plan's Contracts; C# is the only consumer."
    )]
    void Send(ReadOnlySpan<byte> datagram, SocketAddress to);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1716",
        Justification = "The parameter names are fixed by the walking skeleton plan's Contracts; C# is the only consumer."
    )]
    bool TryReceive(Span<byte> buffer, SocketAddress from, TimeSpan timeout, out int length);

    TrafficClassStatus SetTrafficClass(int dscp) => TrafficClassStatus.Unsupported;
}
