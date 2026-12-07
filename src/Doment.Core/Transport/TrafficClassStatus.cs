using System.Net.Sockets;

namespace Doment.Core.Transport;

public enum TrafficClassStatus
{
    Marked,
    Unsupported,
    Failed,
}

internal static class TrafficClass
{
    // Read back, because a stack may accept the option and keep another value.
    public static TrafficClassStatus Mark(Socket socket, int dscp)
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows ignores the option on the wire.
            return TrafficClassStatus.Unsupported;
        }

        int typeOfService = dscp << 2;
        try
        {
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, typeOfService);
            return socket.GetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService) is int set && set == typeOfService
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
}
