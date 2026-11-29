using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Doment.Bench;

internal sealed record SetupFailure(string Node, string Step, string Command, string Stderr);

/// <summary>A started node: its process, its held network namespace and its TUN device.</summary>
internal sealed class Node : IDisposable
{
    private const int Eintr = 4;
    private readonly ManualResetEventSlim _reaped = new();
    private SafeFileHandle? _stdin;

    public Node(NodeSpec spec, int pid, long startUs, SafeFileHandle stdin)
    {
        Spec = spec;
        Pid = pid;
        StartUs = startUs;
        _stdin = stdin;
    }

    public NodeSpec Spec { get; }

    public int Pid { get; }

    public long StartUs { get; }

    public SafeFileHandle? Namespace { get; set; }

    public string? NamespacePath { get; set; }

    public Tun? Tun { get; set; }

    public PortRange Ports { get; set; } = PortRange.Default;

    public bool IsReaped => _reaped.IsSet;

    /// <summary>The raw wait status, or null when <c>waitpid</c> failed; valid once <see cref="IsReaped"/>.</summary>
    public int? Status { get; private set; }

    public long? EndUs { get; private set; }

    /// <summary>True once the bench has sent the node SIGTERM to stop it.</summary>
    public bool Stopped { get; private set; }

    public void StartReaper(IBenchClock clock)
    {
        var reaper = new Thread(() => Reap(clock)) { IsBackground = true, Name = "reap " + Spec.Name };
        reaper.Start();
    }

    /// <summary>Lets the node's command start: its wrapper is blocked reading one line.</summary>
    public void Release()
    {
        using var stdin = _stdin;
        _stdin = null;
        if (stdin is not null)
        {
            using var stream = new FileStream(stdin, FileAccess.Write, 1);
            try
            {
                stream.Write("\n"u8);
            }
            catch (IOException)
            {
                // The wrapper has already exited; its reaped status reports that.
            }
        }
    }

    public void Terminate()
    {
        if (!IsReaped)
        {
            Stopped = true;
            _ = Native.kill(Pid, Native.SigTerm);
        }
    }

    public void Kill()
    {
        if (!IsReaped)
        {
            _ = Native.kill(Pid, Native.SigKill);
        }
    }

    public bool WaitReaped(TimeSpan timeout) => _reaped.Wait(timeout);

    private unsafe void Reap(IBenchClock clock)
    {
        int status;
        int reaped;
        do
        {
            reaped = Native.waitpid(Pid, &status, 0);
        } while (reaped == -1 && Marshal.GetLastPInvokeError() == Eintr);
        if (reaped == Pid)
        {
            Status = status;
        }
        else
        {
            int errno = Marshal.GetLastPInvokeError();
            Console.Error.WriteLine(
                $"doment-bench inner: waitpid on node {Spec.Name} ({Pid}) failed: {new Win32Exception(errno).Message}"
            );
        }
        EndUs = clock.NowMicroseconds;
        _reaped.Set();
    }

    public void Dispose()
    {
        _stdin?.Dispose();
        Tun?.Dispose();
        Namespace?.Dispose();
    }
}

/// <summary>Starts the scenario's nodes, each in a network namespace of its own behind a TUN device.</summary>
internal sealed class Nodes : IDisposable
{
    private const int Mtu = 1500;

    // The kernel drops a node's outgoing packets once its device's queue is full; the default 500 packets cover
    // only about 50 ms of a run-loop reader stall at 10,000 packets per second, which a loaded host does reach.
    private const int TxQueueLength = 10_000;
    private static readonly TimeSpan NamespaceWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(2);
    private readonly List<Node> _started = [];

    public IReadOnlyList<Node> All => _started;

    public SetupFailure? Failure { get; private set; }

    /// <summary>Sets up every node in scenario order; stops at the first failing step.</summary>
    public static Nodes Start(Scenario scenario, string output, IBenchClock clock)
    {
        var nodes = new Nodes();
        string ownNamespace = new FileInfo("/proc/self/ns/net").LinkTarget ?? string.Empty;
        for (int i = 0; i < scenario.Nodes.Count && nodes.Failure is null; i++)
        {
            NodeSpec spec = scenario.Nodes[i];
            var network = scenario.Networks.First(n => n.Name == spec.Network);
            nodes.Failure = nodes.SetUp(
                spec,
                network,
                "tun" + i.ToString(CultureInfo.InvariantCulture),
                output,
                ownNamespace,
                clock
            );
        }
        return nodes;
    }

