#if DOMENT_SIMULATION
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Doment.Core;
using Doment.Core.Transport;
using Doment.Host;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Agent;

internal static class ListenCommand
{
    public const string Usage = "usage: doment-agent [--version | --help] | listen --port <n> [--bind <ipv4>]\n";

    // arguments: everything after "listen".
    public static int Run(ReadOnlySpan<string> arguments, TextWriter stderr)
    {
        if (!TryParse(arguments, out IPEndPoint? bind))
        {
            stderr.Write(Usage);
            return 2;
        }

        UdpDatagramSocket socket;
        try
        {
            socket = UdpDatagramSocket.Open(bind);
        }
        catch (SocketException e)
        {
            stderr.Write(string.Create(CultureInfo.InvariantCulture, $"bind {bind} failed: {e.SocketErrorCode} ({e.Message})\n"));
            return 1;
        }

        var bound = (IPEndPoint)bind.Create(socket.LocalAddress);
        using var stop = new CancellationTokenSource();
        // Registered before the listening line, so that a signal sent once the line is seen is always handled.
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Cancel);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Cancel);
        stderr.Write(string.Create(CultureInfo.InvariantCulture, $"listening {bound.Address}:{bound.Port}\n"));
        new HostEndpoint(socket, NewLink, SystemClock.Instance, stderr).Run(stop.Token);
        return 0;

        void Cancel(PosixSignalContext context)
        {
            context.Cancel = true;
            stop.Cancel();
        }
    }

    private static InProcessWorkerLink NewLink()
    {
        var screen = new SimulatedScreen(SystemClock.Instance);
        return new InProcessWorkerLink(
            () => new SimulatedCapture(screen),
            () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
            screen.Clock
        );
    }

    private static bool TryParse(ReadOnlySpan<string> arguments, [NotNullWhen(true)] out IPEndPoint? bind)
    {
        bind = null;
        int? port = null;
        IPAddress? address = null;
        for (int i = 0; i < arguments.Length; i += 2)
        {
            if (i + 1 >= arguments.Length)
            {
                return false;
            }

            switch (arguments[i])
            {
                case "--port" when port is null && TryParsePort(arguments[i + 1], out int value):
                    port = value;
                    break;

                case "--bind" when address is null && TryParseIPv4(arguments[i + 1], out IPAddress? value):
                    address = value;
                    break;

                default:
                    return false;
            }
        }

        if (port is null)
        {
            return false;
        }

        bind = new IPEndPoint(address ?? IPAddress.Any, port.Value);
        return true;
    }

    private static bool TryParsePort(string text, out int port) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port <= IPEndPoint.MaxPort;

    // Dotted quad only: IPAddress.TryParse also takes forms such as "1.2.3" (as 1.2.0.3).
    private static bool TryParseIPv4(string text, [NotNullWhen(true)] out IPAddress? address)
    {
        address = null;
        string[] parts = text.Split('.');
        if (parts.Length != 4)
        {
            return false;
        }

        var bytes = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            if (
                parts[i].Length is < 1 or > 3
                || !byte.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out bytes[i])
            )
            {
                return false;
            }
        }

        address = new IPAddress(bytes);
        return true;
    }
}
#endif
