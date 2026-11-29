using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Doment.Bench;

/// <summary>The bench's clock, counting from the inner bench's start.</summary>
internal sealed class RunClock : IBenchClock
{
    private readonly MonotonicClock _monotonic = new();
    private readonly long _origin;

    public RunClock() => _origin = _monotonic.NowMicroseconds;

    public long NowMicroseconds => _monotonic.NowMicroseconds - _origin;
}

/// <summary>
/// Routes every node's packets through the router until the run ends, then stops the nodes and writes the report.
/// </summary>
internal sealed class RunLoop : IDisposable
{
    /// <summary>The inner bench's exit code when a node's device could not be read, or a delivery not written to it.</summary>
    public const int DeviceFailed = 7;

    private const int Eintr = 4;
    private const int ReadPollMilliseconds = 20;
    private const long SpinMicroseconds = 200;
    private const int MaxWaitMilliseconds = 2;
    private static readonly string[] UdpCounters = ["RcvbufErrors", "SndbufErrors", "InCsumErrors", "NoPorts"];
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(100);

    private readonly Scenario _scenario;
    private readonly Nodes _nodes;
    private readonly StopRequest _stop;
    private readonly IBenchClock _clock;
    private readonly Router _router;
    private readonly Lock _lock = new();
    private readonly ManualResetEventSlim _wake = new();
    private readonly Dictionary<string, Node> _byName;
    private readonly HashSet<string> _exited = new(StringComparer.Ordinal);
    private readonly HashSet<string> _readEmptyAfterExit = new(StringComparer.Ordinal);
    private volatile bool _done;
    private string? _deviceFailure;
    private bool _loopEnded;

    private RunLoop(Scenario scenario, ulong seed, Nodes nodes, StopRequest stop, IBenchClock clock, ITraceSink sink)
    {
        _scenario = scenario;
        _nodes = nodes;
        _stop = stop;
        _clock = clock;
        _byName = nodes.All.ToDictionary(n => n.Spec.Name, StringComparer.Ordinal);
        _router = new Router(scenario, seed, clock, sink, nodes.All.ToDictionary(n => n.Spec.Name, n => n.Ports));
    }

    /// <summary>
    /// Runs the scenario's started nodes; returns the run's exit code (0, 1 or 3), or <see cref="DeviceFailed"/>.
    /// </summary>
    public static int Run(
        Scenario scenario,
        ulong seed,
        Nodes nodes,
        StopRequest stop,
        IBenchClock clock,
        ReportBuilder report,
        string output
    )
    {
        using var traceFile = new FileStream(Path.Combine(output, "trace.jsonl"), FileMode.CreateNew, FileAccess.Write);
        using var trace = new TraceWriter(traceFile);
        using var loop = new RunLoop(scenario, seed, nodes, stop, clock, new TeeSink(trace, report));
        return loop.Run(report);
    }

    private int Run(ReportBuilder report)
    {
        var readers = _nodes
            .All.Select(n => new Thread(() => ReadDevice(n)) { IsBackground = true, Name = "read " + n.Spec.Name })
            .ToList();
        readers.ForEach(r => r.Start());
        _nodes.Release();

        var timeout = Stopwatch.StartNew();
        bool timedOut = false;
        Stopwatch? drained = null;
        while (true)
        {
            // Exits first, so a packet released for a node reaped during the wait is counted node-exited.
            NoticeExits();
            Deliver();
            if (Volatile.Read(ref _deviceFailure) is not null)
            {
                break;
            }
            if (_stop.IsStopped)
            {
                break;
            }
            if (timeout.Elapsed >= TimeSpan.FromSeconds(_scenario.TimeoutSeconds))
            {
                timedOut = true;
                break;
            }
            if (drained is null && IsDrained())
            {
                drained = Stopwatch.StartNew();
            }
            if (drained is not null && drained.Elapsed >= Settle)
            {
                // A node reaped during the settle has packets the router may not have read yet.
                if (EndIfDrained())
                {
                    break;
                }
                drained = null;
            }
            WaitForWork();
        }

        lock (_lock)
        {
            _loopEnded = true;
            _router.MarkRunEnd();
        }
        var stillRunning = _nodes.All.Where(n => !n.IsReaped).Select(n => n.Spec.Name).ToHashSet(StringComparer.Ordinal);
        _nodes.StopAll();
        _done = true;
        readers.ForEach(r => r.Join());
        if (Volatile.Read(ref _deviceFailure) is { } deviceFailure)
        {
            Console.Error.WriteLine("doment-bench inner: " + deviceFailure);
            return DeviceFailed;
        }

        bool failed = false;
        foreach (Node node in _nodes.All)
        {
            var entry = Entry(node, timedOut && stillRunning.Contains(node.Spec.Name));
            failed |= entry.State == "exited" && entry.ExitCode != 0;
            report.AddNode(entry);
        }
        return _stop.IsStopped || timedOut ? 3
            : failed ? 1
            : 0;
    }

