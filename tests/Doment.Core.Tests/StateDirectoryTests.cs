using System.Diagnostics;
using Doment.Core.Security;

namespace Doment.Core.Tests;

[Collection(TimedGroup.Name)]
public sealed class StateDirectoryTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("doment-state-").FullName;

    public static TheoryData<string?, string?, string?, string, string?> ResolveCases =>
        new()
        {
            { "/opt/st", "/x", "/h", "agent", "/opt/st" },
            { null, "/x", "/h", "agent", "/x/doment/agent" },
            { null, "", "/h", "client", "/h/.local/share/doment/client" },
            { null, null, "/h", "client", "/h/.local/share/doment/client" },
            { null, null, null, "agent", null },
            { null, null, "", "agent", null },
        };

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Theory]
    [MemberData(nameof(ResolveCases))]
    public void Resolve(string? option, string? dataHome, string? home, string leaf, string? expected)
    {
        SkipOnWindows();
        var environment = new Dictionary<string, string?> { ["XDG_DATA_HOME"] = dataHome, ["HOME"] = home };

        string? resolved = StateDirectory.Resolve(option, leaf, name => environment.GetValueOrDefault(name));

        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void Lock()
    {
        SkipOnWindows();
        TimeSpan retry = TimeSpan.FromMilliseconds(200);
        FileStream? first = StateDirectory.Lock(root, "agent.lock", retry);
        Assert.NotNull(first);

        var watch = Stopwatch.StartNew();
        using (FileStream? second = StateDirectory.Lock(root, "agent.lock", retry))
        {
            Assert.Null(second);
        }

        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(150), $"gave up after {watch.Elapsed}");

        first.Dispose();
        using FileStream? third = StateDirectory.Lock(root, "agent.lock", retry);
        Assert.NotNull(third);
    }

    [Fact]
    public void LockPropagatesOtherErrors()
    {
        SkipOnWindows();
        var watch = Stopwatch.StartNew();

        Assert.Throws<PathTooLongException>(() => StateDirectory.Lock(root, new string('x', 300), TimeSpan.FromSeconds(5)));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"retried for {watch.Elapsed}");
    }

    private static void SkipOnWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("the state directory needs Unix file modes");
        }
    }
}
