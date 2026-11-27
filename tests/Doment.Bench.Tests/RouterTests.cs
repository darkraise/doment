using System.Net;
using System.Text.Json;

namespace Doment.Bench.Tests;

internal sealed class ManualClock : IBenchClock
{
    public long NowMicroseconds { get; set; }
}

internal sealed class MemorySink : ITraceSink
{
    public List<TraceRecord> Packets { get; } = [];
    public List<MappingRecord> Mappings { get; } = [];

    public void Packet(TraceRecord r) => Packets.Add(r);

    public void Mapping(MappingRecord r) => Mappings.Add(r);

    public void Lateness(string queue, long latenessUs) { }

    public List<TraceRecord> Router => [.. Packets.Where(p => p.Queue == "router")];
}

public sealed class RouterTests
{
    [Fact]
    public void SameNetworkDelivery()
    {
        var s = Build(
            [Net("lan", "10.0.0.0/24")],
            [],
            [Node("a", "lan", "10.0.0.2", up: Delay(10)), Node("b", "lan", "10.0.0.3", down: Delay(5))]
        );
        var (router, clock, sink) = Start(s);
        byte[] packet = PacketTests.Udp("10.0.0.2", 5000, "10.0.0.3", 6000, [1, 2]);

        router.Read("a", packet);
        clock.NowMicroseconds = 14_999;
        Assert.Empty(router.Release());
        clock.NowMicroseconds = 15_000;
        var delivery = Assert.Single(router.Release());

        Assert.Equal("b", delivery.Node);
        Assert.Equal(packet, delivery.Packet);
        Assert.Equal(["a/up", "b/down"], sink.Packets.Select(p => p.Queue));
        Assert.Equal([10_000L, 5_000L], sink.Packets.Select(p => p.DelayUs!.Value));
    }

    [Theory]
    [InlineData("double")]
    [InlineData("cgn")]
    public void ThroughChainedNats(string shape)
    {
        var middle = shape == "double" ? Net("outer", "192.168.0.0/24") : Net("cgn", "100.64.0.0/10");
        var s = Build(
            [Net("internet", "203.0.113.0/24"), middle, Net("home", "192.168.1.0/24")],
            [
                Nat("outer-nat", middle.Name, "internet", "203.0.113.10"),
                Nat("home-nat", "home", middle.Name, shape == "double" ? "192.168.0.10" : "100.64.0.10"),
            ],
            [Node("c", "home", "192.168.1.2"), Node("r", "internet", "203.0.113.20")]
        );
        var (router, _, _) = Start(s);

        var outward = Send(router, "c", "192.168.1.2:5000", "203.0.113.20:4000");
        Assert.Equal("r", outward.Node);
        var seen = Packet.Parse(outward.Packet);
        Assert.Equal(IPAddress.Parse("203.0.113.10"), seen.Source.Address);
        Assert.Equal(IPEndPoint.Parse("203.0.113.20:4000"), seen.Destination);

        var reply = Send(router, "r", "203.0.113.20:4000", seen.Source.ToString());
        Assert.Equal("c", reply.Node);
        Assert.Equal(IPEndPoint.Parse("192.168.1.2:5000"), Packet.Parse(reply.Packet).Destination);
        Assert.Equal(IPEndPoint.Parse("203.0.113.20:4000"), Packet.Parse(reply.Packet).Source);
    }