    // Ends the loop in the same lock as the drained check, so no read slips in between and is routed after the end.
    private bool EndIfDrained()
    {
        lock (_lock)
        {
            if (_router.Drained && _exited.All(_readEmptyAfterExit.Contains))
            {
                _loopEnded = true;
                return true;
            }
            return false;
        }
    }

    private bool IsDrained()
    {
        lock (_lock)
        {
            return _router.Drained && _exited.All(_readEmptyAfterExit.Contains);
        }
    }

    private void NoticeExits()
    {
        foreach (Node node in _nodes.All)
        {
            if (node.IsReaped && !_exited.Contains(node.Spec.Name))
            {
                lock (_lock)
                {
                    _router.NodeExited(node.Spec.Name);
                    _exited.Add(node.Spec.Name);
                }
            }
        }
        if (_scenario.Nodes.Where(n => n.Wait).All(n => _exited.Contains(n.Name)))
        {
            lock (_lock)
            {
                _router.MarkRunEnd();
            }
        }
    }

    private void Deliver()
    {
        IReadOnlyList<Delivery> deliveries;
        lock (_lock)
        {
            deliveries = _router.Release();
        }
        foreach (var (name, packet) in deliveries)
        {
            try
            {
                _byName[name].Tun!.Write(packet);
            }
            catch (IOException e)
            {
                // The router has already traced this packet as delivered, so the run cannot go on.
                FailDevice($"writing to node {name}'s device failed: {e.Message}");
                return;
            }
        }
    }

    // Waits until about SpinMicroseconds before the next release, then spins the rest; a read wakes it early.
    private void WaitForWork()
    {
        long? deadline;
        lock (_lock)
        {
            deadline = _router.NextDeadlineMicroseconds;
        }
        long remaining = deadline is null ? long.MaxValue : deadline.Value - _clock.NowMicroseconds;
        if (remaining <= 0)
        {
            return;
        }
        if (remaining > SpinMicroseconds)
        {
            long sleepUs = Math.Min(remaining - SpinMicroseconds, MaxWaitMilliseconds * 1000L);
            _wake.Wait(TimeSpan.FromMicroseconds(sleepUs));
            _wake.Reset();
            return;
        }
        var spin = new SpinWait();
        while (_clock.NowMicroseconds < deadline && !_wake.IsSet)
        {
            spin.SpinOnce(sleep1Threshold: -1);
        }
        _wake.Reset();
    }

    private unsafe void ReadDevice(Node node)
    {
        var tun = node.Tun!;
        byte[] buffer = new byte[65536];
        var pollFd = new Native.PollFd { Fd = (int)tun.Handle.DangerousGetHandle(), Events = Native.PollIn };
        while (!_done)
        {
            bool exitedBefore = node.IsReaped;
            pollFd.Revents = 0;
            int ready = Native.poll(&pollFd, 1, ReadPollMilliseconds);
            if (ready > 0)
            {
                int n;
                try
                {
                    n = tun.Read(buffer);
                }
                catch (IOException e)
                {
                    // Every later packet from this node would go unread and untraced, so the run cannot go on.
                    FailDevice($"reading node {node.Spec.Name}'s device failed: {e.Message}");
                    return;
                }
                lock (_lock)
                {
                    if (exitedBefore && !_loopEnded)
                    {
                        // The main loop may not have noticed the exit yet. Marked exited, the read is not dropped as
                        // run-ended; once the loop has ended, a reaped node's read can still be.
                        _router.NodeExited(node.Spec.Name);
                    }
                    _router.Read(node.Spec.Name, buffer[..n]);
                }
                _wake.Set();
            }
            else if (ready == -1 && Marshal.GetLastPInvokeError() is int errno && errno != Eintr)
            {
                FailDevice($"polling node {node.Spec.Name}'s device failed: {new Win32Exception(errno).Message}");
                return;
            }
            else if (ready == 0 && exitedBefore)
            {
                lock (_lock)
                {
                    _readEmptyAfterExit.Add(node.Spec.Name);
                }
            }
        }
    }

