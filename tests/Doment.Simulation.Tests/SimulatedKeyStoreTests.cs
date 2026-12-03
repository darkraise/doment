using Doment.Core.Seams;
using Doment.Core.Tests;

namespace Doment.Simulation.Tests;

public sealed class SimulatedKeyStoreTests : DeviceKeyStoreContract
{
    protected override IDeviceKeyStore CreateStore() => new SimulatedKeyStore();

    protected override IEnumerable<IDeviceKeyStore> FailingStores() =>
        Enum.GetValues<KeyStoreStatus>().Where(s => s != KeyStoreStatus.Ok).Select(s => new SimulatedKeyStore { OpenStatus = s });

    [Fact]
    public void SignFailure()
    {
        var store = new SimulatedKeyStore { SignStatus = KeyStoreStatus.Failed };
        Assert.Equal(KeyStoreStatus.Ok, store.Open(out IDeviceKey? key).Status);
        using (key)
        {
            Assert.NotNull(key);
            var signature = new byte[64];

            Assert.Equal(KeyStoreStatus.Failed, key.Sign("content"u8, signature));
            Assert.All(signature, b => Assert.Equal(0, b));
        }
    }

    [Fact]
    public void SeedsGiveRepeatableIds()
    {
        Assert.Equal(Id(new SimulatedKeyStore(7)), Id(new SimulatedKeyStore(7)));
        Assert.NotEqual(Id(new SimulatedKeyStore(7)), Id(new SimulatedKeyStore(8)));
        Assert.Equal(32, new SimulatedKeyStore(7).PrivateScalar.Length);
    }

    private static Core.Security.DeviceId Id(SimulatedKeyStore store)
    {
        Assert.Equal(KeyStoreStatus.Ok, store.Open(out IDeviceKey? key).Status);
        using (key)
        {
            return key!.Id;
        }
    }
}
