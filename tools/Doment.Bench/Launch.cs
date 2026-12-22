using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Doment.Bench;

internal static class Launch
{
    private const int KillAfterTimeoutSeconds = 10;
    private const string TestInnerVariable = "DOMENT_BENCH_TEST_INNER";
    private const string ReportFileName = "report.json";

    /// <summary>The command that re-executes this bench.</summary>
    public static List<string> Self()
    {
        string process = Environment.ProcessPath ?? throw new InvalidOperationException("no process path");
        return Path.GetFileNameWithoutExtension(process) == "dotnet" ? [process, typeof(Program).Assembly.Location] : [process];
    }

    public static List<string> LaunchLine(IEnumerable<string> innerArguments) =>
        [
            "setpriv",
            "--pdeathsig",
            "KILL",
            "--",
            "unshare",
            "--user",
            "--map-root-user",
            "--net",
            "--pid",
            "--fork",
            "--mount",
            "--mount-proc",
            "--kill-child",
            "--",
            .. Self(),
            .. innerArguments,
        ];

    public static string Quote(IEnumerable<string> words) =>
        string.Join(
            ' ',
            words.Select(w =>
                w.Length > 0 && w.All(c => char.IsAsciiLetterOrDigit(c) || "-_./:=,".Contains(c))
                    ? w
                    : "'" + w.Replace("'", "'\\''", StringComparison.Ordinal) + "'"
            )
        );

    /// <summary>The outer bench: <c>run &lt;scenario.json&gt; --out &lt;dir&gt; [--seed &lt;n&gt;]</c>.</summary>
    public static int Run(string[] args)
    {
        var parsed = RunArguments.Parse(args);
        if (parsed is null)
        {
            return Program.UsageError();
        }
        var (scenarioArgument, output, seedArgument) = parsed.Value;

        string json;
        try
        {
            json = File.ReadAllText(scenarioArgument);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Refuse($"cannot read {scenarioArgument}: {e.Message}");
        }
        var loaded = ScenarioLoader.Load(json);
        if (loaded is ScenarioError error)
        {
            return Refuse($"{scenarioArgument}: {error.JsonPath}: {error.Message}");
        }
        var scenario = (Scenario)loaded;
        ulong seed = scenario.Seed;
        if (seedArgument is not null && !ulong.TryParse(seedArgument, NumberStyles.None, CultureInfo.InvariantCulture, out seed))
        {
            return Refuse($"--seed {seedArgument} is not a non-negative integer");
        }
        if (Directory.Exists(output) || File.Exists(output))
        {
            return Refuse($"--out {output} already exists");
        }

        string? missing = Prerequisites.Check(scenario.Nodes.Any(n => n.ClockOffsetSeconds != 0));
        if (missing is not null)
        {
            Console.Error.WriteLine("doment-bench: missing prerequisite: " + missing);
            return 4;
        }

        try
        {
            Directory.CreateDirectory(output);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Refuse($"--out {output} cannot be created: {e.Message}");
        }

        return Supervise(
            LaunchLine([
                "inner",
                Path.GetFullPath(scenarioArgument),
                "--out",
                Path.GetFullPath(output),
                "--seed",
                seed.ToString(CultureInfo.InvariantCulture),
            ]),
            TimeSpan.FromSeconds(scenario.TimeoutSeconds + KillAfterTimeoutSeconds),
            Path.Combine(output, ReportFileName)
        );
    }

