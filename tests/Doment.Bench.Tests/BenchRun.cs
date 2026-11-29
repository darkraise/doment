using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Doment.Bench.Tests;

/// <summary>
/// Writes a scenario, runs the bench on it, and checks after every run that no process carrying the run's marker
/// is alive, that the test's namespace has the same interfaces (A13), and that the trace holds no fate outside
/// <c>delivered</c>, <c>node-exited</c>, <c>run-ended</c>, port-less <c>unsupported</c> and the fates the test
/// provokes (A24).
/// </summary>
internal sealed partial class BenchRun : IDisposable
{
    public const string MarkerName = "DOMENT_BENCH_TEST_MARK";
    private static readonly string[] AlwaysAllowed = ["delivered", "node-exited", "run-ended"];
    private static readonly TimeSpan TeardownLimit = TimeSpan.FromSeconds(5);

    private Stopwatch? _signaled;

    private BenchRun(string dir)
    {
        Dir = dir;
        Out = Path.Combine(dir, "out");
    }

    public string Dir { get; }

    public string Out { get; }

    public string Marker { get; } = Guid.NewGuid().ToString("N");

    public BenchResult Result { get; private set; } = new(-1, string.Empty, string.Empty);

    public List<JsonElement> Trace { get; } = [];

    public JsonElement Report { get; private set; }

    public static BenchRun Execute(
        JsonObject scenario,
        IEnumerable<string> provoked,
        ulong? seed = null,
        IReadOnlyDictionary<string, string?>? environment = null,
        TimeSpan? timeout = null,
        bool ignoreInterrupts = false,
        Action<BenchRun, RunningBench>? during = null,
        bool ignoreChildSignal = false
    )
    {
        var run = new BenchRun(Directory.CreateTempSubdirectory("bench-run-").FullName);
        string scenarioPath = Path.Combine(run.Dir, "scenario.json");
        File.WriteAllText(scenarioPath, scenario.ToJsonString());
        var env = new Dictionary<string, string?>(environment ?? new Dictionary<string, string?>()) { [MarkerName] = run.Marker };
        List<string> args = ["run", scenarioPath, "--out", run.Out];
        if (seed is not null)
        {
            args.AddRange(["--seed", seed.Value.ToString(CultureInfo.InvariantCulture)]);
        }

        string[] linksBefore = Links();
        using (
            var bench = BenchProcess.Start(args, env, timeout ?? TimeSpan.FromSeconds(90), ignoreInterrupts, ignoreChildSignal)
        )
        {
            during?.Invoke(run, bench);
            if (run._signaled is { } signaled)
            {
                run.AssertNoMarkedProcess(signaled, "the signal");
                Assert.Equal(linksBefore, Links());
            }
            run.Result = bench.Wait();
        }

        run.AssertNoMarkedProcess(Stopwatch.StartNew(), "the bench's exit");
        Assert.Equal(linksBefore, Links());
        string tracePath = Path.Combine(run.Out, "trace.jsonl");
        if (File.Exists(tracePath))
        {
            foreach (string line in File.ReadLines(tracePath))
            {
                run.Trace.Add(JsonDocument.Parse(line).RootElement.Clone());
            }
            var unexpected = run.Packets().Where(p => !Allowed(p, provoked)).ToList();
            Assert.True(unexpected.Count == 0, "unexpected fates: " + string.Join('\n', unexpected.Take(5)));
        }
        string reportPath = Path.Combine(run.Out, "report.json");
        if (File.Exists(reportPath))
        {
            run.Report = JsonDocument.Parse(File.ReadAllText(reportPath)).RootElement.Clone();
        }
        return run;
    }

    // A port-less unsupported line is ICMP or a later fragment: a node's kernel answers a datagram that reaches a
    // closed port with an ICMP error, as for a receiver whose socket closed before the bench reaped it (A24,
    // amendment A13).
    public static bool Allowed(JsonElement packet, IEnumerable<string> provoked)
    {
        string fate = packet.GetProperty("fate").GetString()!;
        return AlwaysAllowed.Contains(fate)
            || provoked.Contains(fate)
            || (fate == "unsupported" && !packet.TryGetProperty("seq", out _));
    }

    public IEnumerable<JsonElement> Packets() => Trace.Where(t => t.TryGetProperty("fate", out _));

    public IEnumerable<JsonElement> Packets(string queue, string fate) =>
        Packets().Where(p => p.GetProperty("queue").GetString() == queue && p.GetProperty("fate").GetString() == fate);

