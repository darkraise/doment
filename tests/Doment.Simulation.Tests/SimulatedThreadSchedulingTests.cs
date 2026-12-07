using Doment.Core.Seams;
using Doment.Core.Tests;

namespace Doment.Simulation.Tests;

public sealed class SimulatedThreadSchedulingContract : ThreadSchedulingContract
{
    protected override IMediaThreadScheduling CreateScheduling() => new SimulatedThreadScheduling(SchedulingResult.Raised);
}

public sealed class SimulatedThreadSchedulingTests
{
    [Fact]
    public void ReturnsConfigured()
    {
        var refused = new SimulatedThreadScheduling(SchedulingResult.NotPermitted);
        Assert.Equal(0, refused.Calls);

        Assert.Equal(SchedulingResult.NotPermitted, refused.Raise());
        Assert.Equal(1, refused.Calls);

        var raised = new SimulatedThreadScheduling(SchedulingResult.Raised);
        Assert.Equal(SchedulingResult.Raised, raised.Raise());
        Assert.Equal(SchedulingResult.Raised, raised.Raise());
        Assert.Equal(2, raised.Calls);
    }
}
