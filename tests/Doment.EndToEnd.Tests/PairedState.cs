using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;

namespace Doment.EndToEnd.Tests;

// A class fixture: one agent and one client directory paired through listen, doment-agent pair and doment pair, made
// on first use (the test class's SimulationBuild is ready by then) and copied into fresh directories per test.
[UnsupportedOSPlatform("windows")]
public sealed class PairedState : IDisposable
{
    private const UnixFileMode Mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly Lock _gate = new();
    private readonly string _root = Directory.CreateTempSubdirectory("doment-paired-").FullName;
    private bool _paired;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // Copies the paired directories to <root>/agent and <root>/client, keeping each file's mode.
    public (string Agent, string Client) CopyTo(string root)
    {
        string agentTemplate = Path.Combine(_root, "agent");
        string clientTemplate = Path.Combine(_root, "client");
        lock (_gate)
        {
            if (!_paired)
            {
                Pairing run = Pairing.Run(agentTemplate, clientTemplate, [], ["--yes"], "", ["--yes"], "");
                if (run.Agent.ExitCode != 0 || run.Client.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"the template pairing failed: agent {run.Agent.ExitCode} {run.Agent.Error}; client {run.Client.ExitCode} {run.Client.Error}"
                    );
                }

                _paired = true;
            }
        }

        string agent = Path.Combine(root, "agent");
        string client = Path.Combine(root, "client");
        Copy(agentTemplate, agent);
        Copy(clientTemplate, client);
        return (agent, client);
    }

    // Regular files only: the lock files are recreated on use and control.sock belongs to a running agent.
    internal static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to, Mode0700);
        foreach (string file in Directory.EnumerateFiles(from))
        {
            string name = Path.GetFileName(file);
            if (name is "agent.lock" or "client.lock" or "device-key.lock" or "control.sock")
            {
                continue;
            }

            string target = Path.Combine(to, name);
            File.Copy(file, target);
            File.SetUnixFileMode(target, File.GetUnixFileMode(file));
        }
    }
}

// One pairing between a listen with --name studio on loopback and doment pair, each pair command with its own
// arguments and standard input. whileListening runs with the agent's state directory after both commands exit and
// before listen is stopped.
[UnsupportedOSPlatform("windows")]
internal sealed partial record Pairing(ProcessResult Agent, ProcessResult Client, string AgentId, int Port)
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    public static Pairing Run(
        string agentState,
        string clientState,
        string[] listenExtra,
        string[] agentExtra,
        string agentInput,
        string[] clientExtra,
        string clientInput,
        Action? afterListening = null,
        Action? whileListening = null
    )
    {
        using RunningProcess listen = StartListen(agentState, listenExtra, out int port, out string agentId);
        afterListening?.Invoke();
        using ChildProcess agent = ChildProcess.Start(
            "doment-agent",
            ["pair", "--state-dir", agentState, .. agentExtra],
            agentInput
        );
        agent.WaitForOutput("waiting for a device", Wait);
        using ChildProcess client = ChildProcess.Start(
            "doment",
            ["pair", $"127.0.0.1:{port}", "--state-dir", clientState, .. clientExtra],
            clientInput
        );
        ProcessResult clientResult = client.Wait(Generous);
        ProcessResult agentResult = agent.Wait(Generous);
        whileListening?.Invoke();
        listen.Signal("TERM");
        listen.WaitForExit(Wait);
        return new Pairing(agentResult, clientResult, agentId, port);
    }

    public static RunningProcess StartListen(string agentState, string[] extra, out int port, out string agentId)
    {
        RunningProcess listen = RunningProcess.Start(
            "doment-agent",
            ["listen", "--port", "0", "--bind", "127.0.0.1", "--name", "studio", "--state-dir", agentState, .. extra]
        );
        try
        {
            string listening = listen.WaitForLine(l => l.StartsWith("listening ", StringComparison.Ordinal), Wait);
            port = int.Parse(ListeningLine().Match(listening).Groups[1].Value, CultureInfo.InvariantCulture);
            string device = listen.ErrorLines().First(l => l.StartsWith("device ", StringComparison.Ordinal));
            agentId = device.Split(' ')[1];
            return listen;
        }
        catch
        {
            listen.Dispose();
            throw;
        }
    }

    [GeneratedRegex(@"^listening 127\.0\.0\.1:(\d+)$")]
    private static partial Regex ListeningLine();
}

// A child process with its own standard input, whose standard output can be awaited while it runs.
internal sealed class ChildProcess : IDisposable
{
    private readonly Process _process;
    private readonly StringBuilder _output = new();
    private readonly StringBuilder _error = new();
    private readonly Task _readers;

    private ChildProcess(Process process)
    {
        _process = process;
        _readers = Task.WhenAll(Pump(process.StandardOutput, _output), Pump(process.StandardError, _error));
    }

    public static ChildProcess Start(string file, IEnumerable<string> arguments, string standardInput = "")
    {
        var start = new ProcessStartInfo(file)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        var child = new ChildProcess(Process.Start(start)!);
        child._process.StandardInput.Write(standardInput);
        child._process.StandardInput.Close();
        return child;
    }

    public void WaitForOutput(string text, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!Read(_output).Contains(text, StringComparison.Ordinal))
        {
            if (watch.Elapsed > timeout || _process.HasExited && !Read(_output).Contains(text, StringComparison.Ordinal))
            {
                throw new TimeoutException($"no \"{text}\" within {timeout}; output:\n{Read(_output)}\nerror:\n{Read(_error)}");
            }

            Thread.Sleep(10);
        }
    }

    public ProcessResult Wait(TimeSpan timeout)
    {
        if (!_process.WaitForExit(timeout))
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit();
            throw new TimeoutException($"process {_process.Id} did not exit within {timeout}");
        }

        _readers.GetAwaiter().GetResult();
        return new ProcessResult(_process.ExitCode, Read(_output), Read(_error));
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit();
            }
        }
        finally
        {
            _process.Dispose();
        }
    }

    private static string Read(StringBuilder text)
    {
        lock (text)
        {
            return text.ToString();
        }
    }

    private static async Task Pump(StreamReader reader, StringBuilder into)
    {
        var buffer = new char[1024];
        int read;
        while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            lock (into)
            {
                into.Append(buffer, 0, read);
            }
        }
    }
}
