using Doment.Core.Seams;
using Doment.Core.Tests;

namespace Doment.Platform.Linux.Tests;

public sealed class LinuxThreadSchedulingContract : ThreadSchedulingContract
{
    protected override IMediaThreadScheduling CreateScheduling() => new LinuxThreadScheduling();
}

public sealed class ThreadSchedulingTests
{
    private const int Fifo = 1;

    [Fact]
    public void a34_raise_reads_back_fifo_10_or_the_old_policy()
    {
        (int Policy, int Priority) before = default;
        (int Policy, int Priority) after = default;
        SchedulingResult result = default;
        Exception? thrown = null;
        var thread = new Thread(() =>
            thrown = Record.Exception(() =>
            {
                before = ThreadPolicy.Current();
                result = new LinuxThreadScheduling().Raise();
                after = ThreadPolicy.Current();
            })
        );
        thread.Start();
        thread.Join();

        Assert.Null(thrown);
        TestContext.Current.TestOutputHelper?.WriteLine($"{result}: {before} to {after}");
        Assert.NotEqual((Fifo, 10), before);
        Assert.Equal(result == SchedulingResult.Raised ? (Fifo, 10) : before, after);
    }

    [Fact]
    public void RaiseLeavesOtherThreadsAlone()
    {
        (int Policy, int Priority) before = ThreadPolicy.Current();
        var thread = new Thread(() => new LinuxThreadScheduling().Raise());
        thread.Start();
        thread.Join();

        Assert.Equal(before, ThreadPolicy.Current());
    }
}
