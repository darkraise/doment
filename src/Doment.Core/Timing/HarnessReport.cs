using System.Globalization;
using System.Text.Json;
using Doment.Core.TestStream;
using Doment.Protocol.Media;

namespace Doment.Core.Timing;

/// <summary>Every field of the harness report (spec section 9); stages, delivery and the estimate come from the timeline.</summary>
public sealed record HarnessReportModel
{
    public required uint Session { get; init; }

    public required string Peer { get; init; }

    public required int Width { get; init; }

    public required int Height { get; init; }

    public required int Fps { get; init; }

    public required int RefreshHz { get; init; }

    public required int DeadlineMs { get; init; }

    public required uint Requested { get; init; }

    public required bool Accepted { get; init; }

    public required bool Ended { get; init; }

    public required int ExitCode { get; init; }

    public BusyReason? Busy { get; init; }

    public required IReadOnlyList<KeyValuePair<string, long>> Rejected { get; init; }

    public EndReason? WorkerEnd { get; init; }

    public required long ProbesSent { get; init; }

    public required long ProbesAnswered { get; init; }

    public long? MinRoundTripNs { get; init; }

    public required TimelineSummary Timeline { get; init; }

    public string Transport { get; init; } = "udp";

    public long KeyFrames { get; init; }

    public long RecoveryFrames { get; init; }

    public long FecRecoveredFrames { get; init; }

    public long ReferenceLost { get; init; }

    public long CongestionSkips { get; init; }

    // The verifying sink's first refusal; null when it refused nothing or the client's sink is not a verifying one.
    public SinkRefusal? FirstRefusal { get; init; }
}

public static class HarnessReport
{
    public const string Schema = "doment-harness-report/1";