    [Theory]
    [InlineData("no owner", "no-route")]
    [InlineData("own NAT", "hairpin")]
    [InlineData("unsolicited", "filtered")]
    [InlineData("tcp", "unsupported")]
    [InlineData("icmp", "unsupported")]
    [InlineData("later fragment", "unsupported")]
    [InlineData("exited", "node-exited")]
    [InlineData("after run end", "run-ended")]
    public void DropFates(string row, string fate)
    {
        var report = new ReportBuilder();
        var sink = new MemorySink();
        var clock = new ManualClock();
        var router = new Router(DropScenario(), 42, clock, new TeeSink(sink, report), new Dictionary<string, PortRange>());
        byte[] packet = row switch
        {
            "no owner" => PacketTests.Udp("10.9.0.2", 5000, "203.0.113.20", 4000, [1]),
            "own NAT" => PacketTests.Udp("192.168.1.2", 5000, "203.0.113.10", 5000, [1]),
            "unsolicited" => PacketTests.Udp("203.0.113.20", 4000, "203.0.113.10", 5000, [1]),
            "tcp" => Protocol(PacketTests.Udp("192.168.1.2", 5000, "203.0.113.20", 4000, [1]), 6),
            "icmp" => Protocol(PacketTests.Udp("192.168.1.2", 5000, "203.0.113.20", 4000, [1]), 1),
            "later fragment" => LaterFragment(PacketTests.Udp("192.168.1.2", 5000, "203.0.113.20", 4000, [1])),
            _ => PacketTests.Udp("203.0.113.20", 4000, "203.0.113.21", 4000, [1]),
        };
        string sender = row switch
        {
            "no owner" => "l",
            "unsolicited" or "exited" or "after run end" => "r",
            _ => "c",
        };

        if (row == "after run end")
        {
            router.MarkRunEnd();
        }
        router.Read(sender, packet);
        if (row == "exited")
        {
            router.NodeExited("b");
        }
        Assert.Empty(router.Release());

        var line = Assert.Single(sink.Router);
        Assert.Equal(fate, line.Fate);
        Assert.Null(line.DelayUs);
        Assert.Equal(sender, line.Node);
        switch (row)
        {
            case "tcp":
                Assert.Equal("192.168.1.2:5000>203.0.113.20:4000", line.Flow);
                Assert.Equal(0, line.Seq);
                break;
            case "icmp" or "later fragment":
                Assert.Equal("192.168.1.2>203.0.113.20", line.Flow);
                Assert.Null(line.Seq);
                break;
        }
        Assert.Equal(1, RouterCount(report, fate));
    }

    [Fact]
    public void UnsupportedPacketsCountTogether()
    {
        var report = new ReportBuilder();
        var router = new Router(DropScenario(), 42, new ManualClock(), report, new Dictionary<string, PortRange>());
        byte[] udp = PacketTests.Udp("192.168.1.2", 5000, "203.0.113.20", 4000, [1]);

        router.Read("c", Protocol((byte[])udp.Clone(), 6));
        router.Read("c", Protocol((byte[])udp.Clone(), 1));
        router.Read("c", LaterFragment((byte[])udp.Clone()));

        Assert.Equal(3, RouterCount(report, "unsupported"));
    }

    [Theory]
    [InlineData("EndpointIndependent", "EndpointIndependent")]
    [InlineData("EndpointIndependent", "AddressDependent")]
    [InlineData("EndpointIndependent", "AddressAndPortDependent")]
    [InlineData("AddressDependent", "EndpointIndependent")]
    [InlineData("AddressDependent", "AddressDependent")]
    [InlineData("AddressDependent", "AddressAndPortDependent")]
    [InlineData("AddressAndPortDependent", "EndpointIndependent")]
    [InlineData("AddressAndPortDependent", "AddressDependent")]
    [InlineData("AddressAndPortDependent", "AddressAndPortDependent")]
    public void NatBehaviourMatrix(string mapping, string filtering)
    {
        var m = Enum.Parse<NatBehaviour>(mapping);
        var f = Enum.Parse<NatBehaviour>(filtering);
        var (router, _, _) = Start(MatrixScenario(m, f));
        int[] ports =
        [
            .. new[] { ("r1", "203.0.113.20:4000"), ("r1", "203.0.113.20:4001"), ("r2", "203.0.113.21:4000") }.Select(d =>
                Packet.Parse(Send(router, "c", "192.168.1.2:5000", d.Item2).Packet).Source.Port
            ),
        ];
        string pattern = m switch
        {
            NatBehaviour.EndpointIndependent => "same same",
            NatBehaviour.AddressDependent => "same other",
            _ => "other other",
        };
        Assert.Equal(pattern, $"{Same(ports[0], ports[1])} {Same(ports[0], ports[2])}");
        if (m == NatBehaviour.AddressAndPortDependent)
        {
            Assert.NotEqual(ports[1], ports[2]);
        }

        var (fresh, _, sink) = Start(MatrixScenario(m, f));
        int port = Packet.Parse(Send(fresh, "c", "192.168.1.2:5000", "203.0.113.20:4000").Packet).Source.Port;
        string outside = $"203.0.113.10:{port}";
        bool[] passed =
        [
            .. new[] { ("r1", "203.0.113.20:4001"), ("r2", "203.0.113.21:4000"), ("r2", "203.0.113.21:4001") }.Select(s =>
                TrySend(fresh, s.Item1, s.Item2, outside) is { Node: "c" }
            ),
        ];
        bool[] expected = f switch
        {
            NatBehaviour.EndpointIndependent => [true, true, true],
            NatBehaviour.AddressDependent => [true, false, false],
            _ => [false, false, false],
        };
        Assert.Equal(expected, passed);
        Assert.Equal(expected.Count(e => !e), sink.Router.Count(r => r.Fate == "filtered"));
        Assert.Equal("c", Send(fresh, "r1", "203.0.113.20:4000", outside).Node);
    }