    // Runs on the main thread: setpriv's parent-death signal fires when the thread that started it exits.
    private static unsafe int Supervise(List<string> line, TimeSpan killAfter, string reportPath)
    {
        using var forwarder = new StopForwarder();
        int* fds = stackalloc int[2];
        if (Native.pipe2(fds, Native.OCloexec) != 0)
        {
            Console.Error.WriteLine($"doment-bench: pipe2 failed: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");
            return 4;
        }
        int pid;
        try
        {
            pid = Native.Spawn(line, Native.CurrentEnvironment(), [(fds[0], 0)], defaultSignals: false);
        }
        catch (Win32Exception e)
        {
            Native.close(fds[0]);
            Native.close(fds[1]);
            Console.Error.WriteLine($"doment-bench: cannot start `{Quote(line)}`: {e.Message}");
            return 4;
        }
        Native.close(fds[0]);
        forwarder.Attach(new FileStream(new SafeFileHandle(fds[1], ownsHandle: true), FileAccess.Write, 1));

        var launched = Stopwatch.StartNew();
        int status;
        while (true)
        {
            int reaped = Native.waitpid(pid, &status, Native.WaitNoHang);
            if (reaped == pid)
            {
                break;
            }
            if (reaped == -1)
            {
                int errno = Marshal.GetLastPInvokeError();
                Console.Error.WriteLine(
                    $"doment-bench: waitpid on the launch ({pid}) failed: {new Win32Exception(errno).Message}"
                );
                return 6;
            }
            if (launched.Elapsed >= killAfter)
            {
                // unshare --kill-child turns the launch's death into a SIGKILL of the inner bench.
                Native.kill(pid, Native.SigKill);
                Native.waitpid(pid, &status, 0);
                Console.Error.WriteLine("doment-bench: inner bench killed after timeout");
                return 6;
            }
            Thread.Sleep(10);
        }

        if (Native.Signaled(status, out int signal))
        {
            Console.Error.WriteLine("doment-bench: inner bench ended by signal " + signal.ToString(CultureInfo.InvariantCulture));
            return 6;
        }
        Native.Exited(status, out int code);
        if (code is < 0 or > 5)
        {
            Console.Error.WriteLine("doment-bench: inner bench exited " + code.ToString(CultureInfo.InvariantCulture));
            return 6;
        }
        // The unshare of util-linux 2.39 (Ubuntu 24.04) exits 1 when SIGKILL ends its child, instead of dying by the
        // signal itself. The inner bench writes its report before it exits 1.
        if (code == 1 && !File.Exists(reportPath))
        {
            Console.Error.WriteLine("doment-bench: inner bench ended by a signal, or its launch failed: it left no report");
            return 6;
        }
        return code;
    }

    /// <summary>The inner bench, PID 1 of the launch line's namespaces.</summary>
    public static int Inner(string[] args)
    {
        if (args is ["--check"])
        {
            return Prerequisites.OpenTun();
        }
        if (args is ["--check", Prerequisites.TimeNamespacesOption])
        {
            int tun = Prerequisites.OpenTun();
            return tun != 0 ? tun : Prerequisites.UnshareTime();
        }
        var parsed = RunArguments.Parse(args);
        if (parsed is null || parsed.Value.Seed is null)
        {
            return Program.UsageError();
        }
        var (scenarioPath, output, seedText) = parsed.Value;
        ulong seed = ulong.Parse(seedText!, NumberStyles.None, CultureInfo.InvariantCulture);

        string? mode = Environment.GetEnvironmentVariable(TestInnerVariable);
        if (mode is { Length: > 0 } and not "hang")
        {
            Console.Error.WriteLine($"doment-bench inner: {TestInnerVariable}={mode} is unknown; the only value is hang");
            return 2;
        }

        byte[] bytes = File.ReadAllBytes(scenarioPath);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var loaded = ScenarioLoader.Load(Encoding.UTF8.GetString(bytes));
        if (loaded is ScenarioError error)
        {
            Console.Error.WriteLine($"doment-bench inner: {scenarioPath}: {error.JsonPath}: {error.Message}");
            return 2;
        }

        using var stop = new StopRequest();
        var report = new ReportBuilder();
        string reportPath = Path.Combine(output, ReportFileName);
        if (mode == "hang")
        {
            stop.Wait();
            report.Write(reportPath, seed, sha256, 3);
            return 3;
        }

        var scenario = (Scenario)loaded;
        var clock = new RunClock();
        using var nodes = Nodes.Start(scenario, output, clock);
        if (nodes.Failure is { } failure)
        {
            nodes.StopAll();
            report.SetupFailure(failure.Node, failure.Step, failure.Command, failure.Stderr);
            report.Write(reportPath, seed, sha256, 5);
            Console.Error.WriteLine(
                $"doment-bench inner: node {failure.Node} failed at step {failure.Step}: `{failure.Command}`: {failure.Stderr}"
            );
            return 5;
        }

        int exitCode = RunLoop.Run(scenario, seed, nodes, stop, clock, report, output);
        if (exitCode == RunLoop.DeviceFailed)
        {
            // No report: its fates would count the unwritten packet as delivered.
            return exitCode;
        }
        report.Write(reportPath, seed, sha256, exitCode);
        return exitCode;
    }

