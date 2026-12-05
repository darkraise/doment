using System.Globalization;
using System.Runtime.Versioning;

[assembly: AssemblyFixture(typeof(Doment.EndToEnd.Tests.HomeUntouched))]

namespace Doment.EndToEnd.Tests;

// A37: no test reads or writes the real state directories. The fixture records them, points XDG_DATA_HOME at a
// fresh directory for every child process, and fails the run when either recorded directory changed.
public sealed class HomeUntouched : IDisposable
{
    private readonly List<(string Path, string Listing)> _recorded = [];
    private readonly string _scratch;

    public HomeUntouched()
    {
        string? home = Environment.GetEnvironmentVariable("HOME");
        string? data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!string.IsNullOrEmpty(home))
        {
            Record(Path.Combine(home, ".local", "share", "doment"));
        }

        if (!string.IsNullOrEmpty(data))
        {
            Record(Path.Combine(data, "doment"));
        }

        _scratch = Directory.CreateTempSubdirectory("doment-xdg-").FullName;
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", _scratch);
    }

    public void Dispose()
    {
        Directory.Delete(_scratch, recursive: true);
        foreach ((string path, string listing) in _recorded)
        {
            string now = Listing(path);
            if (now != listing)
            {
                throw new InvalidOperationException($"the tests changed {path}:\nbefore:\n{listing}\nafter:\n{now}");
            }
        }
    }

    // Every entry under the directory with its size and last write time; "absent" when it does not exist.
    internal static string Listing(string path)
    {
        if (!Directory.Exists(path))
        {
            return "absent";
        }

        var directory = new DirectoryInfo(path);
        return string.Join(
            '\n',
            directory
                .EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
                .OrderBy(e => e.FullName, StringComparer.Ordinal)
                .Select(e =>
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{Path.GetRelativePath(path, e.FullName)} {(e as FileInfo)?.Length ?? -1} {e.LastWriteTimeUtc.Ticks}"
                    )
                )
                .Prepend("present")
        );
    }

    private void Record(string path) => _recorded.Add((path, Listing(path)));
}

[Collection(EndToEndGroup.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class HomeUntouchedTests
{
    [Fact]
    public void DefaultsUseXdg()
    {
        string data = Directory.CreateTempSubdirectory("doment-xdg-test-").FullName;
        try
        {
            ProcessResult result = ClientPairProcessTests.Doment(
                ["hosts"],
                environment: new Dictionary<string, string> { ["XDG_DATA_HOME"] = data }
            );

            Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}: {result.Error}");
            Assert.True(Directory.Exists(Path.Combine(data, "doment", "client")), "no doment/client under XDG_DATA_HOME");
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }
}
