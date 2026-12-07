using System.Runtime.InteropServices;
using Doment.Core.Seams;

namespace Doment.Platform.Linux;

// Process identifier 0 names the calling thread in each call here: Linux schedules threads, not processes.
public sealed class LinuxThreadScheduling : IMediaThreadScheduling
{
    private const int Priority = 10;

    // Any refusal reads as NotPermitted: the session streams at the thread's old priority either way.
    public SchedulingResult Raise()
    {
        var parameters = new ThreadPolicy.SchedParam { Priority = Priority };
        return ThreadPolicy.SetScheduler(0, ThreadPolicy.Fifo, in parameters) == 0
            ? SchedulingResult.Raised
            : SchedulingResult.NotPermitted;
    }
}

public static partial class ThreadPolicy
{
    internal const int Fifo = 1;

    public static (int Policy, int Priority) Current()
    {
        int policy = GetScheduler(0);
        if (policy < 0 || GetParam(0, out SchedParam parameters) != 0)
        {
            throw new InvalidOperationException($"sched_getscheduler: {Marshal.GetLastPInvokeErrorMessage()}");
        }
        return (policy, parameters.Priority);
    }

    [LibraryImport("libc", EntryPoint = "sched_setscheduler", SetLastError = true)]
    internal static partial int SetScheduler(int process, int policy, in SchedParam parameters);

    [LibraryImport("libc", EntryPoint = "sched_getscheduler", SetLastError = true)]
    private static partial int GetScheduler(int process);

    [LibraryImport("libc", EntryPoint = "sched_getparam", SetLastError = true)]
    private static partial int GetParam(int process, out SchedParam parameters);

    [StructLayout(LayoutKind.Sequential)]
    internal struct SchedParam
    {
        public int Priority;
    }
}