    [Fact]
    public void MappingExpiryInTrace()
    {
        var (router, clock, sink) = Start(
            MatrixScenario(NatBehaviour.EndpointIndependent, NatBehaviour.AddressAndPortDependent, timeout: 2)
        );
        int port = Packet.Parse(Send(router, "c", "192.168.1.2:5000", "203.0.113.20:4000").Packet).Source.Port;

        clock.NowMicroseconds = 1_000_000;
        Assert.Equal("c", Send(router, "r1", "203.0.113.20:4000", $"203.0.113.10:{port}").Node);
        clock.NowMicroseconds = 3_000_000;
        Assert.Null(TrySend(router, "r1", "203.0.113.20:4000", $"203.0.113.10:{port}"));

        var expired = Assert.Single(sink.Mappings, m => m.Event == "expired");
        Assert.Equal(2_000_000, expired.TimeUs);
        Assert.Equal("filtered", sink.Router.Last().Fate);
        Assert.Equal(3_000_000, sink.Router.Last().TimeUs);
    }

    [Fact]
    public void NatExhaustionIsNoRoute()
    {
        var (router, _, sink) = Start(MatrixScenario(NatBehaviour.AddressAndPortDependent, NatBehaviour.AddressAndPortDependent));

        int delivered = 0;
        for (int p = 1; p <= 64_513; p++)
        {
            router.Read("c", PacketTests.Udp("192.168.1.2", 5000, "203.0.113.20", p, [1]));
            delivered += router.Release().Count(d => d.Node == "r1");
        }

        Assert.Equal(64_512, delivered);
        var line = Assert.Single(sink.Router);
        Assert.Equal("no-route", line.Fate);
        Assert.EndsWith(":64513", line.Flow, StringComparison.Ordinal);
    }

    [Fact]
    public void IdentityIgnoresEphemeralNumbers()
    {
        var first = IdentityRun(40000);
        var second = IdentityRun(51000);

        Assert.Equal(first, second);
        Assert.Contains(first, l => l.Contains("p0>203.0.113.3:4000", StringComparison.Ordinal));
        Assert.Contains(first, l => l.Contains("4000>203.0.113.2:p0", StringComparison.Ordinal));
        Assert.Contains(first, l => l.Contains("4000>203.0.113.10:c/p0", StringComparison.Ordinal));
        Assert.Contains(first, l => l.Contains("7000>203.0.113.3:4000", StringComparison.Ordinal));
        Assert.DoesNotContain(first, l => l.Contains("40000", StringComparison.Ordinal));
        Assert.Contains(first, l => l.Contains("loss", StringComparison.Ordinal));
    }

    [Fact]
    public void OverlappingSubnetsOnDifferentChains()
    {
        var s = Build(
            [Net("internet", "203.0.113.0/24"), Net("home1", "192.168.1.0/24"), Net("home2", "192.168.1.0/24")],
            [Nat("nat1", "home1", "internet", "203.0.113.10"), Nat("nat2", "home2", "internet", "203.0.113.11")],
            [Node("c1", "home1", "192.168.1.2"), Node("c2", "home2", "192.168.1.2"), Node("r", "internet", "203.0.113.20")]
        );
        var (router, _, _) = Start(s);

        var one = Send(router, "c1", "192.168.1.2:5000", "203.0.113.20:4000");
        var two = Send(router, "c2", "192.168.1.2:5000", "203.0.113.20:4000");

        Assert.Equal(IPAddress.Parse("203.0.113.10"), Packet.Parse(one.Packet).Source.Address);
        Assert.Equal(IPAddress.Parse("203.0.113.11"), Packet.Parse(two.Packet).Source.Address);
        Assert.Equal("c2", Send(router, "r", "203.0.113.20:4000", Packet.Parse(two.Packet).Source.ToString()).Node);
    }