    public JsonElement ReportNode(string name) =>
        Report.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("name").GetString() == name);

    public JsonElement ReportQueue(string queue) =>
        Report.GetProperty("queues").EnumerateArray().Single(n => n.GetProperty("queue").GetString() == queue);

    public string[][] Tsv(string node, string file)
    {
        string path = Path.Combine(Out, "nodes", node, file);
        return File.Exists(path)
            ? [.. File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t'))]
            : [];
    }

    public string Log(string node) => File.ReadAllText(Path.Combine(Out, "nodes", node + ".log"));

    public void AssertExit(int expected) =>
        Assert.True(Result.ExitCode == expected, $"exit {Result.ExitCode}, expected {expected}\n{Result.StandardError}");

    public List<int> Marked()
    {
        string needle = MarkerName + "=" + Marker;
        List<int> pids = [];
        foreach (string dir in Directory.EnumerateDirectories("/proc"))
        {
            if (
                int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out int pid)
                && ReadProc(pid, "environ").Split('\0').Contains(needle)
            )
            {
                pids.Add(pid);
            }
        }
        return pids;
    }

    public static string ReadProc(int pid, string file)
    {
        try
        {
            return Encoding.UTF8.GetString(File.ReadAllBytes($"/proc/{pid}/{file}"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    /// <summary>Sends a signal to the outer bench; the run's teardown checks must then hold within 5 s of it.</summary>
    public void Signal(RunningBench bench, string signal)
    {
        _signaled = Stopwatch.StartNew();
        bench.Signal(signal);
    }

    public void Dispose() => Directory.Delete(Dir, recursive: true);

    private void AssertNoMarkedProcess(Stopwatch since, string after)
    {
        List<int> marked;
        while ((marked = Marked()).Count > 0 && since.Elapsed < TeardownLimit)
        {
            Thread.Sleep(50);
        }
        Assert.True(
            marked.Count == 0,
            $"processes carrying the run's marker are alive {TeardownLimit.TotalSeconds} s after {after}: "
                + string.Join(' ', marked)
        );
    }

    private static string[] Links()
    {
        var info = new ProcessStartInfo("ip") { RedirectStandardOutput = true, UseShellExecute = false };
        info.ArgumentList.Add("-o");
        info.ArgumentList.Add("link");
        using var ip = Process.Start(info) ?? throw new InvalidOperationException("ip did not start");
        string text = ip.StandardOutput.ReadToEnd();
        Assert.True(ip.WaitForExit(10_000), "ip -o link did not exit within 10 s");
        // Only the bench's own device names: other processes on the host add and remove links of their own (Docker's
        // veth pairs and bridges) during a run.
        return
        [
            .. text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Split(':')[1].Trim())
                .Where(name => BenchDeviceName().IsMatch(name))
                .Order(StringComparer.Ordinal),
        ];
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^tun[0-9]+$")]
    private static partial System.Text.RegularExpressions.Regex BenchDeviceName();
}

/// <summary>Builds scenario JSON for the end-to-end tests.</summary>
internal static class S
{
    public static JsonObject Scenario(JsonArray networks, JsonArray nodes, JsonArray? nats = null, int? timeoutSeconds = null)
    {
        var o = new JsonObject { ["networks"] = networks, ["nodes"] = nodes };
        if (nats is not null)
        {
            o["nats"] = nats;
        }
        if (timeoutSeconds is not null)
        {
            o["timeoutSeconds"] = timeoutSeconds;
        }
        return o;
    }

    public static JsonObject Net(string name, string subnet) => new() { ["name"] = name, ["subnet"] = subnet };

    public static JsonObject Node(
        string name,
        string network,
        string address,
        string[] command,
        bool wait = false,
        JsonObject? up = null,
        JsonObject? down = null,
        JsonObject? env = null
    )
    {
        var o = new JsonObject
        {
            ["name"] = name,
            ["network"] = network,
            ["address"] = address,
            ["command"] = new JsonArray([.. command.Select(c => JsonValue.Create(c))]),
            ["wait"] = wait,
        };
        if (up is not null)
        {
            o["up"] = up;
        }
        if (down is not null)
        {
            o["down"] = down;
        }
        if (env is not null)
        {
            o["env"] = env;
        }
        return o;
    }

    public static JsonObject Profile(
        double? delayMs = null,
        double? jitterMs = null,
        double? lossPercent = null,
        long? rateKbps = null
    )
    {
        var o = new JsonObject();
        if (delayMs is not null)
        {
            o["delayMs"] = delayMs;
        }
        if (jitterMs is not null)
        {
            o["jitterMs"] = jitterMs;
        }
        if (lossPercent is not null)
        {
            o["lossPercent"] = lossPercent;
        }
        if (rateKbps is not null)
        {
            o["rateKbps"] = rateKbps;
        }
        return o;
    }

    public static string[] Receiver(int port = 4000) => ["probe", "recv", "--port", P(port), "--out", "r.tsv"];

    // Runs a probe command once the receiver node's r.tsv exists: probe recv creates it right after binding its port,
    // and a datagram that reaches the port before the bind comes back as an ICMP port unreachable, which the router
    // traces as unsupported. The node needs H and D in its env.
    public static string[] AfterBind(string receiver, string[] probe) =>
        [
            "sh",
            "-c",
            $"i=0; until [ -e ../{receiver}/r.tsv ]; do i=$((i + 1)); [ \"$i\" -ge 1000 ] && exit 9; sleep 0.01; done; exec \"$H\" \"$D\" \"$@\"",
            "sh",
            .. probe,
        ];

    public static JsonObject Binaries() => new() { ["H"] = BenchProcess.DotnetHost(), ["D"] = BenchProcess.BenchDll };

    public static string[] Sender(string to, int count, int intervalUs, params string[] extra) =>
        ["probe", "send", "--to", to, "--count", P(count), "--interval-us", P(intervalUs), "--out", "s.tsv", .. extra];

    public static string P(long n) => n.ToString(CultureInfo.InvariantCulture);
}
