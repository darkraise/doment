#if DOMENT_SIMULATION
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using Doment.Client;
using Doment.Core;
using Doment.Core.Transport;
using Doment.Protocol.Skeleton;
using Doment.Simulation;

namespace Doment.Cli;

internal static class ConnectCommand
{
    public const string Usage =
        "usage: doment [--version | --help] | connect <ipv4>:<port> --frames <n> [--fps <n>] [--size <w>x<h>] [--timeout <s>]\n";

    // arguments: everything after "connect".
    public static int Run(ReadOnlySpan<string> arguments, TextWriter stdout, TextWriter stderr)
    {
        if (!TryParse(arguments, out IPEndPoint? host, out StreamParameters parameters, out TimeSpan timeout))
        {
            stderr.Write(Usage);
            return 2;
        }

        using UdpDatagramSocket socket = UdpDatagramSocket.Open(null);
        using var interrupt = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            interrupt.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            var family = new SimulatedVideoFamily();
            uint anchor = (uint)(parameters.FramesPerSecond / 2);
            var session = new ClientSession(
                socket,
                host,
                parameters,
                new VerifyingSink(parameters),
                () => new SimulatedDecoder(SystemClock.Instance, TimeSpan.Zero, family),
                () => new SimulatedPresenter(SystemClock.Instance, family, anchor),
                new PresentOptions(parameters.FramesPerSecond, 33),
                SystemClock.Instance,
                timeout
            );
            ClientResult result = session.Run(interrupt.Token);
            stdout.Write(result.ToJson() + "\n");
            if (result.Busy is { } reason)
            {
                stderr.Write(string.Create(CultureInfo.InvariantCulture, $"busy {(int)reason}\n"));
            }

            return result.ExitCode;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    private static bool TryParse(
        ReadOnlySpan<string> arguments,
        [NotNullWhen(true)] out IPEndPoint? host,
        out StreamParameters parameters,
        out TimeSpan timeout
    )
    {
        host = null;
        parameters = default;
        timeout = default;
        if (arguments.IsEmpty || !TryParseHost(arguments[0], out IPEndPoint? target))
        {
            return false;
        }

        uint? frames = null;
        ushort? fps = null;
        (ushort Width, ushort Height)? size = null;
        uint? seconds = null;
        for (int i = 1; i < arguments.Length; i += 2)
        {
            if (i + 1 >= arguments.Length)
            {
                return false;
            }

            string value = arguments[i + 1];
            switch (arguments[i])
            {
                case "--frames"
                    when frames is null && uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out uint n):
                    frames = n;
                    break;

                case "--fps"
                    when fps is null && ushort.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ushort n):
                    fps = n;
                    break;

                case "--size" when size is null && TryParseSize(value, out (ushort, ushort) wh):
                    size = wh;
                    break;

                case "--timeout"
                    when seconds is null
                        && uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out uint n)
                        && n > 0:
                    seconds = n;
                    break;

                default:
                    return false;
            }
        }

        if (frames is null)
        {
            return false;
        }

        (ushort width, ushort height) = size ?? (64, 64);
        parameters = new StreamParameters(frames.Value, fps ?? 60, width, height);
        if (!parameters.InBounds)
        {
            return false;
        }

        timeout = seconds is { } s
            ? TimeSpan.FromSeconds(s)
            : TimeSpan.FromSeconds((double)parameters.Frames / parameters.FramesPerSecond + 10);
        host = target;
        return true;
    }

    private static bool TryParseSize(string text, out (ushort Width, ushort Height) size)
    {
        size = default;
        string[] parts = text.Split('x');
        if (
            parts.Length != 2
            || !ushort.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out ushort width)
            || !ushort.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out ushort height)
        )
        {
            return false;
        }

        size = (width, height);
        return true;
    }

    private static bool TryParseHost(string text, [NotNullWhen(true)] out IPEndPoint? host)
    {
        host = null;
        int colon = text.LastIndexOf(':');
        if (
            colon < 0
            || !TryParseIPv4(text[..colon], out IPAddress? address)
            || !int.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            || port is < 1 or > IPEndPoint.MaxPort
        )
        {
            return false;
        }

        host = new IPEndPoint(address, port);
        return true;
    }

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
