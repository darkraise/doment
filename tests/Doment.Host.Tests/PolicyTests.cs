using Doment.Core.Security;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Protocol.Skeleton;

namespace Doment.Host.Tests;

[Collection(HostGroup.Name)]
public sealed class PolicyTests
{
    private static readonly DeviceId Device = DeviceId.FromHash(new byte[32]);

    // Only a channel some entry point maps to can be refused on a route; the others take no message type yet.
    public static TheoryData<Channel> RoutedChannels => [.. MessageRouter.EntryPoints.Values.Distinct().Order()];

    [Fact]
    public void EveryTypeIsRoutedOrHostSent()
    {
        foreach (MessageType type in Enum.GetValues<MessageType>())
        {
            int places = (MessageRouter.EntryPoints.ContainsKey(type) ? 1 : 0) + MessageRouter.HostSent.Count(t => t == type);
            Assert.True(places == 1, $"{type} is in {places} of EntryPoints and HostSent");
        }

        Assert.Equal([SecureType.Closed, SecureType.Denied], MessageRouter.HostSentInner.Order());

        MessageType[] clientSent = [MessageType.Hello, MessageType.Keepalive, MessageType.Probe, MessageType.Bye];
        Assert.Equal(clientSent.Order(), MessageRouter.EntryPoints.Keys.Order());
        Assert.Equal(Channel.Video, MessageRouter.EntryPoints[MessageType.Hello]);
        Assert.Equal(Channel.Control, MessageRouter.EntryPoints[MessageType.Keepalive]);
        Assert.Equal(Channel.Control, MessageRouter.EntryPoints[MessageType.Probe]);
        Assert.Equal(Channel.Control, MessageRouter.EntryPoints[MessageType.Bye]);
    }

    [Theory]
    [MemberData(nameof(RoutedChannels))]
    public void RefusedChannelRunsNoHandler(Channel refused)
    {
        var policy = new PolicyDecisionPoint((_, channel) => channel != refused, [Device]);
        var router = new MessageRouter(policy);
        var ran = new List<MessageType>();
        foreach (MessageType type in MessageRouter.EntryPoints.Keys)
        {
            router.Register(type, (in SkeletonMessage message, HostConnection _) => ran.Add(message.Type));
        }

        var connection = new HostConnection(Device);
        foreach ((MessageType type, Channel mapped) in MessageRouter.EntryPoints)
        {
            ran.Clear();
            var message = new SkeletonMessage { Type = type };

            RouteOutcome outcome = router.Route(message, connection, out Channel channel);

            Assert.Equal(mapped, channel);
            if (mapped == refused)
            {
                Assert.Equal(mapped == Channel.Control ? RouteOutcome.Revoked : RouteOutcome.Denied, outcome);
                Assert.Empty(ran);
            }
            else
            {
                Assert.Equal(RouteOutcome.Handled, outcome);
                Assert.Equal([type], ran);
            }
        }

        if (refused is not (Channel.Control or Channel.Video))
        {
            Assert.DoesNotContain(refused, MessageRouter.EntryPoints.Values);
        }
    }

    [Fact]
    public void PairedSetDecides()
    {
        var policy = new PolicyDecisionPoint(PolicyDecisionPoint.AllChannels, []);

        Assert.Equal(Decision.NotPaired, policy.Authorize(Device, Channel.Control));

        policy.Add(Device);
        foreach (Channel channel in Enum.GetValues<Channel>())
        {
            Assert.Equal(Decision.Allow, policy.Authorize(Device, channel));
        }

        policy.Remove(Device);
        Assert.Equal(Decision.NotPaired, policy.Authorize(Device, Channel.Video));

        var router = new MessageRouter(policy);
        Assert.Throws<ArgumentException>(() =>
            router.Register(MessageType.Accept, (in SkeletonMessage _, HostConnection _) => { })
        );
    }

    [Fact]
    public void RefusedPairedDeviceIsDenied()
    {
        var policy = new PolicyDecisionPoint((_, channel) => channel != Channel.Video, [Device]);

        Assert.Equal(Decision.Denied, policy.Authorize(Device, Channel.Video));
        Assert.Equal(Decision.Allow, policy.Authorize(Device, Channel.Control));
    }

    [Fact]
    public void a29_every_inner_type_and_record_kind_is_in_exactly_one_list_and_type_42_is_the_one_both_sides_send()
    {
        foreach (MediaType type in Enum.GetValues<MediaType>())
        {
            int places =
                (MessageRouter.MediaEntryPoints.ContainsKey(type) ? 1 : 0) + MessageRouter.MediaHostSent.Count(t => t == type);
            Assert.True(places == 1, $"{type} is in {places} of MediaEntryPoints and MediaHostSent");
        }

        foreach (RecordKind kind in Enum.GetValues<RecordKind>())
        {
            int places =
                (MessageRouter.RecordEntryPoints.ContainsKey(kind) ? 1 : 0) + MessageRouter.HostSentRecords.Count(k => k == kind);
            Assert.True(places == 1, $"{kind} is in {places} of RecordEntryPoints and HostSentRecords");
        }

        // Type 42 is the one inner type both sides send. It is listed once, as an entry point, because what the
        // client sends is what must be authorised; the host's own Control datagrams pass no route.
        const MediaType bothSidesSend = MediaType.Control;
        Assert.Equal(42, (byte)bothSidesSend);
        Assert.Equal(Channel.Control, MessageRouter.MediaEntryPoints[bothSidesSend]);
        Assert.DoesNotContain(bothSidesSend, MessageRouter.MediaHostSent);

        MediaType[] clientSent = [MediaType.Control, MediaType.Feedback, MediaType.Recover, MediaType.Probe, MediaType.Keepalive];
        Assert.Equal(clientSent.Order(), MessageRouter.MediaEntryPoints.Keys.Order());
        Assert.All(MessageRouter.MediaEntryPoints.Values, channel => Assert.Equal(Channel.Control, channel));
        Assert.Equal([MediaType.Media, MediaType.Timing, MediaType.ProbeReply], MessageRouter.MediaHostSent.Order());

        Assert.Equal([RecordKind.StreamRequest, RecordKind.Bye], MessageRouter.RecordEntryPoints.Keys.Order());
        Assert.Equal(Channel.Video, MessageRouter.RecordEntryPoints[RecordKind.StreamRequest]);
        Assert.Equal(Channel.Control, MessageRouter.RecordEntryPoints[RecordKind.Bye]);
        Assert.Equal(
            [RecordKind.StreamAccept, RecordKind.StreamBusy, RecordKind.StreamEnd],
            MessageRouter.HostSentRecords.Order()
        );

        Assert.Equal([SecureType.Closed, SecureType.Denied], MessageRouter.HostSentInner.Order());
    }

