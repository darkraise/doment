using Doment.Core.Seams;
using Doment.Simulation;

namespace Doment.Host.Tests;

[Collection(HostGroup.Name)]
public sealed class HostSecurityTests
{
    [Fact]
    public void RefusesABadNameAtConstruction()
    {
        new SimulatedKeyStore().Open(out IDeviceKey? key);

        Assert.Throws<ArgumentException>(() => new HostSecurity(key!, [], new SimulatedPairedDevices()));
        Assert.Throws<ArgumentException>(() => new HostSecurity(key!, [0x07], new SimulatedPairedDevices()));
    }
}
