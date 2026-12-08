using Doment.Core.Seams;

namespace Doment.Platform.Linux.Tests;

public sealed class MediaTransportPlatformAcceptance
{
    [Fact]
    public void A34_a_raised_thread_reads_back_fifo_10_and_otherwise_keeps_its_old_policy()
    {
        (int Policy, int Priority) before = default;
        (int Policy, int Priority) after = default;
        SchedulingResult result = default;
        var thread = new Thread(() =>
        {
            before = ThreadPolicy.Current();
            result = new LinuxThreadScheduling().Raise();
            after = ThreadPolicy.Current();
        });
        thread.Start();
        thread.Join();

        TestContext.Current.TestOutputHelper?.WriteLine($"{result}: {before} to {after}");
        const int schedFifo = 1;
        if (result == SchedulingResult.Raised)
        {
            Assert.Equal((schedFifo, 10), after);
        }
        else
        {
            Assert.Equal(before, after);
        }
    }
}
