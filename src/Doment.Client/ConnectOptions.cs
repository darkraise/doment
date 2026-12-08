using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using Doment.Core.Security;
using Doment.Protocol.Media;

namespace Doment.Client;

public sealed record ConnectOptions(
    IPEndPoint Host,
    StreamParameters Parameters,
    uint? Duration,
    TimeSpan Timeout,
    int RefreshHz,
    int DeadlineMs,
    int DecodeMs,
    string? Report,
    bool ReportFrames,
    string? HostId,
    string? StateDir,
    ClientTransportChoice Transport
)
{
    public uint Frames => Parameters.Frames;

    public uint BitrateKbps => Parameters.BitrateKbps;

    public uint MaxBitrateKbps => Parameters.MaxBitrateKbps;

    public bool Fixed => Parameters.Fixed;

    // arguments: everything after "connect".
    public static bool TryParse(ReadOnlySpan<string> arguments, [NotNullWhen(true)] out ConnectOptions? options)
    {
        options = null;
        if (arguments.IsEmpty || !TryParseHost(arguments[0], out IPEndPoint? target))
        {
            return false;
        }

        uint? frames = null;
        uint? duration = null;
        ushort? fps = null;
        (ushort Width, ushort Height)? size = null;
        uint? seconds = null;
        int? refresh = null;
        int? deadline = null;
        int? decode = null;
        string? report = null;
        bool reportFrames = false;
        string? hostId = null;
        string? stateDir = null;
        ClientTransportChoice? transport = null;
        uint? bitrate = null;
        uint? maxBitrate = null;
        uint? fixedBitrate = null;
        for (int i = 1; i < arguments.Length; i += 2)
        {
            if (arguments[i] == "--report-frames" && !reportFrames)
            {
                reportFrames = true;
                i--;
                continue;
            }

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

                case "--duration" when duration is null && TryParseInt(value, 1, 3600, out int s):
                    duration = (uint)s;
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

                case "--refresh" when refresh is null && TryParseInt(value, 10, 360, out int hz):
                    refresh = hz;
                    break;

                case "--deadline-ms" when deadline is null && TryParseInt(value, 1, 1000, out int ms):
                    deadline = ms;
                    break;

                case "--decode-ms" when decode is null && TryParseInt(value, 0, 8, out int ms):
                    decode = ms;
                    break;

                case "--report" when report is null && value.Length > 0:
                    report = value;
                    break;

                case "--host" when hostId is null && DeviceId.Match(value, [], out _) != IdMatch.Malformed:
                    hostId = value;
                    break;

                case "--state-dir" when stateDir is null && value.Length > 0:
                    stateDir = value;
                    break;

                case "--transport" when transport is null && ParseTransport(value) is { } choice:
                    transport = choice;
                    break;

                case "--bitrate" when bitrate is null && TryParseKbps(value, out uint kbps):
                    bitrate = kbps;
                    break;

                case "--max-bitrate" when maxBitrate is null && TryParseKbps(value, out uint kbps):
                    maxBitrate = kbps;
                    break;

                case "--fixed-bitrate" when fixedBitrate is null && TryParseKbps(value, out uint kbps):
                    fixedBitrate = kbps;
                    break;

                default:
                    return false;
            }
        }

        if (
            frames is null == duration is null
            || (reportFrames && report is null)
            || (fixedBitrate is not null && (bitrate is not null || maxBitrate is not null))
        )
        {
            return false;
        }

        (ushort width, ushort height) = size ?? (64, 64);
        ushort rate = fps ?? 60;
        ulong count = frames ?? (ulong)duration!.Value * rate;
        if (count > uint.MaxValue)
        {
            return false;
        }

        var parameters = new StreamParameters((uint)count, rate, width, height);
        parameters = fixedBitrate is { } constant
            ? parameters with
            {
                BitrateKbps = constant,
                MaxBitrateKbps = constant,
                Fixed = true,
            }
            : parameters with
            {
                BitrateKbps = bitrate ?? parameters.BitrateKbps,
                MaxBitrateKbps = maxBitrate ?? parameters.MaxBitrateKbps,
            };
        if (!parameters.InBounds)
        {
            return false;
        }

        options = new ConnectOptions(
            target,
            parameters,
            duration,
            seconds is { } t
                ? TimeSpan.FromSeconds(t)
                : TimeSpan.FromSeconds((double)parameters.Frames / parameters.FramesPerSecond + 10),
            refresh ?? parameters.FramesPerSecond,
            deadline ?? 33,
            decode ?? 0,
            report,
            reportFrames,
            hostId,
            stateDir,
            transport ?? ClientTransportChoice.Auto
        );
        return true;
    }

    public static bool TryParseHost(string text, [NotNullWhen(true)] out IPEndPoint? host)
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

    private static ClientTransportChoice? ParseTransport(string text) =>
        text switch
        {
            "auto" => ClientTransportChoice.Auto,
            "udp" => ClientTransportChoice.Udp,
            "tcp" => ClientTransportChoice.Tcp,
            _ => null,
        };

    private static bool TryParseKbps(string text, out uint kbps) =>
        uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out kbps);

    private static bool TryParseInt(string text, int min, int max, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;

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
