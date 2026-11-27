using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Doment.Bench;

internal static unsafe partial class Native
{
    public const int SigKill = 9;
    public const int SigTerm = 15;
    private const int SigChld = 17;
    public const int WaitNoHang = 1;
    public const int OCloexec = 0x80000;
    public const int AccessExecute = 1;
    private const short SpawnSetSigDef = 0x04;
    private const short SpawnSetSigMask = 0x08;

    // glibc's posix_spawnattr_t is 336 bytes, posix_spawn_file_actions_t 80 and sigset_t 128 on 64-bit Linux.
    private const int SpawnAttrBytes = 512;
    private const int FileActionsBytes = 256;
    private const int SigSetBytes = 128;

    [LibraryImport("libc", SetLastError = true)]
    public static partial int ioctl(int fd, nuint request, void* argument);

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int posix_spawnp(
        out int pid,
        string file,
        void* fileActions,
        void* attributes,
        byte** argv,
        byte** envp
    );

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_init(void* attributes);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_destroy(void* attributes);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_setflags(void* attributes, short flags);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_setsigdefault(void* attributes, void* signals);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_setsigmask(void* attributes, void* signals);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_init(void* actions);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_destroy(void* actions);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_adddup2(void* actions, int fd, int newFd);

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int posix_spawn_file_actions_addchdir_np(void* actions, string path);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int waitpid(int pid, int* status, int options);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int kill(int pid, int signal);

    [LibraryImport("libc", EntryPoint = "signal")]
    private static partial nint SetDisposition(int signal, nint handler);

    /// <summary>
    /// Sets SIGCHLD to its default disposition. A parent that left it ignored would make the kernel reap every child
    /// at once, so neither <c>waitpid</c> nor <see cref="System.Diagnostics.Process"/> could see one exit.
    /// </summary>
    public static void DefaultChildSignal() => _ = SetDisposition(SigChld, 0);

    [LibraryImport("libc")]
    private static partial int sigfillset(void* signals);

    [LibraryImport("libc")]
    private static partial int sigemptyset(void* signals);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int pipe2(int* fds, int flags);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int close(int fd);

    [LibraryImport("libc", SetLastError = true)]
    public static partial nint read(int fd, byte* buffer, nuint count);

    [LibraryImport("libc", SetLastError = true)]
    public static partial nint write(int fd, byte* buffer, nuint count);

    public const short PollIn = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [LibraryImport("libc", SetLastError = true)]
    public static partial int poll(PollFd* fds, nuint count, int timeoutMilliseconds);

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int access(string path, int mode);

    /// <summary>
    /// Starts <paramref name="argv"/> from the calling thread (a parent-death signal is tied to that thread).
    /// Each pair in <paramref name="dups"/> is duplicated onto its target descriptor in the child. With
    /// <paramref name="defaultSignals"/>, every signal starts at its default disposition; the child's signal
    /// mask is always empty. A <paramref name="directory"/> is the child's working directory.
    /// </summary>
    public static int Spawn(
        IReadOnlyList<string> argv,
        IReadOnlyList<string> environment,
        IReadOnlyList<(int From, int To)> dups,
        bool defaultSignals,
        string? directory = null
    )
    {
        var strings = new List<nint>();
        void* attributes = NativeMemory.AllocZeroed(SpawnAttrBytes);
        void* actions = NativeMemory.AllocZeroed(FileActionsBytes);
        void* all = NativeMemory.AllocZeroed(SigSetBytes);
        void* none = NativeMemory.AllocZeroed(SigSetBytes);
        byte** args = Strings(argv, strings);
        byte** envp = Strings(environment, strings);
        try
        {
            Check(posix_spawnattr_init(attributes), "posix_spawnattr_init");
            Check(posix_spawn_file_actions_init(actions), "posix_spawn_file_actions_init");
            Check(sigemptyset(none), "sigemptyset");
            Check(posix_spawnattr_setsigmask(attributes, none), "posix_spawnattr_setsigmask");
            short flags = SpawnSetSigMask;
            if (defaultSignals)
            {
                Check(sigfillset(all), "sigfillset");
                Check(posix_spawnattr_setsigdefault(attributes, all), "posix_spawnattr_setsigdefault");
                flags |= SpawnSetSigDef;
            }
            Check(posix_spawnattr_setflags(attributes, flags), "posix_spawnattr_setflags");
            foreach (var (from, to) in dups)
            {
                Check(posix_spawn_file_actions_adddup2(actions, from, to), "posix_spawn_file_actions_adddup2");
            }
            if (directory is not null)
            {
                Check(posix_spawn_file_actions_addchdir_np(actions, directory), "posix_spawn_file_actions_addchdir_np");
            }
            Check(posix_spawnp(out int pid, argv[0], actions, attributes, args, envp), "posix_spawnp " + argv[0]);
            return pid;
        }
        finally
        {
            _ = posix_spawn_file_actions_destroy(actions);
            _ = posix_spawnattr_destroy(attributes);
            NativeMemory.Free(attributes);
            NativeMemory.Free(actions);
            NativeMemory.Free(all);
            NativeMemory.Free(none);
            NativeMemory.Free(args);
            NativeMemory.Free(envp);
            strings.ForEach(s => Marshal.FreeHGlobal(s));
        }
    }