    [Fact]
    public void DrainsAfterRunEnd()
    {
        var s = Build(
            [Net("lan", "10.0.0.0/24")],
            [],
            [Node("a", "lan", "10.0.0.2", up: Delay(10)), Node("b", "lan", "10.0.0.3")]
        );
        var (router, clock, _) = Start(s);

        router.Read("a", PacketTests.Udp("10.0.0.2", 5000, "10.0.0.3", 6000, [1]));
        router.MarkRunEnd();
        Assert.False(router.Drained);
        Assert.Equal(10_000, router.NextDeadlineMicroseconds);
        clock.NowMicroseconds = 10_000;
        Assert.Single(router.Release());

        Assert.True(router.Drained);
        Assert.Null(router.NextDeadlineMicroseconds);
    }

    [Fact]
    public void ExitedNodeDrainsAfterRunEnd()
    {
        var s = Build([Net("lan", "10.0.0.0/24")], [], [Node("a", "lan", "10.0.0.2"), Node("b", "lan", "10.0.0.3")]);
        var (router, _, sink) = Start(s);

        router.NodeExited("a");
        router.MarkRunEnd();
        router.Read("a", PacketTests.Udp("10.0.0.2", 5000, "10.0.0.3", 6000, [1]));

        Assert.Equal("b", Assert.Single(router.Release()).Node);
        Assert.Empty(sink.Router);
    }

    [Fact]
    public void PacketLostBeforeNatOpensNoMapping()
    {
        var lossy = QueueProfile.None with { LossPercent = 100 };
        var s = Build(
            [Net("internet", "203.0.113.0/24"), Net("home", "192.168.1.0/24")],
            [Nat("home-nat", "home", "internet", "203.0.113.10", filtering: NatBehaviour.AddressAndPortDependent)],
            [Node("c", "home", "192.168.1.2", up: lossy), Node("r1", "internet", "203.0.113.20")]
        );
        var (router, _, sink) = Start(s);

        router.Read("c", PacketTests.Udp("192.168.1.2", 5000, "203.0.113.20", 4000, [1]));
        Assert.Empty(router.Release());

        Assert.Equal("loss", Assert.Single(sink.Packets).Fate);
        Assert.Empty(sink.Mappings);
        Assert.Null(TrySend(router, "r1", "203.0.113.20:4000", "203.0.113.10:5000"));
        Assert.Equal("filtered", sink.Router.Last().Fate);
    }

    [Fact]
    public void NatFilterOpensWhenThePacketArrives()
    {
        var s = Build(
            [Net("internet", "203.0.113.0/24"), Net("home", "192.168.1.0/24")],
            [Nat("home-nat", "home", "internet", "203.0.113.10", filtering: NatBehaviour.AddressAndPortDependent)],
            [Node("c", "home", "192.168.1.2", up: Delay(50)), Node("r1", "internet", "203.0.113.20")]
        );
        var (router, clock, sink) = Start(s);

        router.Read("c", PacketTests.Udp("192.168.1.2", 5000, "203.0.113.20", 4000, [1]));
        clock.NowMicroseconds = 10_000;
        Assert.Null(TrySend(router, "r1", "203.0.113.20:4000", "203.0.113.10:5000"));
        Assert.Empty(sink.Mappings);

        clock.NowMicroseconds = 50_000;
        Assert.Equal("r1", Assert.Single(router.Release()).Node);
        Assert.Equal(50_000, Assert.Single(sink.Mappings).TimeUs);
        Assert.Equal("c", Send(router, "r1", "203.0.113.20:4000", "203.0.113.10:5000").Node);
    }

    private static List<string> IdentityRun(int ephemeral)
    {
        var lossy = new QueueProfile(10, 5, 30, null, 65536);
        var s = Build(
            [Net("internet", "203.0.113.0/24"), Net("home", "192.168.1.0/24")],
            [Nat("home-nat", "home", "internet", "203.0.113.10")],
            [
                Node("a", "internet", "203.0.113.2", up: lossy),
                Node("b", "internet", "203.0.113.3", down: lossy, up: lossy),
                Node("c", "home", "192.168.1.2", up: lossy),
            ]
        );
        var (router, clock, sink) = Start(s);
        void Go(string node, string from, string to)
        {
            router.Read(node, PacketTests.Udp(Host(from), Port(from), Host(to), Port(to), [1, 2, 3]));
            clock.NowMicroseconds += 100_000;
            router.Release();
        }
        for (int i = 0; i < 20; i++)
        {
            Go("a", $"203.0.113.2:{ephemeral}", "203.0.113.3:4000");
            Go("b", "203.0.113.3:4000", $"203.0.113.2:{ephemeral}");
            Go("c", $"192.168.1.2:{ephemeral}", "203.0.113.3:4000");
            Go("b", "203.0.113.3:4000", $"203.0.113.10:{ephemeral}");
            Go("a", "203.0.113.2:7000", "203.0.113.3:4000");
        }
        return [.. sink.Packets.Select(p => $"{p.Queue} {p.Id} {p.Seq} {p.Fate} {p.DelayUs}")];
    }

