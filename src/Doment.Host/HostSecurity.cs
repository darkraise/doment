using Doment.Core.Seams;
using Doment.Core.Security;

namespace Doment.Host;

public sealed class HostSecurity(
    IDeviceKey key,
    byte[] name,
    IPairedDeviceStore devices,
    Func<DeviceId, Channel, bool>? capabilities = null
)
{
    public IDeviceKey Key { get; } = key ?? throw new ArgumentNullException(nameof(key));

    public byte[] Name { get; } = name ?? throw new ArgumentNullException(nameof(name));

    public IPairedDeviceStore Devices { get; } = devices ?? throw new ArgumentNullException(nameof(devices));

    public Func<DeviceId, Channel, bool> Capabilities { get; } = capabilities ?? PolicyDecisionPoint.AllChannels;

    // Sessions run in wire format 0 in the clear, with no handshake, as before sealed connections existed.
    public bool ClearSessions { get; init; }
}
