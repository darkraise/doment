using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using Doment.Core.Seams;
using Doment.Core.Security;

namespace Doment.Core.Tests;

[Collection(TimedGroup.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class StateDirectoryTests : IDisposable
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly string root = Directory.CreateTempSubdirectory("doment-state-").FullName;

    private const string None = "state directory: no absolute XDG_DATA_HOME and no HOME; pass --state-dir\n";
    private const string Relative = "state directory: ignored XDG_DATA_HOME, which is not an absolute path: data\n";

    public static TheoryData<string?, string?, string?, string, string?, string> ResolveCases =>
        new()
        {
            { "/opt/st", "/x", "/h", "agent", "/opt/st", "" },
            { "st", "data", "/h", "agent", "st", "" },
            { null, "/x", "/h", "agent", "/x/doment/agent", "" },
            { null, "data", "/h", "agent", "/h/.local/share/doment/agent", Relative },
            { null, "data", null, "agent", null, Relative + None },
            { null, "", "/h", "client", "/h/.local/share/doment/client", "" },
            { null, null, "/h", "client", "/h/.local/share/doment/client", "" },
            { null, null, null, "agent", null, None },
            { null, null, "", "agent", null, None },
        };

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Theory]
    [MemberData(nameof(ResolveCases))]
    public void Resolve(string? option, string? dataHome, string? home, string leaf, string? expected, string said)
    {
        SkipOnWindows();
        var environment = new Dictionary<string, string?> { ["XDG_DATA_HOME"] = dataHome, ["HOME"] = home };

        using var stderr = new StringWriter();

        string? resolved = StateDirectory.Resolve(option, leaf, name => environment.GetValueOrDefault(name), stderr);

        Assert.Equal(expected, resolved);
        Assert.Equal(said, stderr.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrepareChecksWhatItDidNotMake(bool otherProcessWins)
    {
        SkipOnWindows();
        string directory = Path.Combine(root, "st");

        KeyStoreResult result = Prepare(
            directory,
            d =>
            {
                if (otherProcessWins)
                {
                    Directory.CreateDirectory(d);
                    File.SetUnixFileMode(d, OwnerOnly | UnixFileMode.GroupRead);
                }

                Directory.CreateDirectory(d, OwnerOnly);
            }
        );

        Assert.Equal(otherProcessWins ? KeyStoreStatus.Exposed : KeyStoreStatus.Ok, result.Status);
        Assert.Equal(otherProcessWins ? directory : null, result.Path);
    }

    [Fact]
    public void PrepareMakesAnOwnerOnlyDirectory()
    {
        SkipOnWindows();
        string directory = Path.Combine(root, "a", "st");

        Assert.Equal(KeyStoreStatus.Ok, StateDirectory.Prepare(directory).Status);
        Assert.Equal(OwnerOnly, File.GetUnixFileMode(directory));
        Assert.Equal(KeyStoreStatus.Ok, StateDirectory.Prepare(directory).Status);

        File.SetUnixFileMode(directory, OwnerOnly | UnixFileMode.OtherExecute);
        Assert.Equal(KeyStoreStatus.Exposed, StateDirectory.Prepare(directory).Status);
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

    // The overload that takes the create step is internal.
    private static KeyStoreResult Prepare(string directory, Action<string> create)
    {
        MethodInfo prepare = typeof(StateDirectory).GetMethod(
            nameof(StateDirectory.Prepare),
            BindingFlags.Static | BindingFlags.NonPublic,
            [typeof(string), typeof(Action<string>)]
        )!;
        return (KeyStoreResult)prepare.Invoke(null, [directory, create])!;
    }

    private static void SkipOnWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("the state directory needs Unix file modes");
        }
    }
}