    private static int Refuse(string message)
    {
        Console.Error.WriteLine("doment-bench: " + message);
        return 2;
    }

    private readonly record struct RunArguments(string Scenario, string Out, string? Seed)
    {
        public static RunArguments? Parse(string[] args)
        {
            if (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
            {
                return null;
            }
            string? output = null;
            string? seed = null;
            for (int i = 1; i < args.Length; i += 2)
            {
                if (i + 1 >= args.Length)
                {
                    return null;
                }
                switch (args[i])
                {
                    case "--out" when output is null:
                        output = args[i + 1];
                        break;
                    case "--seed" when seed is null:
                        seed = args[i + 1];
                        break;
                    default:
                        return null;
                }
            }
            return output is null ? null : new RunArguments(args[0], output, seed);
        }
    }

    /// <summary>Forwards INT and TERM to the inner bench as a <c>stop</c> line on its standard input.</summary>
    private sealed class StopForwarder : IDisposable
    {
        private readonly Lock _lock = new();
        private readonly PosixSignalRegistration _interrupt;
        private readonly PosixSignalRegistration _terminate;
        private Stream? _pipe;
        private bool _requested;

        public StopForwarder()
        {
            _interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Request);
            _terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Request);
        }

        public void Attach(Stream pipe)
        {
            lock (_lock)
            {
                _pipe = pipe;
                if (_requested)
                {
                    Send();
                }
            }
        }

        private void Request(PosixSignalContext context)
        {
            context.Cancel = true;
            lock (_lock)
            {
                _requested = true;
                Send();
            }
        }

        private void Send()
        {
            if (_pipe is null)
            {
                return;
            }
            try
            {
                _pipe.Write("stop\n"u8);
                _pipe.Flush();
            }
            catch (IOException)
            {
                // The inner bench has closed its input or exited; its exit status says what happened.
            }
        }

        public void Dispose()
        {
            _interrupt.Dispose();
            _terminate.Dispose();
            lock (_lock)
            {
                _pipe?.Dispose();
                _pipe = null;
            }
        }
    }
}

/// <summary>
/// The inner bench's stop request: a <c>stop</c> line or the end of standard input, or INT or TERM.
/// </summary>
internal sealed class StopRequest : IDisposable
{
    // Never disposed: the reader thread can still set it after the bench is done with it.
    private readonly ManualResetEventSlim _stopped = new();
    private readonly PosixSignalRegistration _interrupt;
    private readonly PosixSignalRegistration _terminate;

    public StopRequest()
    {
        _interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Signal);
        _terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Signal);
        var reader = new Thread(ReadInput) { IsBackground = true, Name = "stop reader" };
        reader.Start();
    }

    public bool IsStopped => _stopped.IsSet;

    public void Wait() => _stopped.Wait();

    public bool Wait(TimeSpan timeout) => _stopped.Wait(timeout);

    private void Signal(PosixSignalContext context)
    {
        context.Cancel = true;
        _stopped.Set();
    }

    private void ReadInput()
    {
        string? line;
        while ((line = Console.In.ReadLine()) is not null && line.Trim() != "stop") { }
        _stopped.Set();
    }

    public void Dispose()
    {
        _interrupt.Dispose();
        _terminate.Dispose();
    }
}
