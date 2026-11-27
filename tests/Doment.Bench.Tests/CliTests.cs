namespace Doment.Bench.Tests;

public sealed class CliTests
{
    private const string UsageLine = "usage: doment-bench run <scenario.json> --out <dir> [--seed <n>]";

    [Fact]
    public void HelpPrintsUsageAndExitsZero()
    {
        var result = BenchProcess.Run(["--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(UsageLine, result.StandardOutput.Split('\n')[0]);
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
}
