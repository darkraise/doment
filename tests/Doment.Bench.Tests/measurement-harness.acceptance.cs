using System.Text.RegularExpressions;

namespace Doment.Bench.Tests;

/// <summary>
/// Acceptance tests of the measurement harness spec for the test bench's node field <c>clockOffsetSeconds</c> (A15).
/// They drive <c>doment-bench run</c> through its command line, with scenarios written as JSON text.
/// </summary>
[Collection("EndToEnd")]
public sealed class MeasurementHarnessAcceptance : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("harness-bench-acc-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Which(string command) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d, command))
            .First(File.Exists);

    private static string Scenario(string offsetField, string marker)
    {
        string command = $"cat /proc/self/timens_offsets > {marker}";
        return "{\"seed\":1,\"networks\":[{\"name\":\"lan\",\"subnet\":\"10.0.0.0/24\"}],\"nodes\":["
            + $"{{\"name\":\"probe\",\"network\":\"lan\",\"address\":\"10.0.0.2\",\"command\":[\"sh\",\"-c\",\"{command}\"],\"wait\":true{offsetField}}}"
            + "]}";
    }

    private BenchResult Run(string json, string name, IReadOnlyDictionary<string, string?>? environment = null)
    {
        string scenario = Path.Combine(_dir, name + ".json");
        File.WriteAllText(scenario, json);
        return BenchProcess.Run(
            ["run", scenario, "--out", Path.Combine(_dir, name + "-out")],
            environment,
            TimeSpan.FromSeconds(120)
        );
    }

    private static bool ReadsMonotonic(string file, int seconds) =>
        File.ReadAllLines(file)
            .Any(l => Regex.IsMatch(l, $@"^monotonic\s+{seconds}\b", RegexOptions.None, TimeSpan.FromSeconds(1)));

    [Fact]
    public void a15_a_node_with_clock_offset_seconds_5_reads_monotonic_5_and_a_node_without_it_reads_no_offset()
    {
        string shiftedMark = Path.Combine(_dir, "shifted.txt");
        string plainMark = Path.Combine(_dir, "plain.txt");

        BenchResult shifted = Run(Scenario(",\"clockOffsetSeconds\":5", shiftedMark), "shifted");
        BenchResult plain = Run(Scenario(string.Empty, plainMark), "plain");

        Assert.True(shifted.ExitCode == 0, $"exit {shifted.ExitCode}: {shifted.StandardError}");
        Assert.True(plain.ExitCode == 0, $"exit {plain.ExitCode}: {plain.StandardError}");
        Assert.True(File.Exists(shiftedMark), "the shifted node did not run");
        Assert.True(File.Exists(plainMark), "the plain node did not run");
        Assert.True(ReadsMonotonic(shiftedMark, 5), string.Join('\n', File.ReadAllLines(shiftedMark)));
        Assert.True(ReadsMonotonic(plainMark, 0), string.Join('\n', File.ReadAllLines(plainMark)));
        Assert.False(ReadsMonotonic(plainMark, 5));
    }

    [Fact]
    public void a15_a_scenario_with_a_non_zero_offset_runs_the_time_namespace_prerequisite_before_any_node_starts_and_one_without_does_not()
    {
        string bin = Directory.CreateDirectory(Path.Combine(_dir, "bin")).FullName;
        string log = Path.Combine(_dir, "unshare.log");
        string stub = Path.Combine(bin, "unshare");
        File.WriteAllText(stub, $"#!/usr/bin/env bash\nprintf '%s\\n' \"$*\" >> '{log}'\nexec {Which("unshare")} \"$@\"\n");
        using (var chmod = System.Diagnostics.Process.Start("chmod", ["+x", stub]))
        {
            Assert.True(chmod.WaitForExit(10_000) && chmod.ExitCode == 0, "chmod +x on the stub unshare failed");
        }

        var environment = new Dictionary<string, string?> { ["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH") };

        BenchResult shifted = Run(Scenario(",\"clockOffsetSeconds\":7", Path.Combine(_dir, "a.txt")), "with", environment);
        Assert.True(shifted.ExitCode == 0, $"exit {shifted.ExitCode}: {shifted.StandardError}");
        string[] withOffset = File.ReadAllLines(log);
        File.Delete(log);

        BenchResult plain = Run(Scenario(string.Empty, Path.Combine(_dir, "b.txt")), "without", environment);
        Assert.True(plain.ExitCode == 0, $"exit {plain.ExitCode}: {plain.StandardError}");
        string[] withoutOffset = File.Exists(log) ? File.ReadAllLines(log) : [];

        int prerequisite = Array.FindIndex(
            withOffset,
            l => Regex.IsMatch(l, @"--time\s+--monotonic\s+1\s+true\s*$", RegexOptions.None, TimeSpan.FromSeconds(1))
        );
        int nodeLaunch = Array.FindIndex(
            withOffset,
            l => Regex.IsMatch(l, @"--time\s+--monotonic\s+7\b", RegexOptions.None, TimeSpan.FromSeconds(1))
        );
        Assert.True(prerequisite >= 0, "no `unshare --time --monotonic 1 true` in:\n" + string.Join('\n', withOffset));
        Assert.True(nodeLaunch >= 0, "the node was not launched under `--time --monotonic 7`:\n" + string.Join('\n', withOffset));
        Assert.True(
            prerequisite < nodeLaunch,
            $"the prerequisite (line {prerequisite}) came after the node launch (line {nodeLaunch})"
        );
        Assert.DoesNotContain(withoutOffset, l => l.Contains("--time", StringComparison.Ordinal));
        Assert.NotEmpty(withoutOffset);
    }

    [Theory]
    [InlineData(",\"clockOffsetSeconds\":-1")]
    [InlineData(",\"clockOffsetSeconds\":1.5")]
    [InlineData(",\"clockOffsetSeconds\":\"5\"")]
    [InlineData(",\"clockOffsetSeconds\":1000001")]
    public void a15_an_invalid_clock_offset_seconds_is_a_scenario_error_naming_the_nodes_path(string field)
    {
        string mark = Path.Combine(_dir, "never.txt");

        BenchResult result = Run(Scenario(field, mark), "invalid");

        Assert.NotEqual(0, result.ExitCode);
        string text = result.StandardError + result.StandardOutput;
        Assert.Contains("$.nodes[0].clockOffsetSeconds", text, StringComparison.Ordinal);
        Assert.False(File.Exists(mark), "a node ran under an invalid scenario");
    }

    [Theory]
    [InlineData(",\"clockOffsetSeconds\":0")]
    [InlineData(",\"clockOffsetSeconds\":1000000")]
    public void a15_the_bounds_0_and_1000000_are_valid(string field)
    {
        // Loading only: a one-node scenario that fails to launch for its own reasons must not be a scenario error.
        BenchResult result = Run(Scenario(field, Path.Combine(_dir, "bound.txt")), "bound");

        Assert.DoesNotContain(
            "$.nodes[0].clockOffsetSeconds",
            result.StandardError + result.StandardOutput,
            StringComparison.Ordinal
        );
    }
}
