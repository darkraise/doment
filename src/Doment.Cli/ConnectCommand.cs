#if DOMENT_SIMULATION
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using Doment.Client;
using Doment.Core;
using Doment.Core.Security;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Protocol.Skeleton;
using Doment.Simulation;

namespace Doment.Cli;

internal static class ConnectCommand
{
    public const string Usage =
        "usage: doment [--version | --help] | connect <ipv4>:<port> (--frames <n> | --duration <s>) [--fps <n>] [--size <w>x<h>] [--timeout <s>] [--refresh <hz>] [--deadline-ms <n>] [--decode-ms <n>] [--report <path> [--report-frames]] [--host <id>] [--state-dir <dir>]\n"
        + "       | pair <ipv4>:<port> [--name <text>] [--yes] [--state-dir <dir>] | hosts [remove <id>] [--state-dir <dir>]\n";

    // arguments: everything after "connect".
    public static int Run(ReadOnlySpan<string> arguments, TextWriter stdout, TextWriter stderr)
    {
        if (!TryParse(arguments, out Options? options))
        {
            stderr.Write(Usage);
            return 2;
        }

        // Created before the first Hello, so that a path that cannot be written is a usage error.
        FileStream? report = null;
        string? temporary = options.Report is { } path ? path + ".tmp" : null;
        if (temporary is not null)
        {
            try
            {
                report = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                stderr.Write(string.Create(CultureInfo.InvariantCulture, $"report {temporary}: {e.Message}\n"));
                stderr.Write(Usage);
                return 2;
            }
        }

        int opened = ClientState.Open(options.StateDir, withKey: true, stderr, out ClientState? state);
        if (opened != 0)
        {
            if (report is not null)
            {
                report.Dispose();
                File.Delete(temporary!);
            }

            return opened;
        }

        using (state)
        using (report)
        {
            ClientResult result = Connect(options, new ClientSecurity(state!.Key!, PinnedKey(options, state.Hosts.Entries)));
            stdout.Write(result.ToJson() + "\n");
            if (result.ExitCode == 7)
            {
                stderr.Write($"untrusted host {options.Host} key {result.UntrustedKey ?? "-"}\n");
            }

            if (result.NoCommonSuite)
            {
                stderr.Write("no common suite\n");
            }

            if (result.Busy is { } reason)
            {
                stderr.Write(string.Create(CultureInfo.InvariantCulture, $"busy {(int)reason}\n"));
            }

            if (result.Failure is { } failure)
            {
                stderr.Write(failure + "\n");
            }

            if (report is not null && temporary is not null && options.Report is { } destination)
            {
                WriteReport(report, temporary, destination, result.Report, options.ReportFrames, stderr);
            }

            return result.ExitCode;
        }
    }

    // Spec section 6: the entry --host names, else the one entry recorded at this destination. None, several or an
    // unknown --host give no pin, so any HostHello that opens ends the connection with exit 7.
    private static ReadOnlyMemory<byte> PinnedKey(Options options, IReadOnlyList<PairedEntry> entries)
    {
        if (options.HostId is { } typed)
        {
            return DeviceId.Match(typed, [.. entries.Select(e => e.Id)], out int index) == IdMatch.One
                ? entries[index].PublicKey
                : default;
        }

        string destination = options.Host.ToString();
        PairedEntry[] recorded = [.. entries.Where(e => e.Address == destination)];
        return recorded.Length == 1 ? recorded[0].PublicKey : default;
    }

    private static ClientResult Connect(Options options, ClientSecurity security)
    {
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
            StreamParameters parameters = options.Parameters;
            var family = new SimulatedVideoFamily();
            uint anchor = (uint)(parameters.FramesPerSecond / 2);
            TimeSpan decode = TimeSpan.FromMilliseconds(options.DecodeMs);
            var session = new ClientSession(
                socket,
                options.Host,
                parameters,
                new VerifyingSink(parameters),
                () => new SimulatedDecoder(SystemClock.Instance, decode, family),
                () => new SimulatedPresenter(SystemClock.Instance, family, anchor),
                new PresentOptions(options.RefreshHz, options.DeadlineMs),
                SystemClock.Instance,
                options.Timeout,
                security
            );
            return session.Run(interrupt.Token);
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    // A failure is reported and leaves the exit code as it was; the path is either absent or complete.
    private static void WriteReport(
        FileStream report,
        string temporary,
        string destination,
        HarnessReportModel model,
        bool frames,
        TextWriter stderr
    )
    {
        try
        {
            HarnessReport.Write(report, model, frames);
            report.Flush(flushToDisk: true);
            report.Dispose();
            File.Move(temporary, destination, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            stderr.Write(string.Create(CultureInfo.InvariantCulture, $"report {destination}: {e.Message}\n"));
            // A dispose that flushes onto a full disk throws again; the error is already printed and the exit code stays.
            try
            {
                report.Dispose();
            }
            catch (IOException) { }
            try
            {
                File.Delete(temporary);
            }
            catch (Exception d) when (d is IOException or UnauthorizedAccessException)
            {
                stderr.Write(string.Create(CultureInfo.InvariantCulture, $"report {temporary}: {d.Message}\n"));
            }
        }
    }

    private static bool TryParse(ReadOnlySpan<string> arguments, [NotNullWhen(true)] out Options? options)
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

                default:
                    return false;
            }
        }

        if (frames is null == duration is null || (reportFrames && report is null))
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
        if (!parameters.InBounds)
        {
            return false;
        }

        options = new Options(
            target,
            parameters,
            seconds is { } t
                ? TimeSpan.FromSeconds(t)
                : TimeSpan.FromSeconds((double)parameters.Frames / parameters.FramesPerSecond + 10),
            refresh ?? parameters.FramesPerSecond,
            deadline ?? 33,
            decode ?? 0,
            report,
            reportFrames,
            hostId,
            stateDir
        );
        return true;
    }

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

    internal static bool TryParseHost(string text, [NotNullWhen(true)] out IPEndPoint? host)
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

    private sealed record Options(
        IPEndPoint Host,
        StreamParameters Parameters,
        TimeSpan Timeout,
        int RefreshHz,
        int DeadlineMs,
        int DecodeMs,
        string? Report,
        bool ReportFrames,
        string? HostId,
        string? StateDir
    );
}
#endif