    [Fact]
    public void StreamRequestNeedsVideo()
    {
        var policy = new PolicyDecisionPoint((_, channel) => channel != Channel.Video, [Device]);
        var router = new MessageRouter(policy);
        var connection = new HostConnection(Device);

        Assert.Equal(RouteOutcome.Denied, router.AuthorizeRecord(RecordKind.StreamRequest, connection, out Channel channel));
        Assert.Equal(Channel.Video, channel);
        Assert.Equal(RouteOutcome.Handled, router.AuthorizeRecord(RecordKind.Bye, connection, out channel));
        Assert.Equal(Channel.Control, channel);

        policy.Remove(Device);

        Assert.Equal(RouteOutcome.Revoked, router.AuthorizeRecord(RecordKind.Bye, connection, out channel));
        Assert.Equal(Channel.Control, channel);
        Assert.Equal(RouteOutcome.Denied, router.AuthorizeRecord(RecordKind.StreamRequest, connection, out channel));
        Assert.Equal(Channel.Video, channel);
    }

    [Fact]
    public void RecordsAndMediaTypesOnARefusedControlChannelAreRevoked()
    {
        var router = new MessageRouter(new PolicyDecisionPoint((_, channel) => channel != Channel.Control, [Device]));
        var connection = new HostConnection(Device);

        Assert.Equal(RouteOutcome.Revoked, router.AuthorizeRecord(RecordKind.Bye, connection, out Channel channel));
        Assert.Equal(Channel.Control, channel);
        Assert.Equal(RouteOutcome.Handled, router.AuthorizeRecord(RecordKind.StreamRequest, connection, out channel));
        Assert.Equal(Channel.Video, channel);

        foreach (MediaType type in MessageRouter.MediaEntryPoints.Keys)
        {
            Assert.Equal(RouteOutcome.Revoked, router.Route(type, connection, out channel));
            Assert.Equal(Channel.Control, channel);
        }
    }

    [Fact]
    public void MediaTypesAreAuthorisedOnTheirChannel()
    {
        var asked = new List<Channel>();
        var policy = new PolicyDecisionPoint(
            (_, channel) =>
            {
                asked.Add(channel);
                return true;
            },
            [Device]
        );
        var router = new MessageRouter(policy);
        var connection = new HostConnection(Device);

        foreach ((MediaType type, Channel mapped) in MessageRouter.MediaEntryPoints)
        {
            asked.Clear();
            Assert.Equal(RouteOutcome.Handled, router.Route(type, connection, out Channel channel));
            Assert.Equal(mapped, channel);
            Assert.Equal([mapped], asked);
        }

        policy.Remove(Device);
        foreach (MediaType type in MessageRouter.MediaEntryPoints.Keys)
        {
            Assert.Equal(RouteOutcome.Revoked, router.Route(type, connection, out Channel channel));
            Assert.Equal(Channel.Control, channel);
        }
    }

    // A type or record kind only the host sends, or a byte that names none, is never Handled, whatever the policy
    // would say: here the device is paired and allowed everything.
    [Fact]
    public void WhatOnlyTheHostSendsIsIgnored()
    {
        int asked = 0;
        var policy = new PolicyDecisionPoint(
            (_, _) =>
            {
                asked++;
                return true;
            },
            [Device]
        );
        var router = new MessageRouter(policy);
        var connection = new HostConnection(Device);

        foreach (MediaType type in MessageRouter.MediaHostSent.Append((MediaType)41).Append((MediaType)50).Append((MediaType)255))
        {
            Assert.Equal(RouteOutcome.Ignored, router.Route(type, connection, out Channel channel));
            Assert.Equal(default, channel);
        }

        foreach (
            RecordKind kind in MessageRouter.HostSentRecords.Append((RecordKind)0).Append((RecordKind)6).Append((RecordKind)255)
        )
        {
            Assert.Equal(RouteOutcome.Ignored, router.AuthorizeRecord(kind, connection, out Channel channel));
            Assert.Equal(default, channel);
        }

        Assert.Equal(0, asked);
        Assert.Throws<ArgumentNullException>(() => router.Route(MediaType.Control, null!, out _));
        Assert.Throws<ArgumentNullException>(() => router.AuthorizeRecord(RecordKind.Bye, null!, out _));
    }
}
