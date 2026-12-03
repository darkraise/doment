using System.Runtime.Versioning;
using Doment.Platform.Linux;

namespace Doment.Platform.Linux.Tests;

[UnsupportedOSPlatform("windows")]
public sealed class DirectorySyncTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("doment-sync-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void SyncsOrReports()
    {
        Assert.True(DirectorySync.TrySync(root, out string? error));
        Assert.Null(error);

        string missing = Path.Combine(root, "missing");
        Assert.False(DirectorySync.TrySync(missing, out error));
        Assert.NotNull(error);
        Assert.Contains(missing, error, StringComparison.Ordinal);

        string file = Path.Combine(root, "f");
        File.WriteAllText(file, "x");
        File.SetUnixFileMode(
            file,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead
        );
        FileModes.OwnerOnly(file);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
    }
}
