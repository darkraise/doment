using Doment.Core.Seams;

namespace Doment.Core.Tests;

// Every thread scheduling's contract; SimulatedThreadScheduling and LinuxThreadScheduling derive from it.
public abstract class ThreadSchedulingContract
{
    protected abstract IMediaThreadScheduling CreateScheduling();

    // On a thread of its own: a raised priority must not stay with a thread the test runner reuses.
    [Fact]
    public void RaiseIsRepeatable()
    {
        IMediaThreadScheduling scheduling = CreateScheduling();
        SchedulingResult first = default;
        SchedulingResult second = default;
        Exception? thrown = null;
        var thread = new Thread(() =>
            thrown = Record.Exception(() =>
            {
                first = scheduling.Raise();
                second = scheduling.Raise();
            })
        );
        thread.Start();
        thread.Join();

        Assert.Null(thrown);
        Assert.True(Enum.IsDefined(first), $"{first}");
        Assert.Equal(first, second);
    }
}
