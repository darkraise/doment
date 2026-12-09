using System.Globalization;
using System.Text;
using System.Text.Json;
using Doment.Core.Timing;
using Doment.Protocol.Media;

namespace Doment.Client;

public sealed record ClientResult(
    uint Session,
    string Peer,
    uint Requested,
    bool Accepted,
    long Complete,
    long Incomplete,
    long Late,
    long Missing,
    long Corrupt,
    long OutOfOrder,
    uint RingDrops,
    IReadOnlyList<KeyValuePair<string, long>> Rejected,
    bool Ended,
    int ExitCode,
    BusyReason? Busy,
    HarnessReportModel Report,
    string? Failure,
    string? UntrustedKey = null,
    bool NoCommonSuite = false,
    string Transport = "udp",
    long KeyFrames = 0,
    long RecoveryFrames = 0,
    long FecRecoveredFrames = 0,
    long ReferenceLost = 0,
    long CongestionSkips = 0
)
{
    // One line: the thirteen fields in the spec's order, the six transport fields, then the sink's two from the report;
    // ExitCode, Busy, Report, Failure, UntrustedKey and NoCommonSuite are not written.
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteString("session", Session.ToString("x8", CultureInfo.InvariantCulture));
            json.WriteString("peer", Peer);
            json.WriteNumber("requested", Requested);
            json.WriteBoolean("accepted", Accepted);
            json.WriteNumber("complete", Complete);
            json.WriteNumber("incomplete", Incomplete);
            json.WriteNumber("late", Late);
            json.WriteNumber("missing", Missing);
            json.WriteNumber("corrupt", Corrupt);
            json.WriteNumber("outOfOrder", OutOfOrder);
            json.WriteNumber("ringDrops", RingDrops);
            json.WriteStartObject("rejected");
            foreach (KeyValuePair<string, long> rejection in Rejected)
            {
                json.WriteNumber(rejection.Key, rejection.Value);
            }

            json.WriteEndObject();
            json.WriteBoolean("ended", Ended);
            json.WriteString("transport", Transport);
            json.WriteNumber("keyFrames", KeyFrames);
            json.WriteNumber("recoveryFrames", RecoveryFrames);
            json.WriteNumber("fecRecoveredFrames", FecRecoveredFrames);
            json.WriteNumber("referenceLost", ReferenceLost);
            json.WriteNumber("congestionSkips", CongestionSkips);
            HarnessReport.Sink(json, Report.Timeline, Report.FirstRefusal);
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }
}
