using System.Net;
using System.Text;
using System.Text.Json;

namespace Doment.Bench.Tests;

public sealed class TraceTests
{
    [Fact]
    public void LinesMatchContracts()
    {
        using var stream = new MemoryStream();
        using (var writer = new TraceWriter(stream))
        {
            writer.Packet(
                new TraceRecord(5, "a/up", "a", "p0>10.0.0.3:4000", "10.0.0.2:40000>10.0.0.3:4000", 0, 92, "delivered", 1000)
            );
            writer.Packet(
                new TraceRecord(6, "a/up", "a", "p0>10.0.0.3:4000", "10.0.0.2:40000>10.0.0.3:4000", 1, 92, "loss", null)
            );
            writer.Packet(
                new TraceRecord(7, "router", "a", "p0>10.0.0.9:1", "10.0.0.2:40000>10.0.0.9:1", 2, 92, "no-route", null)
            );
            writer.Mapping(
                new MappingRecord(
                    8,
                    "home-nat",
                    "created",
                    IPEndPoint.Parse("192.168.1.2:5000"),
                    IPEndPoint.Parse("203.0.113.10:5000"),
                    "*"
                )
            );
            writer.Lateness("a/up", 3);
        }

        string[] lines = Encoding.UTF8.GetString(stream.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(4, lines.Length);
        Assert.Equal(["t", "queue", "node", "id", "flow", "seq", "bytes", "fate", "delayUs"], Keys(lines[0]));
        Assert.Equal(["t", "queue", "node", "id", "flow", "seq", "bytes", "fate"], Keys(lines[1]));
        Assert.Equal(["t", "queue", "node", "id", "flow", "seq", "bytes", "fate"], Keys(lines[2]));
        Assert.Equal(["t", "nat", "mapping", "inside", "outside", "destination"], Keys(lines[3]));
        using var mapping = JsonDocument.Parse(lines[3]);
        Assert.Equal("203.0.113.10:5000", mapping.RootElement.GetProperty("outside").GetString());
        Assert.Equal("delivered", JsonDocument.Parse(lines[0]).RootElement.GetProperty("fate").GetString());
    }

    [Fact]
    public void ReportCountsAndPercentiles()
    {
        var report = new ReportBuilder();
        for (int i = 1; i <= 100; i++)
        {
            report.Packet(new TraceRecord(i, "a/up", "a", "p0>x", "f", i, 100, "delivered", i));
            report.Lateness("a/up", i <= 4 ? 10 * i : 0);
        }
        for (int i = 0; i < 3; i++)
        {
            report.Packet(new TraceRecord(i, "a/up", "a", "p0>x", "f", i, 50, "loss", null));
        }
        for (int i = 0; i < 2; i++)
        {
            report.Packet(new TraceRecord(i, "router", "a", "p0>x", "f", i, 60, "no-route", null));
        }
        report.AddNode(new NodeReport("a", "exited", 0, 1, 2, new NodeCounters(1, 2, 3, 4, 5)));
        string path = Path.Combine(Path.GetTempPath(), $"bench-report-{Guid.NewGuid():N}.json");

        try
        {
            report.Write(path, 42, new string('a', 64), 0);
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var root = json.RootElement;

            Assert.Equal(["seed", "scenarioSha256", "exitCode", "setupFailure", "nodes", "queues"], Names(root));
            Assert.Equal(JsonValueKind.Null, root.GetProperty("setupFailure").ValueKind);
            var node = root.GetProperty("nodes")[0];
            Assert.Equal(["name", "state", "exitCode", "startUs", "endUs", "counters"], Names(node));
            Assert.Equal(
                ["tunTxDropped", "rcvbufErrors", "sndbufErrors", "inCsumErrors", "noPorts"],
                Names(node.GetProperty("counters"))
            );
            var queues = root.GetProperty("queues");
            Assert.Equal(2, queues.GetArrayLength());
            var up = queues[0];
            Assert.Equal(["queue", "fates", "delayUs", "latenessUs"], Names(up));
            Assert.Equal("a/up", up.GetProperty("queue").GetString());
            Assert.Equal(["delivered", "loss"], Names(up.GetProperty("fates")));
            Assert.Equal(100, up.GetProperty("fates").GetProperty("delivered").GetProperty("packets").GetInt64());
            Assert.Equal(10_000, up.GetProperty("fates").GetProperty("delivered").GetProperty("bytes").GetInt64());
            Assert.Equal(3, up.GetProperty("fates").GetProperty("loss").GetProperty("packets").GetInt64());
            Assert.Equal(150, up.GetProperty("fates").GetProperty("loss").GetProperty("bytes").GetInt64());
            Assert.Equal(50, up.GetProperty("delayUs").GetProperty("p50").GetInt64());
            Assert.Equal(99, up.GetProperty("delayUs").GetProperty("p99").GetInt64());
            Assert.Equal(0, up.GetProperty("latenessUs").GetProperty("p50").GetInt64());
            Assert.Equal(30, up.GetProperty("latenessUs").GetProperty("p99").GetInt64());
            var router = queues[1];
            Assert.Equal("router", router.GetProperty("queue").GetString());
            Assert.Equal(2, router.GetProperty("fates").GetProperty("no-route").GetProperty("packets").GetInt64());
            Assert.Equal(120, router.GetProperty("fates").GetProperty("no-route").GetProperty("bytes").GetInt64());
            Assert.Equal(JsonValueKind.Null, router.GetProperty("delayUs").ValueKind);
            Assert.Equal(JsonValueKind.Null, router.GetProperty("latenessUs").ValueKind);
        }
        finally
        {
            File.Delete(path);
        }

        Assert.Equal(20, ReportBuilder.Percentile([10, 20, 30, 40], 50));
        Assert.Equal(40, ReportBuilder.Percentile([10, 20, 30, 40], 99));
    }

    private static List<string> Keys(string line)
    {
        using var json = JsonDocument.Parse(line);
        return Names(json.RootElement);
    }

    private static List<string> Names(JsonElement element) => [.. element.EnumerateObject().Select(p => p.Name)];
}
