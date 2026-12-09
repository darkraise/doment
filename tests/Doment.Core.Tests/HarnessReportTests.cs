using System.Text;
using System.Text.Json;
using Doment.Core.Timing;
using Doment.Protocol.Media;

namespace Doment.Core.Tests;

public sealed class HarnessReportTests
{
    private static readonly StageStats Empty = new(0, null, null, null, null);
    private static readonly StageStats Some = new(3, 10, 20, 5, 30);

    private static HarnessReportModel Model(IReadOnlyList<FrameRecord> frames) =>
        new()
        {
            Session = 0x0a0b0c0d,
            Peer = "10.0.0.1:47000",
            Width = 64,
            Height = 64,
            Fps = 60,
            RefreshHz = 60,
            DeadlineMs = 33,
            Requested = 600,
            Accepted = true,
            Ended = true,
            ExitCode = 0,
            Busy = null,
            Rejected = [new("length", 2)],
            WorkerEnd = EndReason.Done,
            ProbesSent = 50,
            ProbesAnswered = 49,
            MinRoundTripNs = null,
            Timeline = new TimelineSummary
            {
                Encode = Some,
                Send = Some,
                Receive = Empty,
                Decode = Some,
                Present = Some,
                EndToEnd = Some,
                Captured = 600,
                Skipped = 0,
                Dropped = 1,
                RingDrops = null,
                EncodeFailed = 0,
                LostInNetwork = 1,
                Shown = 599,
                OnTime = 598,
                Late = 1,
                Refreshes = 600,
                Duplicated = 1,
                TimingsReceived = 599,
                FinalEstimate = new OffsetEstimate(-7, 100, 200),
                MaxBoundNs = 150,
                Frames = frames,
            },
        };

    private static (string Text, JsonElement Root) Write(HarnessReportModel model, bool frames)
    {
        using var stream = new MemoryStream();
        HarnessReport.Write(stream, model, frames);
        string text = Encoding.UTF8.GetString(stream.ToArray());
        return (text, JsonDocument.Parse(text).RootElement.Clone());
    }

    private static string Shape(JsonElement e) =>
        e.ValueKind switch
        {
            JsonValueKind.Object => "{" + string.Join(",", e.EnumerateObject().Select(p => p.Name + ":" + Shape(p.Value))) + "}",
            JsonValueKind.Array => "[]",
            JsonValueKind.True or JsonValueKind.False => "b",
            JsonValueKind.Number => "n",
            JsonValueKind.String => "s",
            _ => "null",
        };

    [Fact]
    public void Schema()
    {
        (string text, JsonElement root) = Write(Model([]), frames: false);

        const string stats = "{count:n,p50Ns:n,p99Ns:n,minNs:n,maxNs:n}";
        const string none = "{count:n,p50Ns:null,p99Ns:null,minNs:null,maxNs:null}";
        Assert.Equal(
            "{schema:s,session:s,peer:s,width:n,height:n,fps:n,refreshHz:n,deadlineMs:n,requested:n,accepted:b,ended:b,"
                + "exitCode:n,busy:null,rejected:{length:n},timingsReceived:n,workerEnd:s,"
                + "clock:{offsetNs:n,boundNs:n,maxBoundNs:n,probesSent:n,probesAnswered:n,minRoundTripNs:null},"
                + $"stages:{{encode:{stats},send:{stats},receive:{none},decode:{stats},present:{stats},endToEnd:{stats},encodedToReceived:{none}}},"
                + "delivery:{captured:n,skipped:n,shown:n,onTime:n,late:n,untimed:n,dropped:n,ringDrops:null,encodeFailed:n,"
                + "lostInNetwork:n,decodeFailed:n,replaced:n,refreshes:n,duplicated:n},"
                + "transport:s,keyFrames:n,recoveryFrames:n,fecRecoveredFrames:n,referenceLost:n,congestionSkips:n,"
                + "sink:{verified:n,corrupt:n,orderBroken:n,timingBroken:n,captureMismatch:n},firstRefusal:null}",
            Shape(root)
        );
        Assert.StartsWith("{\"schema\":\"doment-harness-report/1\",", text, StringComparison.Ordinal);
        Assert.Equal("0a0b0c0d", root.GetProperty("session").GetString());
        Assert.Equal("done", root.GetProperty("workerEnd").GetString());
        Assert.Equal(-7, root.GetProperty("clock").GetProperty("offsetNs").GetInt64());
        Assert.Equal(150, root.GetProperty("clock").GetProperty("maxBoundNs").GetInt64());
        Assert.Equal(20, root.GetProperty("stages").GetProperty("encode").GetProperty("p99Ns").GetInt64());
        Assert.Equal(598, root.GetProperty("delivery").GetProperty("onTime").GetInt64());
    }

