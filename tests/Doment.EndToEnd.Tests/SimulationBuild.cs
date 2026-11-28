using System.Diagnostics;

[assembly: AssemblyFixture(typeof(Doment.EndToEnd.Tests.SimulationBuild))]

namespace Doment.EndToEnd.Tests;

// Builds the simulation executables once per test run and puts their directory first on PATH.
public sealed class SimulationBuild
{
    public SimulationBuild()
    {
        Root = FindRoot();
        // Lowest CPU priority: dotnet test --solution runs this build beside the timing-sensitive bench tests.
        ProcessResult build = Run(
            "nice",
            ["-n", "19", "bash", Path.Combine(Root, "tools", "simulation.sh"), "build"],
            TimeSpan.FromSeconds(900)
        );
        if (build.ExitCode != 0)
        {
            throw new InvalidOperationException($"tools/simulation.sh build exited {build.ExitCode}:\n{build.Error}");
        }

        Directory = build.Output.TrimEnd('\n').Split('\n')[^1];
        string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        Environment.SetEnvironmentVariable("PATH", Directory + Path.PathSeparator + path);
    }

    public string Root { get; }

    public string Directory { get; }

    public static ProcessResult Run(string file, IEnumerable<string> arguments, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeout))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new TimeoutException($"{file} did not exit within {timeout}");
        }

        return new ProcessResult(process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }

    private static string FindRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "doment.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("no doment.slnx above " + AppContext.BaseDirectory);
    }
}

public sealed record ProcessResult(int ExitCode, string Output, string Error);