    private void FailDevice(string message)
    {
        _ = Interlocked.CompareExchange(ref _deviceFailure, message, null);
        _wake.Set();
    }

    public void Dispose() => _wake.Dispose();

    private static NodeReport Entry(Node node, bool runningAtTimeout)
    {
        string state =
            runningAtTimeout ? "running-at-timeout"
            : node.Stopped ? "stopped"
            : "exited";
        int? exitCode = null;
        if (state == "exited" && node.Status is int status)
        {
            exitCode =
                Native.Signaled(status, out int signal) ? 128 + signal
                : Native.Exited(status, out int code) ? code
                : null;
        }
        return new NodeReport(node.Spec.Name, state, exitCode, node.StartUs, node.EndUs, Counters(node));
    }

    private static NodeCounters? Counters(Node node)
    {
        string ns = node.NamespacePath!;
        string? link = Capture(
            ["nsenter", "--net=" + ns, "--", "ip", "-s", "link", "show", node.Tun!.Name],
            out string? linkCause
        );
        string? snmp = Capture(["nsenter", "--net=" + ns, "--", "cat", "/proc/net/snmp"], out string? snmpCause);
        long? dropped = link is null ? null : Column(link, "TX:", "dropped");
        long?[] udp = [.. UdpCounters.Select(c => snmp is null ? null : Column(snmp, "Udp:", c))];
        if (dropped is null || udp.Any(v => v is null))
        {
            string cause = linkCause ?? snmpCause ?? "a counter is missing from the command output";
            Console.Error.WriteLine($"doment-bench inner: could not read node {node.Spec.Name}'s counters: {cause}");
            return null;
        }
        return new NodeCounters(dropped.Value, udp[0]!.Value, udp[1]!.Value, udp[2]!.Value, udp[3]!.Value);
    }

    // Both `ip -s link` and /proc/net/snmp print a header line of column names followed by a line of values.
    private static long? Column(string text, string label, string column)
    {
        string[] lines = text.Split('\n');
        for (int i = 0; i + 1 < lines.Length; i++)
        {
            string[] header = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (header.Length == 0 || header[0] != label)
            {
                continue;
            }
            int index = Array.IndexOf(header, column);
            if (index < 0)
            {
                continue;
            }
            string[] values = lines[i + 1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int offset = values.Length > 0 && values[0] == label ? 0 : 1;
            int at = index - offset;
            if (
                at >= 0
                && at < values.Length
                && long.TryParse(values[at], NumberStyles.None, CultureInfo.InvariantCulture, out long value)
            )
            {
                return value;
            }
        }
        return null;
    }

    private static string? Capture(List<string> argv, out string? cause)
    {
        try
        {
            var (code, stdout, stderr) = Native.Capture(argv, TimeSpan.FromSeconds(30));
            if (code == 0)
            {
                cause = null;
                return stdout;
            }
            string status = code is null
                ? "ran out of 30 s and was killed"
                : "exited " + code.Value.ToString(CultureInfo.InvariantCulture);
            string? first = stderr
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            cause = $"{Launch.Quote(argv)} {status}{(first is null ? "" : ": " + first)}";
            return null;
        }
        catch (Win32Exception e)
        {
            cause = $"{Launch.Quote(argv)}: {e.Message}";
            return null;
        }
    }
}
