using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Doment.Bench.Tests;

[Collection("EndToEnd")]
public sealed class NodeTests : IDisposable
{
    private const string MarkerName = "DOMENT_BENCH_TEST_MARK";
    private readonly string _dir = Directory.CreateTempSubdirectory("node-tests-").FullName;
    private readonly string _marker = Guid.NewGuid().ToString("N");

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
        string output = Path.Combine(_dir, "out");

        var result = BenchProcess.Run(
            ["run", Scenario(new { networks = new[] { new { name = "lan", subnet = "10.0.0.0/24" } }, nodes }), "--out", output],
            Env(),
            TimeSpan.FromSeconds(120),
            ignoreInterrupts: true
        );

        Assert.True(result.ExitCode == 0, result.StandardError);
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
        AssertNoMarkedProcess();
    }

    [Fact]
    public void ProbeCommandRuns()
    {
        string output = Path.Combine(_dir, "out");
        var scenario = new
        {
            networks = new[] { new { name = "lan", subnet = "10.0.0.0/24" } },
            nodes = new[]
            {
                new
                {
                    name = "sender",
                    network = "lan",
                    address = "10.0.0.2",
                    command = new[] { "probe", "send", "--to", "10.0.0.9:4000", "--count", "1", "--out", "s.tsv" },
                    wait = true,
                },
            },
        };

        var result = BenchProcess.Run(["run", Scenario(scenario), "--out", output], Env(), TimeSpan.FromSeconds(60));

        Assert.True(result.ExitCode == 0, result.StandardError);
        string[] lines = File.ReadAllLines(Path.Combine(output, "nodes", "sender", "s.tsv"));
        Assert.Single(lines);
        Assert.StartsWith("sent\t0\t", lines[0], StringComparison.Ordinal);
        AssertNoMarkedProcess();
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
        var env = Env();
        env["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH");
        string output = Path.Combine(_dir, "out");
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

        var result = BenchProcess.Run(["run", Scenario(scenario), "--out", output], env, TimeSpan.FromSeconds(60));

        Assert.Equal(5, result.ExitCode);
        foreach (string expected in new[] { "node a", "address", "ip addr add 10.0.0.2/24", "stand-in ip refuses addr add" })
        {
            Assert.Contains(expected, result.StandardError, StringComparison.Ordinal);
        }
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "report.json")));
        Assert.Equal(5, report.RootElement.GetProperty("exitCode").GetInt32());
        var failure = report.RootElement.GetProperty("setupFailure");
        Assert.Equal("a", failure.GetProperty("node").GetString());
        Assert.Equal("address", failure.GetProperty("step").GetString());
        Assert.Contains("ip addr add 10.0.0.2/24", failure.GetProperty("command").GetString(), StringComparison.Ordinal);
        Assert.Contains("stand-in ip refuses addr add", failure.GetProperty("stderr").GetString(), StringComparison.Ordinal);
        AssertNoMarkedProcess();
    }

    private Dictionary<string, string?> Env() => new() { [MarkerName] = _marker };

    private string Scenario(object scenario)
    {
        string path = Path.Combine(_dir, "scenario.json");
        File.WriteAllText(path, JsonSerializer.Serialize(scenario));
        return path;
    }

    private void AssertNoMarkedProcess()
    {
        string needle = MarkerName + "=" + _marker;
        var waited = Stopwatch.StartNew();
        List<int> marked;
        do
        {
            marked = [];
            foreach (string dir in Directory.EnumerateDirectories("/proc"))
            {
                if (
                    int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out int pid)
                    && Environ(pid).Contains(needle)
                )
                {
                    marked.Add(pid);
                }
            }
            if (marked.Count > 0)
            {
                Thread.Sleep(50);
            }
        } while (marked.Count > 0 && waited.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Empty(marked);
    }

    private static string[] Environ(int pid)
    {
        try
        {
            return Encoding.UTF8.GetString(File.ReadAllBytes($"/proc/{pid}/environ")).Split('\0');
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string Which(string command) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d, command))
            .First(File.Exists);
}
