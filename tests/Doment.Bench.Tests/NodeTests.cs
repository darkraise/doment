using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Doment.Bench.Tests;

[Collection("EndToEnd")]
public sealed class NodeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("node-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void TwentyNodesStartWithNetworkUp()
    {
        const string script =
            "ip -o addr show; ip -o link show lo; grep ^Sig /proc/self/status; grep ^SigIgn /proc/$PPID/status; "
            + "cat /proc/sys/net/ipv4/ip_local_port_range; echo \"mark=$MARK node=$DOMENT_BENCH_NODE\"";
        var nodes = Enumerable
            .Range(0, 20)
            .Select(i => new
            {
                name = "n" + i.ToString(CultureInfo.InvariantCulture),
                network = "lan",
                address = "10.0.0." + (i + 2).ToString(CultureInfo.InvariantCulture),
                command = new[] { "sh", "-c", script },
                env = new Dictionary<string, string> { ["MARK"] = "n" + i.ToString(CultureInfo.InvariantCulture) },
                wait = true,
            });
        using var run = BenchRun.Execute(
            Json(new { networks = new[] { new { name = "lan", subnet = "10.0.0.0/24" } }, nodes }),
            [],
            timeout: TimeSpan.FromSeconds(120),
            ignoreInterrupts: true
        );
        string output = run.Out;

        run.AssertExit(0);
        for (int i = 0; i < 20; i++)
        {
            string name = "n" + i.ToString(CultureInfo.InvariantCulture);
            string[] log = File.ReadAllLines(Path.Combine(output, "nodes", name + ".log"));
            string address = "10.0.0." + (i + 2).ToString(CultureInfo.InvariantCulture);
            Assert.Contains(
                log,
                l => l.Contains("tun", StringComparison.Ordinal) && l.Contains($"inet {address}/24", StringComparison.Ordinal)
            );
            Assert.Contains(
                log,
                l => l.Contains(": lo:", StringComparison.Ordinal) && l.Contains("UP", StringComparison.Ordinal)
            );
            Assert.Contains("SigIgn:\t0000000000000000", log);
            Assert.Contains("SigBlk:\t0000000000000000", log);
            Assert.Contains("32768\t60999", log);
            Assert.Contains($"mark={name} node={name}", log);
            string parent = log.Last(l => l.StartsWith("SigIgn:", StringComparison.Ordinal))["SigIgn:".Length..].Trim();
            ulong ignored = ulong.Parse(parent, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            Assert.True((ignored & 0x6) == 0x6, $"the inner bench's SigIgn is {parent}: SIGINT and SIGQUIT were not ignored");
        }
    }

    [Fact]
    public void ClockOffsetShiftsMonotonic()
    {
        var shifted = S.Node("shifted", "lan", "10.0.0.2", ["cat", "/proc/self/timens_offsets"], wait: true);
        shifted["clockOffsetSeconds"] = 5;
        var plain = S.Node("plain", "lan", "10.0.0.3", ["cat", "/proc/self/timens_offsets"], wait: true);
        using var run = BenchRun.Execute(
            S.Scenario(new JsonArray(S.Net("lan", "10.0.0.0/24")), new JsonArray(shifted, plain)),
            [],
            timeout: TimeSpan.FromSeconds(120)
        );

        run.AssertExit(0);
        Assert.Contains(File.ReadAllLines(Path.Combine(run.Out, "nodes", "shifted.log")), MonotonicOffset("5"));
        Assert.Contains(File.ReadAllLines(Path.Combine(run.Out, "nodes", "plain.log")), MonotonicOffset("0"));
    }

    [Fact]
    public void SetupFailureExitsFive()
    {
        string bin = Directory.CreateDirectory(Path.Combine(_dir, "bin")).FullName;
        string realIp = Which("ip");
        string standIn = Path.Combine(bin, "ip");
        File.WriteAllText(
            standIn,
            "#!/usr/bin/env bash\n"
                + "if [[ ${1:-} == addr && ${2:-} == add ]]; then echo 'stand-in ip refuses addr add' >&2; exit 2; fi\n"
                + $"exec {realIp} \"$@\"\n"
        );
        using (var chmod = Process.Start("chmod", ["+x", standIn]))
        {
            Assert.True(chmod.WaitForExit(10_000) && chmod.ExitCode == 0, "chmod +x on the stand-in ip failed");
        }
        var env = new Dictionary<string, string?> { ["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH") };
        var scenario = new
        {
            networks = new[] { new { name = "lan", subnet = "10.0.0.0/24" } },
            nodes = new[]
            {
                new
                {
                    name = "a",
                    network = "lan",
                    address = "10.0.0.2",
                    command = new[] { "sleep", "30" },
                    wait = true,
                },
            },
        };

        using var run = BenchRun.Execute(Json(scenario), [], environment: env);
        var result = run.Result;

        run.AssertExit(5);
        foreach (string expected in new[] { "node a", "address", "ip addr add 10.0.0.2/24", "stand-in ip refuses addr add" })
        {
            Assert.Contains(expected, result.StandardError, StringComparison.Ordinal);
        }
        Assert.Equal(5, run.Report.GetProperty("exitCode").GetInt32());
        var failure = run.Report.GetProperty("setupFailure");
        Assert.Equal("a", failure.GetProperty("node").GetString());
        Assert.Equal("address", failure.GetProperty("step").GetString());
        Assert.Contains("ip addr add 10.0.0.2/24", failure.GetProperty("command").GetString(), StringComparison.Ordinal);
        Assert.Contains("stand-in ip refuses addr add", failure.GetProperty("stderr").GetString(), StringComparison.Ordinal);
    }

    private static Predicate<string> MonotonicOffset(string seconds) =>
        l => Regex.IsMatch(l, $@"^monotonic\s+{seconds}\s+0$", RegexOptions.None, TimeSpan.FromSeconds(1));

    private static JsonObject Json(object scenario) => JsonNode.Parse(JsonSerializer.Serialize(scenario))!.AsObject();

    private static string Which(string command) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d, command))
            .First(File.Exists);
}
