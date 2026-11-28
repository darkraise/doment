using System.Net;

namespace Doment.Bench;

internal enum NatBehaviour
{
    EndpointIndependent,
    AddressDependent,
    AddressAndPortDependent,
}

internal enum PortPolicy
{
    Preserve,
    Random,
}

internal readonly record struct PortRange(int Low, int High)
{
    public static PortRange Default { get; } = new(32768, 60999);

    public bool Contains(int port) => port >= Low && port <= High;

    public override string ToString() => $"{Low}-{High}";
}

internal sealed record QueueProfile(double DelayMs, double JitterMs, double LossPercent, long? RateKbps, int QueueBytes)
{
    public const int DefaultQueueBytes = 65536;

    public static QueueProfile None { get; } = new(0, 0, 0, null, DefaultQueueBytes);
}

internal sealed record NetworkSpec(string Name, IPNetwork Subnet);

internal sealed record NatSpec(
    string Name,
    string Inside,
    string Outside,
    IPAddress Address,
    NatBehaviour Mapping,
    NatBehaviour Filtering,
    PortPolicy Ports,
    int MappingTimeoutSeconds,
    QueueProfile InsideUp,
    QueueProfile InsideDown,
    QueueProfile OutsideUp,
    QueueProfile OutsideDown
);

internal sealed record NodeSpec(
    string Name,
    string Network,
    IPAddress Address,
    IReadOnlyList<string> Command,
    IReadOnlyDictionary<string, string> Env,
    bool Wait,
    QueueProfile Up,
    QueueProfile Down,
    int ClockOffsetSeconds = 0
);

internal abstract record ScenarioResult;

internal sealed record Scenario(
    ulong Seed,
    int TimeoutSeconds,
    IReadOnlyList<NetworkSpec> Networks,
    IReadOnlyList<NatSpec> Nats,
    IReadOnlyList<NodeSpec> Nodes
) : ScenarioResult
{
    public const int DefaultTimeoutSeconds = 60;
}

internal sealed record ScenarioError(string JsonPath, string Message) : ScenarioResult;