    public static void Write(Stream destination, HarnessReportModel model, bool frames)
    {
        ArgumentNullException.ThrowIfNull(model);
        TimelineSummary t = model.Timeline;
        using var json = new Utf8JsonWriter(destination);
        json.WriteStartObject();
        json.WriteString("schema", Schema);
        json.WriteString("session", model.Session.ToString("x8", CultureInfo.InvariantCulture));
        json.WriteString("peer", model.Peer);
        json.WriteNumber("width", model.Width);
        json.WriteNumber("height", model.Height);
        json.WriteNumber("fps", model.Fps);
        json.WriteNumber("refreshHz", model.RefreshHz);
        json.WriteNumber("deadlineMs", model.DeadlineMs);
        json.WriteNumber("requested", model.Requested);
        json.WriteBoolean("accepted", model.Accepted);
        json.WriteBoolean("ended", model.Ended);
        json.WriteNumber("exitCode", model.ExitCode);
        Number(json, "busy", model.Busy is { } busy ? (long)busy : null);
        json.WriteStartObject("rejected");
        foreach (KeyValuePair<string, long> rejection in model.Rejected)
        {
            json.WriteNumber(rejection.Key, rejection.Value);
        }

        json.WriteEndObject();
        json.WriteNumber("timingsReceived", t.TimingsReceived);
        if (model.WorkerEnd is { } end)
        {
            json.WriteString("workerEnd", end.Identifier());
        }
        else
        {
            json.WriteNull("workerEnd");
        }

        json.WriteStartObject("clock");
        Number(json, "offsetNs", t.FinalEstimate?.OffsetNs);
        Number(json, "boundNs", t.FinalEstimate?.BoundNs);
        Number(json, "maxBoundNs", t.MaxBoundNs);
        json.WriteNumber("probesSent", model.ProbesSent);
        json.WriteNumber("probesAnswered", model.ProbesAnswered);
        Number(json, "minRoundTripNs", model.MinRoundTripNs);
        json.WriteEndObject();

        json.WriteStartObject("stages");
        Stage(json, "encode", t.Encode);
        Stage(json, "send", t.Send);
        Stage(json, "receive", t.Receive);
        Stage(json, "decode", t.Decode);
        Stage(json, "present", t.Present);
        Stage(json, "endToEnd", t.EndToEnd);
        Stage(json, "encodedToReceived", t.EncodedToReceived);
        json.WriteEndObject();

        json.WriteStartObject("delivery");
        Number(json, "captured", t.Captured);
        Number(json, "skipped", t.Skipped);
        json.WriteNumber("shown", t.Shown);
        json.WriteNumber("onTime", t.OnTime);
        json.WriteNumber("late", t.Late);
        json.WriteNumber("untimed", t.Untimed);
        Number(json, "dropped", t.Dropped);
        Number(json, "ringDrops", t.RingDrops);
        Number(json, "encodeFailed", t.EncodeFailed);
        Number(json, "lostInNetwork", t.LostInNetwork);
        json.WriteNumber("decodeFailed", t.DecodeFailed);
        json.WriteNumber("replaced", t.Replaced);
        json.WriteNumber("refreshes", t.Refreshes);
        json.WriteNumber("duplicated", t.Duplicated);
        json.WriteEndObject();

        json.WriteString("transport", model.Transport);
        json.WriteNumber("keyFrames", model.KeyFrames);
        json.WriteNumber("recoveryFrames", model.RecoveryFrames);
        json.WriteNumber("fecRecoveredFrames", model.FecRecoveredFrames);
        json.WriteNumber("referenceLost", model.ReferenceLost);
        json.WriteNumber("congestionSkips", model.CongestionSkips);
        Sink(json, t, model.FirstRefusal);

        if (frames)
        {
            json.WriteStartArray("frames");
            foreach (FrameRecord f in t.Frames)
            {
                json.WriteStartObject();
                json.WriteNumber("frame", f.Frame);
                Number(json, "captureNs", f.CaptureNs);
                Number(json, "encodedNs", f.EncodedNs);
                Number(json, "sentNs", f.SentNs);
                Number(json, "receivedNs", f.ReceivedNs);
                Number(json, "decodedNs", f.DecodedNs);
                Number(json, "presentedNs", f.PresentedNs);
                Number(json, "offsetNs", f.OffsetNs);
                json.WriteString("class", f.Class);
                json.WriteEndObject();
            }

            json.WriteEndArray();
        }

        json.WriteEndObject();
    }

    // The JSON summary writes the same two fields.
    public static void Sink(Utf8JsonWriter json, TimelineSummary timeline, SinkRefusal? firstRefusal)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(timeline);
        json.WriteStartObject("sink");
        json.WriteNumber("verified", timeline.Verified);
        json.WriteNumber("corrupt", timeline.Corrupt);
        json.WriteNumber("orderBroken", timeline.OrderBroken);
        json.WriteNumber("timingBroken", timeline.TimingBroken);
        json.WriteNumber("captureMismatch", timeline.CaptureMismatch);
        json.WriteEndObject();
        if (firstRefusal is { } refusal)
        {
            json.WriteStartObject("firstRefusal");
            json.WriteNumber("frame", refusal.Frame);
            json.WriteString("rule", refusal.Rule);
            json.WriteNumber("expected", refusal.Expected);
            json.WriteNumber("actual", refusal.Actual);
            json.WriteEndObject();
        }
        else
        {
            json.WriteNull("firstRefusal");
        }
    }

    private static void Stage(Utf8JsonWriter json, string name, StageStats stats)
    {
        json.WriteStartObject(name);
        json.WriteNumber("count", stats.Count);
        Number(json, "p50Ns", stats.P50Ns);
        Number(json, "p99Ns", stats.P99Ns);
        Number(json, "minNs", stats.MinNs);
        Number(json, "maxNs", stats.MaxNs);
        json.WriteEndObject();
    }

    private static void Number(Utf8JsonWriter json, string name, long? value)
    {
        if (value is { } number)
        {
            json.WriteNumber(name, number);
        }
        else
        {
            json.WriteNull(name);
        }
    }
}
