using Doment.Core.Security;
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
}
