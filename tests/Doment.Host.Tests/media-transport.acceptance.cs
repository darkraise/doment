using Doment.Core.Security;
using Doment.Protocol.Media;

namespace Doment.Host.Tests;

[Collection(HostGroup.Name)]
public sealed class MediaTransportHostAcceptance
{
    private static readonly DeviceId Device = DeviceId.FromHash(new byte[32]);

    [Fact]
    public void A29_every_inner_type_and_record_kind_is_in_exactly_one_of_the_four_lists()
    {
        foreach (MediaType type in Enum.GetValues<MediaType>())
        {
            bool entry = MessageRouter.EntryPoints.ContainsKey(type);
            bool hostSent = MessageRouter.HostSent.Contains(type);
            Assert.True(entry ^ hostSent, $"{type} (type {(byte)type}): EntryPoints {entry}, HostSent {hostSent}");
        }
        foreach (RecordKind kind in Enum.GetValues<RecordKind>())
        {
            bool entry = MessageRouter.RecordEntryPoints.ContainsKey(kind);
            bool hostSent = MessageRouter.HostSentRecords.Contains(kind);
            Assert.True(entry ^ hostSent, $"{kind}: RecordEntryPoints {entry}, HostSentRecords {hostSent}");
        }

        Assert.Equal(8, Enum.GetValues<MediaType>().Length);
        Assert.Equal(5, Enum.GetValues<RecordKind>().Length);
        Assert.Equal((byte)42, (byte)MediaType.Control);
        Assert.Contains(MediaType.Control, MessageRouter.EntryPoints.Keys);
    }

    [Fact]
    public void A29_a_stream_request_from_a_device_without_the_video_capability_is_denied()
    {
        var policy = new PolicyDecisionPoint((_, channel) => channel != Channel.Video, [Device]);
        var router = new MessageRouter(policy);
        var connection = new HostConnection(Device);

        Assert.Equal(RouteOutcome.Denied, router.AuthorizeRecord(RecordKind.StreamRequest, connection, out Channel channel));
        Assert.Equal(Channel.Video, channel);
        Assert.Equal(RouteOutcome.Handled, router.AuthorizeRecord(RecordKind.Bye, connection, out _));
        Assert.Equal(RouteOutcome.Handled, router.Route(MediaType.Control, connection, out _));
    }

    [Fact]
    public void A29_a_stream_request_from_a_device_with_the_capability_is_handled()
    {
        var router = new MessageRouter(new PolicyDecisionPoint(PolicyDecisionPoint.AllChannels, [Device]));

        Assert.Equal(RouteOutcome.Handled, router.AuthorizeRecord(RecordKind.StreamRequest, new HostConnection(Device), out _));
    }
}
