using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Doment.Bench.Tests;

[CollectionDefinition("EndToEnd", DisableParallelization = true)]
public sealed class EndToEndGroup;

[Collection("EndToEnd")]
public sealed class LaunchTests : IDisposable
{
    private const string MarkerName = "DOMENT_BENCH_TEST_MARK";
    private const string OneNode = """
        {"networks":[{"name":"lan","subnet":"10.0.0.0/24"}],
         "nodes":[{"name":"a","network":"lan","address":"10.0.0.2","command":["true"],"wait":true}]}
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("launch-tests-").FullName;
    private readonly string _marker = Guid.NewGuid().ToString("N");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("path")]
    [InlineData("tun")]
    public void MissingPrerequisitesExitFour(string row)
    {
        string scenario = Scenario(OneNode);
        string output = Path.Combine(_dir, "out");
        var env = Env();
        if (row == "path")
        {
            env["PATH"] = Directory.CreateDirectory(Path.Combine(_dir, "empty-bin")).FullName;
        }
        else
        {
            env["DOMENT_BENCH_TUN"] = "/nonexistent/tun";
        }

        var result = BenchProcess.Run(["run", scenario, "--out", output], env);

        Assert.Equal(4, result.ExitCode);
        if (row == "path")
        {
            Assert.Contains("unshare", result.StandardError, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("inner --check", result.StandardError, StringComparison.Ordinal);
            Assert.Contains("/nonexistent/tun", result.StandardError, StringComparison.Ordinal);
        }
        Assert.False(Directory.Exists(Path.Combine(output, "nodes")));
    }

    [Fact]
    public void TimeNamespacePrerequisite()
    {
        const string name = "time namespaces (unshare --time --monotonic)";
        string Marking(string marker, bool offset) =>
            OneNode
                .Replace("[\"true\"]", $"[\"touch\",\"{Path.Combine(_dir, marker)}\"]", StringComparison.Ordinal)
                .Replace(
                    "\"wait\":true",
                    offset ? "\"wait\":true,\"clockOffsetSeconds\":5" : "\"wait\":true",
                    StringComparison.Ordinal
                );

        // Prerequisites.Check re-executes the running process, so it is driven through bench runs, not the test host.
        Assert.Equal(0, RunIn(Marking("shifted.mark", offset: true), "shifted", Env()).ExitCode);
        Assert.True(File.Exists(Path.Combine(_dir, "shifted.mark")));

        string bin = Directory.CreateDirectory(Path.Combine(_dir, "bin")).FullName;
        string stub = Path.Combine(bin, "unshare");
        File.WriteAllText(
            stub,
            "#!/usr/bin/env bash\n"
                + "for a in \"$@\"; do if [[ $a == --time ]]; then echo 'stub unshare refuses --time' >&2; exit 1; fi; done\n"
                + $"exec {Which("unshare")} \"$@\"\n"
        );
        using (var chmod = Process.Start("chmod", ["+x", stub]))
        {
            Assert.True(chmod.WaitForExit(10_000) && chmod.ExitCode == 0, "chmod +x on the stub unshare failed");
        }
        var stubbed = Env();
        stubbed["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH");

        var refused = RunIn(Marking("refused.mark", offset: true), "refused", stubbed);
        var plain = RunIn(Marking("plain.mark", offset: false), "plain", stubbed);

        Assert.Equal(4, refused.ExitCode);
        Assert.Contains(name, refused.StandardError, StringComparison.Ordinal);
        Assert.Contains("stub unshare refuses --time", refused.StandardError, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_dir, "refused.mark")));
        Assert.Equal(0, plain.ExitCode);
        Assert.DoesNotContain(name, plain.StandardError, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_dir, "plain.mark")));
    }

    [Theory]
    [InlineData("existing")]
    [InlineData("under-file")]
    [InlineData("colour")]
    [InlineData("ephemeral")]
    public void UsageErrorsExitTwo(string row)
    {
        string output = Path.Combine(_dir, "out");
        string json = OneNode;
        string expected;
        switch (row)
        {
            case "existing":
                Directory.CreateDirectory(output);
                expected = "--out " + output;
                break;
            case "under-file":
                string file = Path.Combine(_dir, "file");
                File.WriteAllText(file, "x");
                output = Path.Combine(file, "out");
                expected = "--out " + output;
                break;
            case "colour":
                json = json.Replace("\"wait\":true", "\"wait\":true,\"colour\":\"red\"", StringComparison.Ordinal);
                expected = "$.nodes[0].colour";
                break;
            default:
                json = json.Replace(
                    "[\"true\"]",
                    "[\"probe\",\"recv\",\"--port\",\"40000\",\"--out\",\"r.tsv\"]",
                    StringComparison.Ordinal
                );
                expected = "$.nodes[0].command";
                break;
        }

        var result = BenchProcess.Run(["run", Scenario(json), "--out", output], Env());

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(expected, result.StandardError, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(output, "nodes")));
    }

    [Fact]
    public void InnerCrashExitsSix()
    {
        var env = Env();
        env["DOMENT_BENCH_TEST_INNER"] = "hang";
        using var bench = BenchProcess.Start(["run", Scenario(OneNode), "--out", Path.Combine(_dir, "out")], env);

        int inner = FindInner();
        Kill("KILL", inner);
        var result = bench.Wait();

        Assert.Equal(6, result.ExitCode);
        Assert.Contains("inner bench ended by signal 9", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public void HungInnerIsKilled()
    {
        var env = Env();
        env["DOMENT_BENCH_TEST_INNER"] = "hang";
        string json = OneNode.Replace("{\"networks\"", "{\"timeoutSeconds\":3,\"networks\"", StringComparison.Ordinal);
        var started = Stopwatch.StartNew();

        var result = BenchProcess.Run(["run", Scenario(json), "--out", Path.Combine(_dir, "out")], env, TimeSpan.FromSeconds(40));
        var elapsed = started.Elapsed;

        Assert.Equal(6, result.ExitCode);
        Assert.Contains("inner bench killed after timeout", result.StandardError, StringComparison.Ordinal);
        Assert.InRange(elapsed.TotalSeconds, 13, 18);
    }

    private Dictionary<string, string?> Env() => new() { [MarkerName] = _marker };

    private static string Which(string command) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d, command))
            .First(File.Exists);

    private BenchResult RunIn(string json, string output, Dictionary<string, string?> env)
    {
        string path = Path.Combine(_dir, output + ".json");
        File.WriteAllText(path, json);
        return BenchProcess.Run(["run", path, "--out", Path.Combine(_dir, output)], env);
    }

    private string Scenario(string json)
    {
        string path = Path.Combine(_dir, "scenario.json");
        File.WriteAllText(path, json);
        return path;
    }

    private int FindInner()
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(10))
        {
            foreach (int pid in Marked())
            {
                string[] words = ReadProc(pid, "cmdline").Split('\0');
                if (words.Contains("inner") && !words.Contains("--check"))
                {
                    return pid;
                }
            }
            Thread.Sleep(20);
        }
        Assert.Fail("no inner bench carrying the marker within 10 s");
        return 0;
    }

    private List<int> Marked()
    {
        string needle = MarkerName + "=" + _marker;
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

    private static string ReadProc(int pid, string file)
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

    private static void Kill(string signal, int pid)
    {
        using var kill = Process.Start("kill", ["-" + signal, pid.ToString(CultureInfo.InvariantCulture)]);
        Assert.True(kill.WaitForExit(10_000), "kill did not exit within 10 s");
        Assert.Equal(0, kill.ExitCode);
    }
}
