using Doment.Protocol.Secure;
using Doment.Protocol.Skeleton;

namespace Doment.Host;

public delegate void SkeletonHandler(in SkeletonMessage message, HostConnection connection);

public enum RouteOutcome
{
    Handled,
    Denied,
    Revoked,
}

// The endpoint's only dispatch of opened client messages: each entry point's channel is authorised before its handler runs.
public sealed class MessageRouter(PolicyDecisionPoint policy)
{
    private readonly SkeletonHandler?[] handlers = new SkeletonHandler?[byte.MaxValue + 1];

    public static IReadOnlyDictionary<MessageType, Channel> EntryPoints { get; } =
        new Dictionary<MessageType, Channel>
        {
            [MessageType.Hello] = Channel.Video,
            [MessageType.Keepalive] = Channel.Control,
            [MessageType.Probe] = Channel.Control,
            [MessageType.Bye] = Channel.Control,
        };

    public static IReadOnlyList<MessageType> HostSent { get; } =
    [MessageType.Accept, MessageType.Busy, MessageType.Fragment, MessageType.End, MessageType.Timing, MessageType.ProbeReply];

    public static IReadOnlyList<SecureType> HostSentInner { get; } = [SecureType.Closed, SecureType.Denied];

    // Declared after EntryPoints: static initializers run in textual order.
    private static readonly Channel?[] ChannelOf = BuildChannelTable();

    public void Register(MessageType type, SkeletonHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (!EntryPoints.ContainsKey(type))
        {
            throw new ArgumentException($"{type} is not a message type a client sends", nameof(type));
        }

        handlers[(byte)type] = handler;
    }

    // A type that is not an entry point is ignored as Handled with channel 0: it reaches no handler, so there is
    // nothing to authorise. An entry point is authorised whether or not a handler is registered for it.
    public RouteOutcome Route(in SkeletonMessage message, HostConnection connection, out Channel channel)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (ChannelOf[(byte)message.Type] is not Channel mapped)
        {
            channel = default;
            return RouteOutcome.Handled;
        }

        channel = mapped;
        if (policy.Authorize(connection.Device, mapped) != Decision.Allow)
        {
            return mapped == Channel.Control ? RouteOutcome.Revoked : RouteOutcome.Denied;
        }

        handlers[(byte)message.Type]?.Invoke(message, connection);
        return RouteOutcome.Handled;
    }

    private static Channel?[] BuildChannelTable()
    {
        var table = new Channel?[byte.MaxValue + 1];
        foreach ((MessageType type, Channel channel) in EntryPoints)
        {
            table[(byte)type] = channel;
        }

        return table;
    }
}
