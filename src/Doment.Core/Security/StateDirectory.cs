using System.Runtime.Versioning;
using Doment.Core.Seams;

namespace Doment.Core.Security;

public static class StateDirectory
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    internal const UnixFileMode GroupOrOther =
        UnixFileMode.GroupRead
        | UnixFileMode.GroupWrite
        | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead
        | UnixFileMode.OtherWrite
        | UnixFileMode.OtherExecute;

    private static readonly TimeSpan LockInterval = TimeSpan.FromMilliseconds(50);

    public static string? Resolve(string? option, string leaf, Func<string, string?> environment, TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(stderr);
        if (option is not null)
        {
            return option;
        }

        string? data = environment("XDG_DATA_HOME");
        if (!string.IsNullOrEmpty(data))
        {
            if (Path.IsPathFullyQualified(data))
            {
                return Path.Combine(data, "doment", leaf);
            }

            // The XDG base directory specification has a relative value ignored.
            stderr.Write($"state directory: ignored XDG_DATA_HOME, which is not an absolute path: {data}\n");
        }

        string? home = environment("HOME");
        if (string.IsNullOrEmpty(home))
        {
            stderr.Write("state directory: no absolute XDG_DATA_HOME and no HOME; pass --state-dir\n");
            return null;
        }

        return Path.Combine(home, ".local", "share", "doment", leaf);
    }

    public static KeyStoreResult Prepare(string directory) =>
        OperatingSystem.IsWindows()
            ? new(KeyStoreStatus.Unavailable, directory, "the state directory needs Unix file modes")
            : Prepare(directory, Create);

    // create leaves a directory that exists as it is, so the mode is checked whoever made it.
    [UnsupportedOSPlatform("windows")]
    internal static KeyStoreResult Prepare(string directory, Action<string> create)
    {
        try
        {
            create(directory);
            if ((File.GetUnixFileMode(directory) & GroupOrOther) != 0)
            {
                return new(
                    KeyStoreStatus.Exposed,
                    directory,
                    "the state directory has group or other permissions; make it mode 0700"
                );
            }

            return new(KeyStoreStatus.Ok, null, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(KeyStoreStatus.Failed, directory, e.Message);
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static void Create(string directory) => Directory.CreateDirectory(directory, OwnerOnly);

    // .NET reports a failed non-blocking flock as an IOException whose HResult is the raw EWOULDBLOCK
    // errno on Unix (11 on Linux, 35 on macOS) and ERROR_SHARING_VIOLATION on Windows. Every other
    // error (a full disk, a read-only file system) propagates instead of reading as "still held".
    private static bool IsHeld(IOException e) => e.HResult is 11 or 35 or unchecked((int)0x80070020);

    // FileShare.None is an flock on Unix, so a second open conflicts even within one process.
    public static FileStream? Lock(string directory, string fileName, TimeSpan retry)
    {
        string path = Path.Combine(directory, fileName);
        long start = Environment.TickCount64;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException e) when (IsHeld(e))
            {
                if (Environment.TickCount64 - start >= (long)retry.TotalMilliseconds)
                {
                    return null;
                }

                Thread.Sleep(LockInterval);
            }
        }
    }
}
