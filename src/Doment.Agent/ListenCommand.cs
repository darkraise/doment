using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Doment.Core;
using Doment.Core.TestStream;
using Doment.Core.Transport;
using Doment.Host;
using Doment.Platform.Linux;
using Doment.Protocol.Secure;
using Doment.Worker;

namespace Doment.Agent;

internal static class ListenCommand
{
    public const string Usage =
        "usage: doment-agent [--version | --help] | listen --port <n> [--bind <ipv4>] [--encode-ms <n>] [--state-dir <dir>]\n"
        + "       | pair [--timeout <s>] "
        + Yes
        + "[--state-dir <dir>] | devices [revoke <id>] [--state-dir <dir>]\n";

#if DOMENT_SIMULATION
    private const string Yes = "[--yes] ";
#else
    private const string Yes = "";
#endif

    // With --port 0 the system picks the UDP port without regard to TCP: a port whose TCP side is taken is tried
    // again.
    private const int PortAttempts = 16;

    // arguments: everything after "listen".
    public static int Run(ReadOnlySpan<string> arguments, TextWriter stderr)
    {
        if (
            !TryParse(
                arguments,
                out IPEndPoint? bind,
                out int encodeMs,
                out string? stateOption,
                out byte[] name,
                out ContentModelData? model,
                out string? tracePath,
                out ulong seed
            )
        )
        {
            stderr.Write(Usage);
            return 2;
        }

        Func<IFrameSizes> sizes;
        if (tracePath is not null)
        {
            TraceResult read = TraceReader.Read(tracePath);
            if (read.Rejection is { } rejection)
            {
                stderr.Write(rejection.Message(tracePath) + "\n");
                return 2;
            }

            Trace trace = read.Trace!;
            sizes = () => new TraceReplay(trace);
            stderr.Write(
                string.Create(CultureInfo.InvariantCulture, $"content trace {trace.Content} frames {trace.Sizes.Length}\n")
            );
        }
        else if (model is not null)
        {
            sizes = () => new ContentModel(model, seed);
            stderr.Write(string.Create(CultureInfo.InvariantCulture, $"content {model.Name} seed {seed}\n"));
        }
        else
        {
            sizes = () => new ConstantSizes();
            stderr.Write("content reference\n");
        }

        int opened = AgentState.Open(stateOption, stderr, out AgentState? state);
        if (opened != 0)
        {
            return opened;
        }

        using (state)
        {
            stderr.Write($"device {state!.Key.Id.Display} {Encoding.UTF8.GetString(name)}\n");
            if (!TryOpen(bind, stderr, out UdpDatagramSocket? socket, out TcpStreamListener? listener))
            {
                return 1;
            }

            var security = new HostSecurity(state.Key, name, state.Devices);
            TimeSpan encode = TimeSpan.FromMilliseconds(encodeMs);
            PreciseClock clock = PreciseClock.Instance;
            HostEndpoint? endpoint = null;
            // The wait is used only inside endpoint.Run.
            var readiness = new SocketReadiness(socket, listener, () => endpoint!.StreamConnections);
            endpoint = new HostEndpoint(
                socket,
                () => NewLink(clock, encode, sizes()),
                clock,
                stderr,
                security,
                new LinuxThreadScheduling(),
                listener,
                readiness
            );
            string controlPath = state.ControlSocketPath;
            using var control = new HostControl(controlPath, endpoint.Requests, AgentState.Admit, FileModes.OwnerOnly, stderr);
            switch (control.Start())
            {
                case ControlStart.PathTooLong:
                    socket.Dispose();
                    listener.Dispose();
                    stderr.Write(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"control socket path {controlPath} is longer than {HostControl.MaxPathBytes} bytes\n"
                        )
                    );
                    return AgentState.StateError;

                case ControlStart.Failed:
                    socket.Dispose();
                    listener.Dispose();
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

    // One sizes source per session, so that each session starts from the seed and from trace frame 1.
    private static InProcessWorkerLink NewLink(PreciseClock clock, TimeSpan encode, IFrameSizes sizes)
    {
        var screen = new TestScreen(clock);
        return new InProcessWorkerLink(() => new TestCapture(screen), () => new ReferenceEncoder(clock, encode, sizes), clock);
    }

    // The TCP listener takes the UDP socket's port number (spec section 8).
    private static bool TryOpen(
        IPEndPoint bind,
        TextWriter stderr,
        [NotNullWhen(true)] out UdpDatagramSocket? socket,
        [NotNullWhen(true)] out TcpStreamListener? listener
    )
    {
        listener = null;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                socket = UdpDatagramSocket.Open(bind);
            }
            catch (SocketException e)
            {
                socket = null;
                stderr.Write(
                    string.Create(CultureInfo.InvariantCulture, $"bind {bind} failed: {e.SocketErrorCode} ({e.Message})\n")
                );
                return false;
            }

            var bound = (IPEndPoint)bind.Create(socket.LocalAddress);
            try
            {
                listener = TcpStreamListener.Open(bound);
                return true;
            }
            catch (SocketException e)
            {
                socket.Dispose();
                if (bind.Port == 0 && e.SocketErrorCode == SocketError.AddressAlreadyInUse && attempt < PortAttempts)
                {
                    continue;
                }

                stderr.Write(
                    string.Create(CultureInfo.InvariantCulture, $"bind tcp {bound} failed: {e.SocketErrorCode} ({e.Message})\n")
                );
                return false;
            }
        }
    }

    private static bool TryParse(
        ReadOnlySpan<string> arguments,
        [NotNullWhen(true)] out IPEndPoint? bind,
        out int encodeMs,
        out string? stateOption,
        out byte[] name,
        out ContentModelData? model,
        out string? tracePath,
        out ulong seed
    )
    {
        bind = null;
        encodeMs = 0;
        stateOption = null;
        name = [];
        model = null;
        tracePath = null;
        seed = 0;
        string? content = null;
        ulong? seeded = null;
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

                case "--content"
                    when content is null && tracePath is null && arguments[i + 1] is "reference" or "desktop" or "game":
                    content = arguments[i + 1];
                    break;

                case "--trace" when tracePath is null && content is null:
                    tracePath = arguments[i + 1];
                    break;

                case "--seed"
                    when seeded is null
                        && ulong.TryParse(arguments[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong value):
                    seeded = value;
                    break;

                default:
                    return false;
            }
        }

        if (port is null)
        {
            return false;
        }

        model = content switch
        {
            "desktop" => ContentModels.Desktop,
            "game" => ContentModels.Game,
            _ => null,
        };
        seed = seeded ?? 1;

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
