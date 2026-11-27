using System.Diagnostics;

namespace Doment.Bench.Tests;

// In EndToEnd so that the Debug build tools/bench.sh runs never overlaps a timing test.
[Collection("EndToEnd")]
public sealed class CliTests
{
    private const string UsageLine = "usage: doment-bench run <scenario.json> --out <dir> [--seed <n>]";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HelpPrintsUsageAndExitsZero(bool throughScript)
    {
        var result = BenchProcess.Run(["--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(UsageLine, result.StandardOutput.Split('\n')[0]);
        if (throughScript)
        {
            var script = RunScript("--help");
            Assert.True(script.ExitCode == 0, $"tools/bench.sh exited {script.ExitCode}\n{script.StandardError}");
            Assert.Equal(result.StandardOutput, script.StandardOutput);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("bogus")]
    [InlineData("run scenario.json")]
    public void UnknownArgumentsExitTwo(string arguments)
    {
        var result = BenchProcess.Run(arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardOutput);
        Assert.Equal(UsageLine, result.StandardError.Split('\n')[0]);
    }

    private static BenchResult RunScript(params string[] arguments)
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "doment.slnx")))
        {
            root =
                Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(root))
                ?? throw new InvalidOperationException("no doment.slnx above " + AppContext.BaseDirectory);
        }
        var info = new ProcessStartInfo("bash")
        {
            WorkingDirectory = root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add("tools/bench.sh");
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        var process = Process.Start(info) ?? throw new InvalidOperationException("bash did not start");
        using var script = new RunningBench(process, TimeSpan.FromSeconds(600));
        return script.Wait();
    }
}
