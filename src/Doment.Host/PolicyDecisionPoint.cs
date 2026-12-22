using Doment.Core.Security;

namespace Doment.Host;

public enum Channel : byte
{
    Control = 1,
    Video,
    Audio,
    Input,
    Clipboard,
    Files,
    Terminal,
    Power,
}

public enum Decision
{
    Allow,
    NotPaired,
    Denied,
}

// The host's only authorisation. Used only from the receive thread.
public sealed class PolicyDecisionPoint(Func<DeviceId, Channel, bool> capabilities, IEnumerable<DeviceId> paired)
{
    private readonly Func<DeviceId, Channel, bool> capabilities =
        capabilities ?? throw new ArgumentNullException(nameof(capabilities));
    private readonly HashSet<DeviceId> paired = [.. paired ?? throw new ArgumentNullException(nameof(paired))];

    public static Func<DeviceId, Channel, bool> AllChannels { get; } = static (_, _) => true;

    public Decision Authorize(DeviceId device, Channel channel)
    {
        if (!paired.Contains(device))
        {
            return Decision.NotPaired;
        }

        return capabilities(device, channel) ? Decision.Allow : Decision.Denied;
    }

    public void Add(DeviceId device) => paired.Add(device);

    public void Remove(DeviceId device) => paired.Remove(device);
}
