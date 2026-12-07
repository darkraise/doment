using System.Diagnostics;
using System.Runtime.InteropServices;
using Doment.Core.Seams;

namespace Doment.Platform.Linux;

// SystemClock's tick scale and epoch: Stopwatch reads CLOCK_MONOTONIC on Linux, the clock the wait sleeps on. The
// wait sleeps to an absolute time, so it neither spins nor rounds to whole milliseconds.
public sealed partial class PreciseClock : IMonotonicClock
{
    private const int Monotonic = 1;
    private const int AbsoluteTime = 1;
    private const int Interrupted = 4;
    private const long NanosecondsPerSecond = 1_000_000_000;

    // A sleep cannot be woken by the token, so a cancellation is seen at the end of a slice.
    private static readonly long SliceTicks = Stopwatch.Frequency / 200;

    private PreciseClock() { }

    public static PreciseClock Instance { get; } = new();

    public long Frequency => Stopwatch.Frequency;

    public long Now => Stopwatch.GetTimestamp();

    public bool WaitUntil(long ticks, CancellationToken stop)
    {
        while (true)
        {
            if (stop.IsCancellationRequested)
            {
                return false;
            }

            long now = Stopwatch.GetTimestamp();
            if (now >= ticks)
            {
                return true;
            }

            long until = Math.Min(ticks, now + SliceTicks);
            var target = new TimeSpec
            {
                Seconds = (nint)(until / Stopwatch.Frequency),
                Nanoseconds = (nint)(until % Stopwatch.Frequency * NanosecondsPerSecond / Stopwatch.Frequency),
            };
            int error = ClockNanosleep(Monotonic, AbsoluteTime, in target, 0);
            if (error != 0 && error != Interrupted)
            {
                throw new InvalidOperationException($"clock_nanosleep: {Marshal.GetPInvokeErrorMessage(error)}");
            }
        }
    }

    // clock_nanosleep returns the error number; it does not set errno.
    [LibraryImport("libc", EntryPoint = "clock_nanosleep")]
    private static partial int ClockNanosleep(int clock, int flags, in TimeSpec request, nint remaining);

    [StructLayout(LayoutKind.Sequential)]
    private struct TimeSpec
    {
        public nint Seconds;
        public nint Nanoseconds;
    }
}
