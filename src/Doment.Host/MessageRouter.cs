using Doment.Protocol.Media;
using Doment.Protocol.Secure;

namespace Doment.Host;

public enum RouteOutcome
{
    Handled,
    Denied,
    Revoked,

    // Not something a client may send: no channel, nothing to authorise and nothing to act on. Handled always means
    // the policy allowed the channel.
    Ignored,
}

// Authorises opened client messages: each entry point's channel is checked against the policy, and the endpoint acts
// only on Handled.
public sealed class MessageRouter(PolicyDecisionPoint policy)
{
    public static IReadOnlyList<SecureType> HostSentInner { get; } = [SecureType.Closed, SecureType.Denied];

    // The media format's inner types a client sends. Control (42) is the one type both sides send; it is listed here
    // alone, because the host's own Control datagrams pass no route.
    public static IReadOnlyDictionary<MediaType, Channel> EntryPoints { get; } =
        new Dictionary<MediaType, Channel>
        {
            [MediaType.Control] = Channel.Control,
            [MediaType.Feedback] = Channel.Control,
            [MediaType.Recover] = Channel.Control,
            [MediaType.Probe] = Channel.Control,
            [MediaType.Keepalive] = Channel.Control,
        };

    public static IReadOnlyList<MediaType> HostSent { get; } = [MediaType.Media, MediaType.Timing, MediaType.ProbeReply];

    // The records of a Control datagram a client sends, each authorised on its own channel.
    public static IReadOnlyDictionary<RecordKind, Channel> RecordEntryPoints { get; } =
        new Dictionary<RecordKind, Channel> { [RecordKind.StreamRequest] = Channel.Video, [RecordKind.Bye] = Channel.Control };

    public static IReadOnlyList<RecordKind> HostSentRecords { get; } =
    [RecordKind.StreamAccept, RecordKind.StreamBusy, RecordKind.StreamEnd];

    // Declared after the lists they are built from: static initializers run in textual order.
    private static readonly Channel?[] ChannelOf = BuildTable(EntryPoints, type => (byte)type);
    private static readonly Channel?[] RecordChannelOf = BuildTable(RecordEntryPoints, kind => (byte)kind);

    // Authorises a media-format datagram on its type's channel, before the endpoint reads anything the type carries:
    // for Control (42), before any record. A type that is not an entry point is Ignored.
    public RouteOutcome Route(MediaType type, HostConnection connection, out Channel channel) =>
        Authorize(ChannelOf[(byte)type], connection, out channel);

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
}