    [Fact]
    public void CarriesTransportCounters()
    {
        HarnessReportModel model = Model([]) with
        {
            Transport = "tcp",
            KeyFrames = 2,
            RecoveryFrames = 3,
            FecRecoveredFrames = 4,
            ReferenceLost = 5,
            CongestionSkips = 6,
        };

        (string text, JsonElement root) = Write(model, frames: true);

        Assert.Equal("tcp", root.GetProperty("transport").GetString());
        Assert.Equal(2, root.GetProperty("keyFrames").GetInt64());
        Assert.Equal(3, root.GetProperty("recoveryFrames").GetInt64());
        Assert.Equal(4, root.GetProperty("fecRecoveredFrames").GetInt64());
        Assert.Equal(5, root.GetProperty("referenceLost").GetInt64());
        Assert.Equal(6, root.GetProperty("congestionSkips").GetInt64());
        Assert.EndsWith(
            ",\"transport\":\"tcp\",\"keyFrames\":2,\"recoveryFrames\":3,\"fecRecoveredFrames\":4,\"referenceLost\":5,"
                + "\"congestionSkips\":6,\"sink\":{\"verified\":0,\"corrupt\":0,\"orderBroken\":0,\"timingBroken\":0,"
                + "\"captureMismatch\":0},\"firstRefusal\":null,\"frames\":[]}",
            text,
            StringComparison.Ordinal
        );
        Assert.Equal("udp", Write(Model([]), frames: false).Root.GetProperty("transport").GetString());
    }

    [Fact]
    public void Frames()
    {
        FrameRecord[] frames =
        [
            new(0, 1, 2, 3, 4, 5, 6, -7, "onTime"),
            new(1, null, null, null, 14, null, null, null, "decodeFailed"),
            new(3, 31, 32, 33, null, null, null, -7, "lostInNetwork"),
        ];

        (_, JsonElement root) = Write(Model(frames), frames: true);

        JsonElement[] written = [.. root.GetProperty("frames").EnumerateArray()];
        Assert.Equal(frames.Length, written.Length);
        for (int i = 0; i < frames.Length; i++)
        {
            FrameRecord f = frames[i];
            JsonElement w = written[i];
            Assert.Equal(
                "{frame:n,captureNs:_,encodedNs:_,sentNs:_,receivedNs:_,decodedNs:_,presentedNs:_,offsetNs:_,class:s}",
                Shape(w)
                    .Replace(":null", ":_", StringComparison.Ordinal)
                    .Replace(":n,", ":_,", StringComparison.Ordinal)
                    .Replace("{frame:_", "{frame:n", StringComparison.Ordinal)
            );
            Assert.Equal(f.Frame, w.GetProperty("frame").GetUInt32());
            Assert.Equal(f.CaptureNs, Nullable(w, "captureNs"));
            Assert.Equal(f.EncodedNs, Nullable(w, "encodedNs"));
            Assert.Equal(f.SentNs, Nullable(w, "sentNs"));
            Assert.Equal(f.ReceivedNs, Nullable(w, "receivedNs"));
            Assert.Equal(f.DecodedNs, Nullable(w, "decodedNs"));
            Assert.Equal(f.PresentedNs, Nullable(w, "presentedNs"));
            Assert.Equal(f.OffsetNs, Nullable(w, "offsetNs"));
            Assert.Equal(f.Class, w.GetProperty("class").GetString());
        }

        static long? Nullable(JsonElement e, string name) =>
            e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).GetInt64();
    }
}