    private static Scenario DropScenario() =>
        Build(
            [Net("internet", "203.0.113.0/24"), Net("home", "192.168.1.0/24"), Net("lone", "10.9.0.0/24")],
            [
                Nat(
                    "home-nat",
                    "home",
                    "internet",
                    "203.0.113.10",
                    NatBehaviour.EndpointIndependent,
                    NatBehaviour.AddressAndPortDependent
                ),
            ],
            [
                Node("c", "home", "192.168.1.2"),
                Node("r", "internet", "203.0.113.20"),
                Node("b", "internet", "203.0.113.21"),
                Node("l", "lone", "10.9.0.2"),
            ]
        );

    private static Scenario MatrixScenario(NatBehaviour mapping, NatBehaviour filtering, int timeout = 120) =>
        Build(
            [Net("internet", "203.0.113.0/24"), Net("home", "192.168.1.0/24")],
            [Nat("home-nat", "home", "internet", "203.0.113.10", mapping, filtering, timeout)],
            [Node("c", "home", "192.168.1.2"), Node("r1", "internet", "203.0.113.20"), Node("r2", "internet", "203.0.113.21")]
        );

    private static Delivery Send(Router router, string node, string from, string to) =>
        TrySend(router, node, from, to) ?? throw new InvalidOperationException($"{from} > {to} was not delivered");

    private static Delivery? TrySend(Router router, string node, string from, string to)
    {
        router.Read(node, PacketTests.Udp(Host(from), Port(from), Host(to), Port(to), [1]));
        var released = router.Release();
        return released.Count == 0 ? null : Assert.Single(released);
    }

    private static string Same(int a, int b) => a == b ? "same" : "other";

    private static string Host(string endpoint) => IPEndPoint.Parse(endpoint).Address.ToString();

    private static int Port(string endpoint) => IPEndPoint.Parse(endpoint).Port;

    private static byte[] Protocol(byte[] packet, byte protocol)
    {
        packet[9] = protocol;
        return packet;
    }

    private static byte[] LaterFragment(byte[] packet)
    {
        packet[6] = 0;
        packet[7] = 2;
        return packet;
    }

    private static long RouterCount(ReportBuilder report, string fate)
    {
        string path = Path.Combine(Path.GetTempPath(), $"bench-router-{Guid.NewGuid():N}.json");
        try
        {
            report.Write(path, 42, new string('0', 64), 0);
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var router = json.RootElement.GetProperty("queues").EnumerateArray().Last();
            Assert.Equal("router", router.GetProperty("queue").GetString());
            return router.GetProperty("fates").GetProperty(fate).GetProperty("packets").GetInt64();
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static (Router Router, ManualClock Clock, MemorySink Sink) Start(Scenario s)
    {
        var clock = new ManualClock();
        var sink = new MemorySink();
        return (new Router(s, 42, clock, sink, new Dictionary<string, PortRange>()), clock, sink);
    }

    private static Scenario Build(NetworkSpec[] networks, NatSpec[] nats, NodeSpec[] nodes) => new(42, 60, networks, nats, nodes);

    private static NetworkSpec Net(string name, string subnet) => new(name, IPNetwork.Parse(subnet));

    private static QueueProfile Delay(double ms) => QueueProfile.None with { DelayMs = ms };

    private static NatSpec Nat(
        string name,
        string inside,
        string outside,
        string address,
        NatBehaviour mapping = NatBehaviour.EndpointIndependent,
        NatBehaviour filtering = NatBehaviour.EndpointIndependent,
        int timeout = 120
    ) =>
        new(
            name,
            inside,
            outside,
            IPAddress.Parse(address),
            mapping,
            filtering,
            PortPolicy.Preserve,
            timeout,
            QueueProfile.None,
            QueueProfile.None,
            QueueProfile.None,
            QueueProfile.None
        );

    private static NodeSpec Node(
        string name,
        string network,
        string address,
        QueueProfile? up = null,
        QueueProfile? down = null
    ) =>
        new(
            name,
            network,
            IPAddress.Parse(address),
            ["probe", "echo"],
            new Dictionary<string, string>(),
            false,
            up ?? QueueProfile.None,
            down ?? QueueProfile.None
        );
}
