using Doment.Core.Timing;

namespace Doment.Client.Tests;

[Collection(ClientGroup.Name)]
public sealed class RunSummaryTests
{
    private static readonly StageStats Empty = new(0, null, null, null, null);

    [Fact]
    public void JsonSummaryCarriesTheTransportFields()
    {
        KeyValuePair<string, long>[] rejected = [new("length", 2)];
        var report = new HarnessReportModel
        {
            Session = 0x0a0b0c0d,
            Peer = "10.0.0.1:7000",
            Width = 64,
            Height = 64,
            Fps = 60,
            RefreshHz = 60,
            DeadlineMs = 33,
            Requested = 600,
            Accepted = true,
            Ended = true,
            ExitCode = 0,
            Rejected = rejected,
            ProbesSent = 0,
            ProbesAnswered = 0,
            Timeline = new TimelineSummary
            {
                Encode = Empty,
                Send = Empty,
                Receive = Empty,
                Decode = Empty,
                Present = Empty,
                EndToEnd = Empty,
                Frames = [],
            },
        };
        var result = new ClientResult(
            0x0a0b0c0d,
            "10.0.0.1:7000",
            600,
            true,
            590,
            4,
            0,
            6,
            0,
            0,
            1,
            rejected,
            true,
            0,
            null,
            report,
            null,
            Transport: "tcp",
            KeyFrames: 2,
            RecoveryFrames: 3,
            FecRecoveredFrames: 4,
            ReferenceLost: 5,
            CongestionSkips: 6
        );

        Assert.Equal(
            "{\"session\":\"0a0b0c0d\",\"peer\":\"10.0.0.1:7000\",\"requested\":600,\"accepted\":true,\"complete\":590,"
                + "\"incomplete\":4,\"late\":0,\"missing\":6,\"corrupt\":0,\"outOfOrder\":0,\"ringDrops\":1,"
                + "\"rejected\":{\"length\":2},\"ended\":true,\"transport\":\"tcp\",\"keyFrames\":2,\"recoveryFrames\":3,"
                + "\"fecRecoveredFrames\":4,\"referenceLost\":5,\"congestionSkips\":6}",
            result.ToJson()
        );
    }
}