    /// <summary>
    /// Runs <paramref name="argv"/> to completion with stdin from /dev/null, capturing stdout and stderr, and reaps
    /// it with <c>waitpid</c> on its own pid. Returns null as the code when it ran out of time and was killed.
    /// </summary>
    public static (int? Code, string Stdout, string Stderr) Capture(IReadOnlyList<string> argv, TimeSpan timeout)
    {
        int* outFds = stackalloc int[2];
        int* errFds = stackalloc int[2];
        if (pipe2(outFds, OCloexec) != 0 || pipe2(errFds, OCloexec) != 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            throw new Win32Exception(errno, "pipe2 failed: " + new Win32Exception(errno).Message);
        }
        using var outRead = new SafeFileHandle(outFds[0], ownsHandle: true);
        using var errRead = new SafeFileHandle(errFds[0], ownsHandle: true);
        int pid;
        using (var outWrite = new SafeFileHandle(outFds[1], ownsHandle: true))
        using (var errWrite = new SafeFileHandle(errFds[1], ownsHandle: true))
        using (var devNull = File.OpenHandle("/dev/null", FileMode.Open, FileAccess.Read))
        {
            pid = Spawn(
                argv,
                CurrentEnvironment(),
                [((int)devNull.DangerousGetHandle(), 0), (outFds[1], 1), (errFds[1], 2)],
                defaultSignals: false
            );
        }
        using var outReader = new StreamReader(new FileStream(outRead, FileAccess.Read, 1));
        using var errReader = new StreamReader(new FileStream(errRead, FileAccess.Read, 1));
        var stdout = outReader.ReadToEndAsync();
        var stderr = errReader.ReadToEndAsync();
        var started = System.Diagnostics.Stopwatch.StartNew();
        int status;
        int? code = null;
        while (true)
        {
            int reaped = waitpid(pid, &status, WaitNoHang);
            if (reaped == pid)
            {
                code = Exited(status, out int exitCode) ? exitCode : 128 + (status & 0x7f);
                break;
            }
            if (reaped == -1)
            {
                int errno = Marshal.GetLastPInvokeError();
                throw new Win32Exception(errno, $"waitpid on {argv[0]} failed: {new Win32Exception(errno).Message}");
            }
            if (started.Elapsed >= timeout)
            {
                _ = kill(pid, SigKill);
                _ = waitpid(pid, &status, 0);
                break;
            }
            Thread.Sleep(1);
        }
        return (code, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    public static string[] CurrentEnvironment() =>
        [.. Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().Select(e => $"{e.Key}={e.Value}")];

    public static bool Exited(int status, out int code)
    {
        code = (status >> 8) & 0xff;
        return (status & 0x7f) == 0;
    }

    public static bool Signaled(int status, out int signal)
    {
        signal = status & 0x7f;
        return signal != 0 && signal != 0x7f;
    }

    private static byte** Strings(IReadOnlyList<string> values, List<nint> owned)
    {
        byte** array = (byte**)NativeMemory.AllocZeroed((nuint)(values.Count + 1), (nuint)sizeof(byte*));
        for (int i = 0; i < values.Count; i++)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(values[i] + "\0");
            nint s = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, s, bytes.Length);
            owned.Add(s);
            array[i] = (byte*)s;
        }
        return array;
    }

    // posix_spawn functions return the error number instead of setting errno.
    private static void Check(int rc, string call)
    {
        if (rc != 0)
        {
            throw new Win32Exception(rc, $"{call} failed: {new Win32Exception(rc).Message}");
        }
    }
}
