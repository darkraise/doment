using System.Diagnostics;
using System.Globalization;

namespace Doment.Bench.Tests;

internal sealed record BenchResult(int ExitCode, string StandardOutput, string StandardError);

internal static class BenchProcess
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    public static string BenchDll { get; } = Path.Combine(AppContext.BaseDirectory, "doment-bench.dll");

    public static BenchResult Run(
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string?>? environment = null,
        TimeSpan? timeout = null,
        bool ignoreInterrupts = false
    )
    {
        using var bench = Start(arguments, environment, timeout, ignoreInterrupts);
        return bench.Wait();
    }

    /// <param name="ignoreInterrupts">
    /// Starts the bench through a shell that ignores SIGINT and SIGQUIT, as a background job of
    /// <c>build/check.sh</c> inherits them.
    /// </param>
    public static RunningBench Start(
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string?>? environment = null,
        TimeSpan? timeout = null,
        bool ignoreInterrupts = false,
        bool ignoreChildSignal = false
    )
    {
        List<string> line = [DotnetHost(), BenchDll, .. arguments];
        if (ignoreInterrupts)
        {
            line = ["sh", "-c", "trap \"\" INT QUIT; exec \"$0\" \"$@\"", .. line];
        }
        if (ignoreChildSignal)
        {
            // A shell cannot leave SIGCHLD ignored for its children; env from coreutils 8.31 can.
            line = ["env", "--ignore-signal=CHLD", .. line];
        }
        var info = new ProcessStartInfo(line[0])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in line.Skip(1))
        {
            info.ArgumentList.Add(argument);
        }
        foreach (var (name, value) in environment ?? new Dictionary<string, string?>())
        {
            if (value is null)
            {
                info.Environment.Remove(name);
            }
            else
            {
                info.Environment[name] = value;
            }
        }

        var process = Process.Start(info) ?? throw new InvalidOperationException("dotnet did not start");
        return new RunningBench(process, timeout ?? DefaultTimeout);
    }

    // The test executable runs on its apphost, so the host that runs doment-bench.dll is found from the SDK's variables.
    internal static string DotnetHost()
    {
        string? host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrEmpty(host) && File.Exists(host))
        {
            return host;
        }
        string? root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(root) && File.Exists(Path.Combine(root, "dotnet")))
        {
            return Path.Combine(root, "dotnet");
        }
        return "dotnet";
    }
}

internal sealed class RunningBench : IDisposable
{
    private readonly Process _process;
    private readonly TimeSpan _timeout;
    private readonly Stopwatch _started = Stopwatch.StartNew();
    private readonly Task<string> _stdout;
    private readonly Task<string> _stderr;

    public RunningBench(Process process, TimeSpan timeout)
    {
        _process = process;
        _timeout = timeout;
        _process.StandardInput.Close();
        _stdout = _process.StandardOutput.ReadToEndAsync();
        _stderr = _process.StandardError.ReadToEndAsync();
    }

    public int Pid => _process.Id;

    public void Signal(string name)
    {
        var info = new ProcessStartInfo("kill") { UseShellExecute = false, RedirectStandardError = true };
        info.ArgumentList.Add("-" + name);
        info.ArgumentList.Add(Pid.ToString(CultureInfo.InvariantCulture));
        using var kill = Process.Start(info) ?? throw new InvalidOperationException("kill did not start");
        string error = kill.StandardError.ReadToEnd();
        kill.WaitForExit();
        Assert.True(kill.ExitCode == 0, $"kill -{name} {Pid} exited {kill.ExitCode}: {error}");
    }

    public BenchResult Wait()
    {
        TimeSpan left = _timeout - _started.Elapsed;
        if (left < TimeSpan.Zero || !_process.WaitForExit(left))
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit();
            Assert.Fail(
                $"doment-bench did not exit within {_timeout.TotalSeconds} s\n"
                    + $"stdout:\n{_stdout.GetAwaiter().GetResult()}\nstderr:\n{_stderr.GetAwaiter().GetResult()}"
            );
        }
        _process.WaitForExit();
        return new BenchResult(_process.ExitCode, _stdout.GetAwaiter().GetResult(), _stderr.GetAwaiter().GetResult());
    }

    public void Dispose()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit();
        }
        _process.Dispose();
    }
}
