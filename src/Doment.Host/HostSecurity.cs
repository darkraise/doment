using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Protocol.Secure;

namespace Doment.Host;

public sealed class HostSecurity(
    IDeviceKey key,
    byte[] name,
    IPairedDeviceStore devices,
    Func<DeviceId, Channel, bool>? capabilities = null
)
{
    public IDeviceKey Key { get; } = key ?? throw new ArgumentNullException(nameof(key));

    // Checked here, not at the first PairHello, which would throw on the receive thread.
    public byte[] Name { get; } =
        DeviceName.IsValid(name ?? throw new ArgumentNullException(nameof(name)))
            ? name
            : throw new ArgumentException("name breaks the device name rules", nameof(name));

    public IPairedDeviceStore Devices { get; } = devices ?? throw new ArgumentNullException(nameof(devices));

    public Func<DeviceId, Channel, bool> Capabilities { get; } = capabilities ?? PolicyDecisionPoint.AllChannels;
}
