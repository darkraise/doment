using Doment.Core.Security;

namespace Doment.Host;

public sealed class HostConnection(DeviceId device)
{
    public DeviceId Device { get; } = device;
}
