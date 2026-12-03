using Doment.Core.Seams;
using Doment.Core.Security;

namespace Doment.Simulation;

public sealed class SimulatedKeyStore : IDeviceKeyStore
{
    private readonly EcdsaDeviceKey deviceKey;

    public SimulatedKeyStore(int? seed = null)
    {
        if (seed is int value)
        {
            var random = new Random(value);
            var scalar = new byte[32];
            EcdsaDeviceKey? drawn;
            do
            {
                random.NextBytes(scalar);
                drawn = EcdsaDeviceKey.FromScalar(scalar);
            } while (drawn is null);

            deviceKey = drawn;
        }
        else
        {
            deviceKey = EcdsaDeviceKey.Generate();
        }

        PrivateScalar = new byte[32];
        deviceKey.ExportScalar(PrivateScalar);
    }

    public KeyStoreStatus OpenStatus { get; set; } = KeyStoreStatus.Ok;

    public KeyStoreStatus SignStatus { get; set; } = KeyStoreStatus.Ok;

    public byte[] PrivateScalar { get; }

    public KeyStoreResult Open(out IDeviceKey? key)
    {
        if (OpenStatus != KeyStoreStatus.Ok)
        {
            key = null;
            return new(OpenStatus, "simulated", $"simulated {OpenStatus}");
        }

        key = new Key(this);
        return new(KeyStoreStatus.Ok, null, null);
    }

    // The store owns the key; disposing a handed-out key leaves it usable for the next Open.
    private sealed class Key(SimulatedKeyStore store) : IDeviceKey
    {
        public DeviceId Id => store.deviceKey.Id;

        public ReadOnlyMemory<byte> PublicKey => store.deviceKey.PublicKey;

        public KeyStoreStatus Sign(ReadOnlySpan<byte> content, Span<byte> signature) =>
            store.SignStatus == KeyStoreStatus.Ok ? store.deviceKey.Sign(content, signature) : store.SignStatus;

        public void Dispose() { }
    }
}
