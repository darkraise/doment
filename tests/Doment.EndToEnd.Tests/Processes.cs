using System.Diagnostics;

namespace Doment.EndToEnd.Tests;

// A long-running child process whose standard error is read line by line while it runs.
public sealed class RunningProcess : IDisposable
{
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    private readonly Process _process;
    private readonly List<string> _errorLines = [];
    private readonly System.Text.StringBuilder _output = new();

    private RunningProcess(Process process)
    {
        _process = process;
    }

    public int Id => _process.Id;

    // holdInput gives the process a standard input that stays open and empty, so a prompt waits for an answer.
    public static RunningProcess Start(string file, IEnumerable<string> arguments, bool holdInput = false)
    {
        // A test host started with SIGINT ignored (seen on the CI runners) passes the ignore on, and .NET keeps
        // it even for a PosixSignalRegistration, so the SIGINT tests would time out. env execs, keeping the PID.
        var start = new ProcessStartInfo("env")
        {
            RedirectStandardInput = holdInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("--default-signal=INT");
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(file);
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = start };
        var running = new RunningProcess(process);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (running._errorLines)
                {
                    running._errorLines.Add(e.Data);
                }
            }
        };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (running._output)
                {
                    running._output.Append(e.Data).Append('\n');
                }
            }
        };
        process.Start();
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        return running;
    }

    public List<string> ErrorLines()
    {
        lock (_errorLines)
        {
            return [.. _errorLines];
        }
    }

    public string Output()
    {
        lock (_output)
        {
            return _output.ToString();
        }
    }

    public string WaitForLine(Func<string, bool> match, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            string? line = ErrorLines().FirstOrDefault(match);
            if (line is not null)
            {
                return line;
            }

            if (watch.Elapsed > timeout)
            {
                throw new TimeoutException("no matching line within " + timeout + " in:\n" + string.Join('\n', ErrorLines()));
            }

            Thread.Sleep(10);
        }
    }

    // signal is a kill(1) name such as TERM or INT.
    public void Signal(string signal)
    {
        ProcessResult kill = SimulationBuild.Run(
            "kill",
            ["-" + signal, Id.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            SignalTimeout
        );
        if (kill.ExitCode != 0)
        {
            throw new InvalidOperationException($"kill -{signal} {Id} exited {kill.ExitCode}: {kill.Error}");
        }
    }

    // Throws TimeoutException when the process is still running after the timeout.
    public int WaitForExit(TimeSpan timeout)
    {
        if (!_process.WaitForExit(timeout))
        {
            throw new TimeoutException($"process {Id} did not exit within {timeout}");
        }

        // The parameterless wait also drains the asynchronous output readers.
        _process.WaitForExit();
        return _process.ExitCode;
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(SignalTimeout);
            }
        }
        finally
        {
            _process.Dispose();
        }
    }
}
