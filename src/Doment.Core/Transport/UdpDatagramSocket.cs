using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Doment.Core.Transport;

public sealed class UdpDatagramSocket : IDatagramSocket
{
    // Poll in slices so that a Dispose from another thread ends a receive: closing the socket does not wake poll().
    private const int SliceMicroseconds = 50_000;

    private readonly Socket _socket;
    private volatile bool _disposed;

    private UdpDatagramSocket(Socket socket) => _socket = socket;

    public SocketAddress LocalAddress => (_socket.LocalEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.Any, 0)).Serialize();

    public static UdpDatagramSocket Open(IPEndPoint? bind)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (bind is not null)
            {
                socket.Bind(bind);
            }
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        return new UdpDatagramSocket(socket);
    }

    public void Send(ReadOnlySpan<byte> datagram, SocketAddress to)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (!_socket.IsBound)
            {
                // An explicit bind, where the stack would bind implicitly, so that LocalAddress names the port.
                _socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            }

            _socket.SendTo(datagram, SocketFlags.None, to);
        }
        catch (ObjectDisposedException) { }
        catch (SocketException e) when (IsLoss(e.SocketErrorCode))
        {
            // UDP is best effort: a datagram the stack cannot send now is a lost datagram.
        }
    }

    public bool TryReceive(Span<byte> buffer, SocketAddress from, TimeSpan timeout, out int length)
    {
        length = 0;
        long deadline = Stopwatch.GetTimestamp() + Timeouts.Ticks(timeout, Stopwatch.Frequency);
        try
        {
            while (!_disposed)
            {
                long remaining = deadline - Stopwatch.GetTimestamp();
                if (remaining <= 0 && !_socket.Poll(0, SelectMode.SelectRead))
                {
                    return false;
                }

                long micros = Math.Clamp(remaining, 0, Stopwatch.Frequency) * 1_000_000 / Stopwatch.Frequency;
                micros = Math.Min(micros, SliceMicroseconds);
                if (!_socket.Poll((int)micros, SelectMode.SelectRead) || _disposed)
                {
                    continue;
                }

                try
                {
                    length = _socket.ReceiveFrom(buffer, SocketFlags.None, from);
                    return true;
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
                {
                    // An ICMP port-unreachable for an earlier send (Windows): no datagram, keep receiving.
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.MessageSize)
                {
                    // A datagram larger than the buffer (Windows; Linux truncates it, and callers pass buffers larger
                    // than the largest valid datagram so the parser rejects a truncated one): drop it, keep receiving.
                }
            }
        }
        catch (ObjectDisposedException) { }

        return false;
    }

    // Read back, because a stack may accept the option and keep another value.
    public TrafficClassStatus SetTrafficClass(int dscp)
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows ignores the option on the wire.
            return TrafficClassStatus.Unsupported;
        }

        int typeOfService = dscp << 2;
        try
        {
            _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, typeOfService);
            return
                _socket.GetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService) is int set && set == typeOfService
                ? TrafficClassStatus.Marked
                : TrafficClassStatus.Failed;
        }
        catch (SocketException)
        {
            return TrafficClassStatus.Failed;
        }
        catch (ObjectDisposedException)
        {
            return TrafficClassStatus.Failed;
        }
    }

    private static bool IsLoss(SocketError error) =>
        error
            is SocketError.NoBufferSpaceAvailable
                or SocketError.WouldBlock
                or SocketError.HostUnreachable
                or SocketError.NetworkUnreachable
                or SocketError.NetworkDown
                or SocketError.ConnectionRefused
                or SocketError.ConnectionReset
                or SocketError.MessageSize
                // A reply goes to the address a datagram came from, which the peer controls (port 0, a broadcast
                // address): the stack's refusal is a lost datagram, not a reason to end the session.
                or SocketError.InvalidArgument
                or SocketError.AccessDenied
                or SocketError.AddressNotAvailable;

    public void Dispose()
    {
        _disposed = true;
        _socket.Dispose();
    }
}
