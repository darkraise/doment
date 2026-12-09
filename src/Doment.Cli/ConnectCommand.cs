using System.Globalization;
using Doment.Client;
using Doment.Core;
using Doment.Core.Security;
using Doment.Core.TestStream;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Media;

namespace Doment.Cli;

internal static class ConnectCommand
{
    public const string Usage =
        "usage: doment [--version | --help] | connect <ipv4>:<port> (--frames <n> | --duration <s>) [--fps <n>] [--size <w>x<h>] [--timeout <s>] [--refresh <hz>] [--deadline-ms <n>] [--decode-ms <n>] [--transport auto|udp|tcp] [--bitrate <kbps>] [--max-bitrate <kbps>] [--fixed-bitrate <kbps>] [--report <path> [--report-frames]] [--host <id>] [--state-dir <dir>]\n"
        + "       | pair <ipv4>:<port> [--name <text>] "
        + Yes
        + "[--state-dir <dir>] | hosts [remove <id>] [--state-dir <dir>]\n";

#if DOMENT_SIMULATION
    private const string Yes = "[--yes] ";
#else
    private const string Yes = "";
#endif

    // arguments: everything after "connect".
    public static int Run(ReadOnlySpan<string> arguments, TextWriter stdout, TextWriter stderr)
    {
        if (!ConnectOptions.TryParse(arguments, out ConnectOptions? options))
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
            ClientResult result = Connect(
                options,
                new ClientSecurity(state!.Key!, PinnedKey(options, state.Hosts.Entries)),
                stderr
            );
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
    private static ReadOnlyMemory<byte> PinnedKey(ConnectOptions options, IReadOnlyList<PairedEntry> entries)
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

    private static ClientResult Connect(ConnectOptions options, ClientSecurity security, TextWriter stderr)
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
            var family = new TestVideoFamily();
            uint anchor = (uint)(parameters.FramesPerSecond / 2);
            TimeSpan decode = TimeSpan.FromMilliseconds(options.DecodeMs);
            var session = new ClientSession(
                socket,
                options.Host,
                parameters,
                ClientSession.ConnectSink(),
                () => new TestDecoder(SystemClock.Instance, decode, family),
                () => new TestPresenter(SystemClock.Instance, family, anchor),
                new PresentOptions(options.RefreshHz, options.DeadlineMs),
                SystemClock.Instance,
                options.Timeout,
                security
            )
            {
                Transport = options.Transport,
                // Two seconds cover one retransmitted SYN; the session calls this once, on its main thread.
                OpenTcp = stop => TcpStreamConnection.Connect(options.Host, TimeSpan.FromSeconds(2), stop),
                Log = stderr,
            };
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
}
