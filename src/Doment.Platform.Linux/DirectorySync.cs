using System.Runtime.InteropServices;

namespace Doment.Platform.Linux;

public static partial class DirectorySync
{
    private const int ReadOnly = 0;
    private const int Directory = 0x10000;
    private const int CloseOnExec = 0x80000;

    public static bool TrySync(string directory, out string? error)
    {
        int descriptor = Open(directory, ReadOnly | Directory | CloseOnExec, 0);
        if (descriptor < 0)
        {
            error = $"{directory}: {Marshal.GetLastPInvokeErrorMessage()}";
            return false;
        }

        try
        {
            if (Fsync(descriptor) != 0)
            {
                error = $"{directory}: {Marshal.GetLastPInvokeErrorMessage()}";
                return false;
            }
        }
        finally
        {
            _ = Close(descriptor);
        }

        error = null;
        return true;
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags, int mode);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(int descriptor);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int descriptor);
}
