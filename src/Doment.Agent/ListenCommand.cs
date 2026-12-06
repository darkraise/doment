#if DOMENT_SIMULATION
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Doment.Core;
using Doment.Core.Transport;
using Doment.Host;
using Doment.Platform.Linux;
using Doment.Protocol.Secure;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Agent;

internal static class ListenCommand
{
    public const string Usage =
        "usage: doment-agent [--version | --help] | listen --port <n> [--bind <ipv4>] [--encode-ms <n>] [--state-dir <dir>]\n"
        + "       | pair [--timeout <s>] [--yes] [--state-dir <dir>] | devices [revoke <id>] [--state-dir <dir>]\n";

    // arguments: everything after "listen".
    public static int Run(ReadOnlySpan<string> arguments, TextWriter stderr)
    {
        if (!TryParse(arguments, out IPEndPoint? bind, out int encodeMs, out string? stateOption, out byte[] name))
        {
            stderr.Write(Usage);
            return 2;
        }

        int opened = AgentState.Open(stateOption, stderr, out AgentState? state);
        if (opened != 0)
        {
            return opened;
        }

        using (state)
        {
            stderr.Write($"device {state!.Key.Id.Display} {Encoding.UTF8.GetString(name)}\n");
            UdpDatagramSocket socket;
            try
            {
                socket = UdpDatagramSocket.Open(bind);
            }
            catch (SocketException e)
            {
                stderr.Write(
                    string.Create(CultureInfo.InvariantCulture, $"bind {bind} failed: {e.SocketErrorCode} ({e.Message})\n")
                );
                return 1;
            }

            // Sessions stay in the clear, as before the handshake, until connect pins the host's key.
            var security = new HostSecurity(state.Key, name, state.Devices) { ClearSessions = true };
            TimeSpan encode = TimeSpan.FromMilliseconds(encodeMs);
            var endpoint = new HostEndpoint(socket, () => NewLink(encode), SystemClock.Instance, stderr, security);
            string controlPath = state.ControlSocketPath;
            using var control = new HostControl(controlPath, endpoint.Requests, AgentState.Admit, FileModes.OwnerOnly, stderr);
            switch (control.Start())
            {
                case ControlStart.PathTooLong:
                    socket.Dispose();
                    stderr.Write(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"control socket path {controlPath} is longer than {HostControl.MaxPathBytes} bytes\n"
                        )
                    );
                    return AgentState.StateError;

                case ControlStart.Failed:
                    socket.Dispose();
                    stderr.Write($"{controlPath}: {control.FailureDetail}\n");
                    return AgentState.StateError;
            }

            var bound = (IPEndPoint)bind.Create(socket.LocalAddress);
            using var stop = new CancellationTokenSource();
            // Registered before the listening line, so that a signal sent once the line is seen is always handled.
            using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Cancel);
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Cancel);
            stderr.Write(string.Create(CultureInfo.InvariantCulture, $"listening {bound.Address}:{bound.Port}\n"));
            endpoint.Run(stop.Token);
            return 0;

            void Cancel(PosixSignalContext context)
            {
                context.Cancel = true;
                stop.Cancel();
            }
        }
    }

    private static InProcessWorkerLink NewLink(TimeSpan encode)
    {
        var screen = new SimulatedScreen(SystemClock.Instance);
        return new InProcessWorkerLink(
            () => new SimulatedCapture(screen),
            () => new SimulatedEncoder(screen.Clock, encode),
            screen.Clock
        );
    }

    private static bool TryParse(
        ReadOnlySpan<string> arguments,
        [NotNullWhen(true)] out IPEndPoint? bind,
        out int encodeMs,
        out string? stateOption,
        out byte[] name
    )
    {
        bind = null;
        encodeMs = 0;
        stateOption = null;
        name = [];
        int? port = null;
        int? encode = null;
        IPAddress? address = null;
        byte[]? named = null;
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

                case "--encode-ms"
                    when encode is null
                        && int.TryParse(arguments[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int ms)
                        && ms <= 100:
                    encode = ms;
                    break;

                case "--state-dir" when stateOption is null:
                    stateOption = arguments[i + 1];
                    break;

                case "--name" when named is null && DeviceName.FromText(arguments[i + 1]) is { Length: > 0 } text:
                    named = text;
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
        encodeMs = encode ?? 0;
        // A default name that the rules leave empty falls back to a fixed one rather than failing the command.
        name = named ?? DeviceName.FromMachineName(Environment.MachineName);
        if (name.Length == 0)
        {
            name = DeviceName.FromText("doment-agent");
        }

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
