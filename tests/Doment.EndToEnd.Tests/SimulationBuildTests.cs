namespace Doment.EndToEnd.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EndToEndGroup
{
    public const string Name = "EndToEnd";
}

[Collection(EndToEndGroup.Name)]
public sealed class SimulationBuildTests(SimulationBuild build)
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);

    [Fact]
    public void FixtureFindsBothExecutables()
    {
        Assert.Equal(Path.Combine(build.Root, "artifacts", "simulation", "bin"), build.Directory);
        foreach (string name in new[] { "doment-agent", "doment" })
        {
            ProcessResult version = SimulationBuild.Run(name, ["--version"], Generous);
            Assert.True(version.ExitCode == 0, $"{name} --version exited {version.ExitCode}: {version.Error}");
            Assert.StartsWith(name + " ", version.Output, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData]
    [InlineData("bogus")]
    public void BadUsage(params string[] arguments)
    {
        ProcessResult result = SimulationBuild.Run(
            "bash",
            [Path.Combine(build.Root, "tools", "simulation.sh"), .. arguments],
            Generous
        );

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("usage: tools/simulation.sh build\n", result.Error);
    }
}
