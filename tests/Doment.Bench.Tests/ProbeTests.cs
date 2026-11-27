using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Doment.Bench.Tests;

public sealed class ProbeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("probe-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void SendToRecv()
    {
        string received = Path.Combine(_dir, "r.tsv");
        string sent = Path.Combine(_dir, "s.tsv");
        var env = new Dictionary<string, string?> { ["DOMENT_BENCH_NODE"] = "n1" };
        using var recv = BenchProcess.Start(["probe", "recv", "--port", "4100", "--out", received], env);
        WaitForBound(4100);

        var send = BenchProcess.Run(
            ["probe", "send", "--to", "127.0.0.1:4100", "--count", "500", "--interval-us", "200", "--out", sent],
            env
        );
        Assert.True(send.ExitCode == 0, send.StandardError);
        recv.Signal("TERM");
        var recvResult = recv.Wait();
        Assert.True(recvResult.ExitCode == 0, recvResult.StandardError);

        string[][] sentLines = Rows(sent);
        Assert.Equal(500, sentLines.Length);
        for (int i = 0; i < sentLines.Length; i++)
        {
            Assert.Equal(4, sentLines[i].Length);
            Assert.Equal("sent", sentLines[i][0]);
            Assert.Equal(i, long.Parse(sentLines[i][1], CultureInfo.InvariantCulture));
            Assert.True(long.Parse(sentLines[i][2], CultureInfo.InvariantCulture) > 0);
            Assert.Equal("127.0.0.1:4100", sentLines[i][3]);
        }

        string[][] receivedLines = Rows(received);
        Assert.Equal(500, receivedLines.Length);
        Assert.Equal(
            Enumerable.Range(0, 500).Select(i => (long)i),
            receivedLines.Select(r => long.Parse(r[2], CultureInfo.InvariantCulture)).Order()
        );
        foreach (string[] row in receivedLines)
        {
            Assert.Equal(5, row.Length);
            Assert.StartsWith("127.0.0.1:", row[0], StringComparison.Ordinal);
            Assert.Equal("n1", row[1]);
            long sendUs = long.Parse(row[3], CultureInfo.InvariantCulture);
            long recvUs = long.Parse(row[4], CultureInfo.InvariantCulture);
            Assert.True(recvUs >= sendUs, $"received at {recvUs} before sent at {sendUs}");
        }
    }

    [Fact]
    public void PayloadLayout()
    {
        byte[] p = Probe.BuildPayload(7, 123, "n1"u8.ToArray(), 64);

        Assert.Equal(64, p.Length);
        Assert.Equal("DBP1"u8.ToArray(), p[..4]);
        Assert.Equal(0, p[4]);
        Assert.Equal(7, BinaryPrimitives.ReadInt64BigEndian(p.AsSpan(5, 8)));
        Assert.Equal(123, BinaryPrimitives.ReadInt64BigEndian(p.AsSpan(13, 8)));
        Assert.Equal(2, p[21]);
        Assert.Equal("n1", Encoding.UTF8.GetString(p, 22, 2));
        Assert.All(p[24..], b => Assert.Equal(0, b));

        var tooSmall = BenchProcess.Run(
            ["probe", "send", "--to", "127.0.0.1:4100", "--size", "10", "--out", Path.Combine(_dir, "s.tsv")],
            new Dictionary<string, string?> { ["DOMENT_BENCH_NODE"] = "n1" }
        );
        Assert.Equal(2, tooSmall.ExitCode);
        Assert.Contains("--size", tooSmall.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public void ReflectReportsSource()
    {
        string sent = Path.Combine(_dir, "s.tsv");
        using var reflect = BenchProcess.Start(["probe", "reflect", "--port", "4101", "--port", "4102"]);
        WaitForBound(4101);
        WaitForBound(4102);

        var send = BenchProcess.Run([
            "probe",
            "send",
            "--bind",
            "20000",
            "--to",
            "127.0.0.1:4101",
            "--to",
            "127.0.0.1:4102",
            "--count",
            "2",
            "--listen-ms",
            "300",
            "--out",
            sent,
        ]);
        Assert.True(send.ExitCode == 0, send.StandardError);
        reflect.Signal("TERM");
        Assert.Equal(0, reflect.Wait().ExitCode);

        string[][] replies = [.. Rows(sent).Where(r => r[0] == "recv")];
        Assert.Equal(2, replies.Length);
        Assert.All(replies, r => Assert.Equal(6, r.Length));
        Assert.All(replies, r => Assert.Equal("127.0.0.1:20000", r[5]));
        Assert.Equal(["127.0.0.1:4101", "127.0.0.1:4102"], replies.Select(r => r[4]).Order(StringComparer.Ordinal));
        Assert.Equal(["0", "1"], replies.Select(r => r[1]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void EchoReturnsPayload()
    {
        string sent = Path.Combine(_dir, "s.tsv");
        using var echo = BenchProcess.Start(["probe", "echo", "--port", "4103"]);
        WaitForBound(4103);

        var send = BenchProcess.Run([
            "probe",
            "send",
            "--to",
            "127.0.0.1:4103",
            "--count",
            "10",
            "--listen-ms",
            "300",
            "--out",
            sent,
        ]);
        Assert.True(send.ExitCode == 0, send.StandardError);
        echo.Signal("TERM");
        Assert.Equal(0, echo.Wait().ExitCode);

        string[][] rows = Rows(sent);
        string[][] replies = [.. rows.Where(r => r[0] == "recv")];
        Assert.Equal(10, replies.Length);
        Assert.Equal(
            Enumerable.Range(0, 10).Select(i => (long)i),
            replies.Select(r => long.Parse(r[1], CultureInfo.InvariantCulture)).Order()
        );
        var sentTimes = rows.Where(r => r[0] == "sent").ToDictionary(r => r[1], r => r[2]);
        Assert.All(replies, r => Assert.Equal(sentTimes[r[1]], r[2]));
        Assert.All(replies, r => Assert.Equal("127.0.0.1:4103", r[4]));
        Assert.All(replies, r => Assert.Equal("-", r[5]));
    }

    [Theory]
    [InlineData("send --bind 40000 --to 127.0.0.1:4100 --out s.tsv")]
    [InlineData("recv --port 40000 --out r.tsv")]
    public void EphemeralPortsRefused(string arguments)
    {
        string range = File.ReadAllText("/proc/sys/net/ipv4/ip_local_port_range");
        string[] bounds = range.Split((char[])['\t', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries);
        string[] args =
        [
            "probe",
            .. arguments.Split(' ').Select(a => a.EndsWith(".tsv", StringComparison.Ordinal) ? Path.Combine(_dir, a) : a),
        ];

        var result = BenchProcess.Run(args);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains($"ephemeral range {bounds[0]}-{bounds[1]}", result.StandardError, StringComparison.Ordinal);
    }

    private static string[][] Rows(string path) =>
        [.. File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t'))];

    private static void WaitForBound(int port)
    {
        string suffix = ":" + port.ToString("X4", CultureInfo.InvariantCulture);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (
                File.ReadLines("/proc/net/udp")
                    .Skip(1)
                    .Any(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1].EndsWith(suffix, StringComparison.Ordinal))
            )
            {
                return;
            }
            Thread.Sleep(20);
        }
        Assert.Fail($"no UDP socket bound to port {port} within 20 s");
    }
}