    public void Release()
    {
        foreach (Node node in _started)
        {
            node.Release();
        }
    }

    /// <summary>
    /// SIGTERM to every node still running, up to 2 s for each to be reaped, then SIGKILL to the rest.
    /// </summary>
    public void StopAll()
    {
        foreach (Node node in _started)
        {
            node.Terminate();
        }
        var grace = Stopwatch.StartNew();
        foreach (Node node in _started)
        {
            TimeSpan left = StopGrace - grace.Elapsed;
            if (!node.WaitReaped(left > TimeSpan.Zero ? left : TimeSpan.Zero))
            {
                node.Kill();
            }
        }
        foreach (Node node in _started)
        {
            node.WaitReaped(Timeout.InfiniteTimeSpan);
        }
    }

    public void Dispose() => _started.ForEach(n => n.Dispose());

    private unsafe SetupFailure? SetUp(
        NodeSpec spec,
        NetworkSpec network,
        string device,
        string output,
        string ownNamespace,
        IBenchClock clock
    )
    {
        string directory = Path.Combine(output, "nodes", spec.Name);
        string logPath = Path.Combine(output, "nodes", spec.Name + ".log");
        List<string> argv =
        [
            "unshare",
            "--net",
            .. spec.ClockOffsetSeconds == 0
                ? (string[])[]
                : ["--time", "--monotonic", spec.ClockOffsetSeconds.ToString(CultureInfo.InvariantCulture)],
            "--",
            "sh",
            "-c",
            "read _; exec \"$@\"",
            "sh",
            .. Command(spec.Command),
        ];

        int* fds = stackalloc int[2];
        Node node;
        try
        {
            Directory.CreateDirectory(directory);
            using var log = File.OpenHandle(logPath, FileMode.CreateNew, FileAccess.Write);
            if (Native.pipe2(fds, Native.OCloexec) != 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                throw new Win32Exception(errno, "pipe2 failed: " + new Win32Exception(errno).Message);
            }
            using var stdinRead = new SafeFileHandle(fds[0], ownsHandle: true);
            var stdinWrite = new SafeFileHandle(fds[1], ownsHandle: true);
            int logFd = (int)log.DangerousGetHandle();
            int pid;
            try
            {
                pid = Native.Spawn(
                    argv,
                    NodeEnvironment(spec),
                    [(fds[0], 0), (logFd, 1), (logFd, 2)],
                    defaultSignals: true,
                    directory
                );
            }
            catch
            {
                stdinWrite.Dispose();
                throw;
            }
            node = new Node(spec, pid, clock.NowMicroseconds, stdinWrite);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new SetupFailure(spec.Name, "spawn", Launch.Quote(argv), e.Message);
        }
        _started.Add(node);
        node.StartReaper(clock);

        var failure = HoldNamespace(node, ownNamespace, logPath);
        if (failure is not null)
        {
            return failure;
        }
        try
        {
            node.Tun = Tun.Create(Prerequisites.TunPath, device);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new SetupFailure(spec.Name, "tun", $"open {Prerequisites.TunPath} and TUNSETIFF {device}", e.Message);
        }

        string ns = node.NamespacePath!;
        string address = $"{spec.Address}/{network.Subnet.PrefixLength.ToString(CultureInfo.InvariantCulture)}";
        // A kernel booted with ipv6.disable=1 has no /proc/sys/net/ipv6, and then there is no IPv6 to turn off.
        string disableIpv6 =
            "[ ! -d /proc/sys/net/ipv6 ] || { "
            + string.Join(
                " && ",
                new[] { "all", "default", device }.Select(c => $"echo 1 > /proc/sys/net/ipv6/conf/{c}/disable_ipv6")
            )
            + "; }";
        (string Step, List<string> Argv)[] steps =
        [
            ("move", ["ip", "link", "set", device, "netns", ns]),
            ("check", [.. In(ns), "ip", "link", "show", device]),
            ("ipv6", [.. In(ns), "sh", "-c", disableIpv6]),
            ("address", [.. In(ns), "ip", "addr", "add", address, "dev", device]),
            (
                "mtu",
                [
                    .. In(ns),
                    "ip",
                    "link",
                    "set",
                    device,
                    "mtu",
                    Mtu.ToString(CultureInfo.InvariantCulture),
                    "txqueuelen",
                    TxQueueLength.ToString(CultureInfo.InvariantCulture),
                ]
            ),
            ("link", [.. In(ns), "ip", "link", "set", device, "up"]),
            ("route", [.. In(ns), "ip", "route", "add", "default", "dev", device]),
            ("loopback", [.. In(ns), "ip", "link", "set", "lo", "up"]),
        ];
        foreach (var (step, command) in steps)
        {
            failure = Run(spec.Name, step, command, out _);
            if (failure is not null)
            {
                return failure;
            }
        }

        List<string> range = [.. In(ns), "cat", "/proc/sys/net/ipv4/ip_local_port_range"];
        failure = Run(spec.Name, "ports", range, out string text);
        if (failure is not null)
        {
            return failure;
        }
        string[] bounds = text.Split((char[])['\t', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (
            bounds.Length != 2
            || !int.TryParse(bounds[0], NumberStyles.None, CultureInfo.InvariantCulture, out int low)
            || !int.TryParse(bounds[1], NumberStyles.None, CultureInfo.InvariantCulture, out int high)
        )
        {
            return new SetupFailure(spec.Name, "ports", Launch.Quote(range), $"unexpected output: {text.Trim()}");
        }
        node.Ports = new PortRange(low, high);
        return null;
    }

    private static SetupFailure? HoldNamespace(Node node, string ownNamespace, string logPath)
    {
        string path = $"/proc/{node.Pid.ToString(CultureInfo.InvariantCulture)}/ns/net";
        var waited = Stopwatch.StartNew();
        while (true)
        {
            if (node.IsReaped)
            {
                // The node's command waits on stdin until setup ends, so the log holds only unshare's own errors.
                string stderr = ReadLog(logPath);
                return new SetupFailure(
                    node.Spec.Name,
                    "namespace",
                    "unshare --net",
                    stderr.Length > 0 ? stderr : "the node's process exited before it entered a network namespace of its own"
                );
            }
            string? target = null;
            try
            {
                target = new FileInfo(path).LinkTarget;
            }
            catch (IOException) { }
            if (target is not null && target != ownNamespace)
            {
                break;
            }
            if (waited.Elapsed >= NamespaceWait)
            {
                return new SetupFailure(
                    node.Spec.Name,
                    "namespace",
                    "unshare --net",
                    $"the node's process did not enter a network namespace of its own within {NamespaceWait.TotalSeconds} s"
                );
            }
            Thread.Sleep(2);
        }
        try
        {
            node.Namespace = File.OpenHandle(path, FileMode.Open, FileAccess.Read);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new SetupFailure(node.Spec.Name, "namespace", "open " + path, e.Message);
        }
        // .NET opens files close-on-exec, so later commands reach the namespace through this process's fd.
        node.NamespacePath =
            $"/proc/{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}/fd/{node.Namespace.DangerousGetHandle().ToString(CultureInfo.InvariantCulture)}";
        return null;
    }

    private static string ReadLog(string path)
    {
        try
        {
            return File.ReadAllText(path).Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static List<string> In(string ns) => ["nsenter", "--net=" + ns, "--"];

    private static List<string> Command(IReadOnlyList<string> command) =>
        command[0] == "probe" ? [.. Launch.Self(), "probe", .. command.Skip(1)] : [.. command];

    private static List<string> NodeEnvironment(NodeSpec spec)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string entry in Native.CurrentEnvironment())
        {
            int equals = entry.IndexOf('=', StringComparison.Ordinal);
            variables[entry[..equals]] = entry[(equals + 1)..];
        }
        variables["DOMENT_BENCH_NODE"] = spec.Name;
        foreach (var (name, value) in spec.Env)
        {
            variables[name] = value;
        }
        return [.. variables.Select(v => v.Key + "=" + v.Value)];
    }

    private static SetupFailure? Run(string node, string step, List<string> argv, out string stdout)
    {
        stdout = string.Empty;
        // Native.Capture, not System.Diagnostics.Process: the runtime's SIGCHLD handling reaped node processes
        // while Process children existed, so each node's waitpid failed with ECHILD.
        (int? Code, string Stdout, string Stderr) result;
        try
        {
            result = Native.Capture(argv, CommandTimeout);
        }
        catch (Win32Exception e)
        {
            return new SetupFailure(node, step, Launch.Quote(argv), e.Message);
        }
        stdout = result.Stdout;
        string stderr = result.Stderr.Trim();
        return result.Code switch
        {
            0 => null,
            null => new SetupFailure(node, step, Launch.Quote(argv), $"did not exit within {CommandTimeout.TotalSeconds} s"),
            int code => new SetupFailure(
                node,
                step,
                Launch.Quote(argv),
                stderr.Length > 0 ? stderr : "exited " + code.ToString(CultureInfo.InvariantCulture)
            ),
        };
    }
}
