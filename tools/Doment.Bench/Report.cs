using System.Text.Json;
using System.Text.Json.Serialization;

namespace Doment.Bench;

internal sealed record NodeCounters(long TunTxDropped, long RcvbufErrors, long SndbufErrors, long InCsumErrors, long NoPorts);

internal sealed record NodeReport(string Name, string State, int? ExitCode, long StartUs, long? EndUs, NodeCounters? Counters);

internal sealed record SetupFailureReport(string Node, string Step, string Command, string Stderr);

internal sealed class ReportBuilder : ITraceSink
{
    public const string RouterQueue = "router";

    private static readonly string[] FateOrder =
    [
        "delivered",
        "loss",
        "queue",
        "filtered",
        "hairpin",
        "no-route",
        "unsupported",
        "node-exited",
        "run-ended",
    ];

    private readonly Dictionary<string, QueueStats> _queues = new(StringComparer.Ordinal);
    private readonly List<NodeReport> _nodes = [];
    private SetupFailureReport? _setupFailure;

    public void Packet(TraceRecord r)
    {
        var stats = Stats(r.Queue);
        var (packets, bytes) = stats.Fates.GetValueOrDefault(r.Fate);
        stats.Fates[r.Fate] = (packets + 1, bytes + r.Bytes);
        if (r.Fate == "delivered" && r.DelayUs is { } delay)
        {
            stats.Delays.Add(delay);
        }
    }

    public void Mapping(MappingRecord r) { }

    public void Lateness(string queue, long latenessUs) => Stats(queue).Lateness.Add(latenessUs);

    public void AddNode(NodeReport n) => _nodes.Add(n);

    public void SetupFailure(string node, string step, string command, string stderr) =>
        _setupFailure = new SetupFailureReport(node, step, command, stderr);

    public void Write(string path, ulong seed, string scenarioSha256, int exitCode)
    {
        var queues = _queues
            .Keys.Where(q => q != RouterQueue)
            .Order(StringComparer.Ordinal)
            .Select(q => Entry(q, _queues[q], percentiles: true))
            .Append(Entry(RouterQueue, Stats(RouterQueue), percentiles: false))
            .ToList();
        var report = new ReportFile(seed, scenarioSha256, exitCode, _setupFailure, _nodes, queues);
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(report, ReportJsonContext.Default.ReportFile));
    }

    // Nearest rank: for n sorted values, pX is the value at 1-based rank ceil(X * n / 100).
    public static long Percentile(IReadOnlyList<long> values, int x)
    {
        var sorted = values.Order().ToList();
        int rank = (x * sorted.Count + 99) / 100;
        return sorted[Math.Max(rank, 1) - 1];
    }

    private static QueueEntry Entry(string name, QueueStats stats, bool percentiles)
    {
        var fates = new Dictionary<string, FateCount>(StringComparer.Ordinal);
        foreach (string fate in FateOrder)
        {
            if (stats.Fates.TryGetValue(fate, out var count))
            {
                fates[fate] = new FateCount(count.Packets, count.Bytes);
            }
        }
        return new QueueEntry(
            name,
            fates,
            percentiles ? Percentiles(stats.Delays) : null,
            percentiles ? Percentiles(stats.Lateness) : null
        );
    }

    private static PercentilePair? Percentiles(List<long> values) =>
        values.Count == 0 ? null : new PercentilePair(Percentile(values, 50), Percentile(values, 99));

    private QueueStats Stats(string queue)
    {
        if (!_queues.TryGetValue(queue, out var stats))
        {
            stats = new QueueStats();
            _queues.Add(queue, stats);
        }
        return stats;
    }

    private sealed class QueueStats
    {
        public Dictionary<string, (long Packets, long Bytes)> Fates { get; } = new(StringComparer.Ordinal);
        public List<long> Delays { get; } = [];
        public List<long> Lateness { get; } = [];
    }
}

internal sealed record FateCount(long Packets, long Bytes);

internal sealed record PercentilePair(long P50, long P99);

internal sealed record QueueEntry(
    string Queue,
    Dictionary<string, FateCount> Fates,
    PercentilePair? DelayUs,
    PercentilePair? LatenessUs
);

internal sealed record ReportFile(
    ulong Seed,
    string ScenarioSha256,
    int ExitCode,
    SetupFailureReport? SetupFailure,
    List<NodeReport> Nodes,
    List<QueueEntry> Queues
);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ReportFile))]
internal sealed partial class ReportJsonContext : JsonSerializerContext;
