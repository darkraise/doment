using Doment.Core.Seams;
using Doment.Protocol.Media;
using Doment.Simulation;

namespace Doment.Core.Tests;

/// <summary>
/// Acceptance tests of the media sources spec that step the transport cores over the link model in virtual time.
/// </summary>
[Collection(TimedGroup.Name)]
public sealed class MediaSourcesAcceptance
{
    // Media transport's A7 (1% random loss, seed 7), A8 (5%, seed 8), A9 (Gilbert-Elliott 0.002 / 0.25 / 1.0, seed 9)
    // and A31 (frame 600 and the first recovery frame dropped, 1,200 frames) runs, at their settings in
    // media-transport.acceptance.cs.
    [Theory]
    [InlineData("a7")]
    [InlineData("a8")]
    [InlineData("a9")]
    [InlineData("a31")]
    public void decode_order_follows_references_under_loss(string run)
    {
        ScenarioResult result = new TransportScenario(Settings(run)).Run();
        IReadOnlyList<DecodedRecord> order = result.DecodeOrder;

        Assert.NotEmpty(order);
        Assert.Equal(FrameKind.Key, order[0].Kind);
        for (int i = 0; i < order.Count; i++)
        {
            DecodedRecord record = order[i];
            if (i > 0)
            {
                Assert.True(record.Frame > order[i - 1].Frame, $"{run}: frame {record.Frame} follows {order[i - 1].Frame}");
            }
            switch (record.Kind)
            {
                case FrameKind.Key:
                    Assert.True(
                        record.Reference == record.Frame,
                        $"{run}: key frame {record.Frame} references {record.Reference}"
                    );
                    break;
                case FrameKind.Delta:
                    Assert.True(i > 0, $"{run}: delta frame {record.Frame} is decoded first");
                    Assert.True(
                        record.Reference == order[i - 1].Frame,
                        $"{run}: delta frame {record.Frame} references {record.Reference}, previous {order[i - 1].Frame}"
                    );
                    break;
                default:
                    bool known = false;
                    for (int j = Math.Max(0, i - 64); j < i; j++)
                    {
                        known |= order[j].Frame == record.Reference;
                    }
                    Assert.True(
                        known && record.Reference < record.Frame,
                        $"{run}: recovery frame {record.Frame} references {record.Reference}"
                    );
                    break;
            }
        }
    }

    private static ScenarioSettings Settings(string run) =>
        run switch
        {
            "a7" => Minute(LinkProfile.Default with { Loss = 0.01 }, 7),
            "a8" => Minute(LinkProfile.Default with { Loss = 0.05 }, 8),
            "a9" => Minute(LinkProfile.Default with { Burst = new GilbertElliott(0.002, 0.25, 1.0) }, 9),
            _ => new ScenarioSettings { Frames = 1200, Drop = DroppedRecovery() },
        };

    private static ScenarioSettings Minute(LinkProfile link, ulong seed) =>
        new()
        {
            Frames = 7200,
            Down = link,
            Up = link,
            Seed = seed,
        };

    private static Func<ScenarioPacket, bool> DroppedRecovery()
    {
        uint? answer = null;
        return packet =>
        {
            if (!packet.Down || packet.Type != MediaType.Media)
            {
                return false;
            }
            if (packet.Recovery && answer is null)
            {
                answer = packet.Frame;
            }
            return packet.Frame == 600 || packet.Frame == answer;
        };
    }
}
