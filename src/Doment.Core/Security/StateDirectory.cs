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

    public static string? Resolve(string? option, string leaf, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (option is not null)
        {
            return option;
        }

        string? data = environment("XDG_DATA_HOME");
        if (!string.IsNullOrEmpty(data))
        {
            return Path.Combine(data, "doment", leaf);
        }

        string? home = environment("HOME");
        return string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".local", "share", "doment", leaf);
    }

    public static KeyStoreResult Prepare(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            return new(KeyStoreStatus.Unavailable, directory, "the state directory needs Unix file modes");
        }

        try
        {
            if (!Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory, OwnerOnly);
                return new(KeyStoreStatus.Ok, null, null);
            }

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
