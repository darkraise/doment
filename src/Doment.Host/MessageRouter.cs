using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Protocol.Skeleton;

namespace Doment.Host;

public delegate void SkeletonHandler(in SkeletonMessage message, HostConnection connection);

public enum RouteOutcome
{
    Handled,
    Denied,
    Revoked,

    // Not something a client may send: no channel, nothing to authorise and nothing to act on. Only the media-format
    // routes answer it; from them Handled always means the policy allowed the channel.
    Ignored,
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

    // The media format's inner types a client sends. Control (42) is the one type both sides send; it is listed here
    // alone, because the host's own Control datagrams pass no route.
    public static IReadOnlyDictionary<MediaType, Channel> MediaEntryPoints { get; } =
        new Dictionary<MediaType, Channel>
        {
            [MediaType.Control] = Channel.Control,
            [MediaType.Feedback] = Channel.Control,
            [MediaType.Recover] = Channel.Control,
            [MediaType.Probe] = Channel.Control,
            [MediaType.Keepalive] = Channel.Control,
        };

    public static IReadOnlyList<MediaType> MediaHostSent { get; } = [MediaType.Media, MediaType.Timing, MediaType.ProbeReply];

    // The records of a Control datagram a client sends, each authorised on its own channel.
    public static IReadOnlyDictionary<RecordKind, Channel> RecordEntryPoints { get; } =
        new Dictionary<RecordKind, Channel> { [RecordKind.StreamRequest] = Channel.Video, [RecordKind.Bye] = Channel.Control };

    public static IReadOnlyList<RecordKind> HostSentRecords { get; } =
    [RecordKind.StreamAccept, RecordKind.StreamBusy, RecordKind.StreamEnd];

    // Declared after the lists they are built from: static initializers run in textual order.
    private static readonly Channel?[] ChannelOf = BuildChannelTable();
    private static readonly Channel?[] MediaChannelOf = BuildTable(MediaEntryPoints, type => (byte)type);
    private static readonly Channel?[] RecordChannelOf = BuildTable(RecordEntryPoints, kind => (byte)kind);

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

    // Authorises a media-format datagram on its type's channel, before the endpoint reads anything the type carries:
    // for Control (42), before any record. A type that is not an entry point is Ignored.
    public RouteOutcome Route(MediaType type, HostConnection connection, out Channel channel) =>
        Authorize(MediaChannelOf[(byte)type], connection, out channel);

    // Authorises one record of a Control datagram the type's route has let through. A kind that is not an entry point
    // is Ignored.
    public RouteOutcome AuthorizeRecord(RecordKind kind, HostConnection connection, out Channel channel) =>
        Authorize(RecordChannelOf[(byte)kind], connection, out channel);

    private RouteOutcome Authorize(Channel? entryPoint, HostConnection connection, out Channel channel)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (entryPoint is not Channel mapped)
        {
            channel = default;
            return RouteOutcome.Ignored;
        }

        channel = mapped;
        if (policy.Authorize(connection.Device, mapped) == Decision.Allow)
        {
            return RouteOutcome.Handled;
        }

        return mapped == Channel.Control ? RouteOutcome.Revoked : RouteOutcome.Denied;
    }

    private static Channel?[] BuildTable<T>(IReadOnlyDictionary<T, Channel> entryPoints, Func<T, byte> index)
        where T : notnull
    {
        var table = new Channel?[byte.MaxValue + 1];
        foreach ((T key, Channel channel) in entryPoints)
        {
            table[index(key)] = channel;
        }

        return table;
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
