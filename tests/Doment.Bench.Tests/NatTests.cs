using System.Net;

namespace Doment.Bench.Tests;

public sealed class NatTests
{
    private static readonly IPEndPoint Inside = Endpoint("192.168.1.2:5000");
    private static readonly IPEndPoint R1P1 = Endpoint("203.0.113.20:4000");
    private static readonly IPEndPoint R1P2 = Endpoint("203.0.113.20:4001");
    private static readonly IPEndPoint R2P1 = Endpoint("203.0.113.30:4000");

    [Theory]
    [InlineData("EndpointIndependent", "1 1 1")]
    [InlineData("AddressDependent", "1 1 2")]
    [InlineData("AddressAndPortDependent", "1 2 3")]
    public void MappingBehaviour(string mapping, string pattern)
    {
        var nat = new NatTable(Spec(Enum.Parse<NatBehaviour>(mapping), NatBehaviour.EndpointIndependent), 42);

        int[] ports = [.. new[] { R1P1, R1P2, R2P1 }.Select(d => nat.Outbound(Inside, d, "k", 0)!.Value.Outside.Port)];

        var distinct = ports.Distinct().ToList();
        var classes = ports.Select(p => distinct.IndexOf(p) + 1);
        Assert.Equal(pattern, string.Join(' ', classes));
    }

    [Theory]
    [InlineData("EndpointIndependent", true, true)]
    [InlineData("AddressDependent", true, false)]
    [InlineData("AddressAndPortDependent", false, false)]
    public void FilteringBehaviour(string filtering, bool otherPortPasses, bool otherAddressPasses)
    {
        var nat = new NatTable(Spec(NatBehaviour.EndpointIndependent, Enum.Parse<NatBehaviour>(filtering)), 42);
        int port = nat.Outbound(Inside, R1P1, "k", 0)!.Value.Outside.Port;

        Assert.Equal(Inside, nat.Inbound(R1P1, port, 1));
        Assert.Equal(otherPortPasses ? Inside : null, nat.Inbound(R1P2, port, 1));
        Assert.Equal(otherAddressPasses ? Inside : null, nat.Inbound(R2P1, port, 1));
        Assert.Null(nat.Inbound(R1P1, port + 1, 1));
    }

    [Fact]
    public void PortsPreserveAndRandom()
    {
        var preserve = new NatTable(Spec(NatBehaviour.EndpointIndependent, NatBehaviour.EndpointIndependent), 42);
        Assert.Equal(5000, preserve.Outbound(Inside, R1P1, "a", 0)!.Value.Outside.Port);
        Assert.Equal(5001, preserve.Outbound(Endpoint("192.168.1.3:5000"), R2P1, "b", 0)!.Value.Outside.Port);
        Assert.Equal(65535, preserve.Outbound(Endpoint("192.168.1.4:65535"), R1P1, "c", 0)!.Value.Outside.Port);
        Assert.Equal(1024, preserve.Outbound(Endpoint("192.168.1.5:65535"), R1P1, "d", 0)!.Value.Outside.Port);

        int first = RandomPort(42, Inside);
        Assert.Equal(first, RandomPort(42, Inside));
        Assert.NotEqual(first, RandomPort(43, Inside));
        Assert.InRange(first, 1024, 65535);
        var random = new NatTable(
            Spec(NatBehaviour.EndpointIndependent, NatBehaviour.EndpointIndependent, PortPolicy.Random),
            42
        );
        int a = random.Outbound(Inside, R1P1, "same key", 0)!.Value.Outside.Port;
        int b = random.Outbound(Endpoint("192.168.1.3:5000"), R1P1, "same key", 0)!.Value.Outside.Port;
        Assert.Equal(first, a);
        Assert.NotEqual(a, b);
        Assert.InRange(b, 1024, 65535);

        // The draw follows the port-name key, never the inside port number the kernel picked.
        Assert.Equal(first, RandomPort(42, Endpoint("192.168.1.2:41234")));
        Assert.Equal(first, RandomPort(42, Endpoint("192.168.1.2:52000"), "same key"));
        Assert.NotEqual(first, RandomPort(42, Inside, "other key"));
    }

    [Theory]
    [InlineData("EndpointIndependent", "*")]
    [InlineData("AddressDependent", "203.0.113.20")]
    [InlineData("AddressAndPortDependent", "203.0.113.20:4000")]
    public void OutboundReportsCreation(string mapping, string destination)
    {
        var nat = new NatTable(Spec(Enum.Parse<NatBehaviour>(mapping), NatBehaviour.EndpointIndependent), 42);

        var first = nat.Outbound(Inside, R1P1, "k", 7)!.Value;
        var second = nat.Outbound(Inside, R1P1, "k", 8)!.Value;

        Assert.Equal(new MappingRecord(7, "home-nat", "created", Inside, first.Outside, destination), first.Created);
        Assert.Equal(IPAddress.Parse("203.0.113.10"), first.Outside.Address);
        Assert.Null(second.Created);
        Assert.Equal(first.Outside, second.Outside);
        Assert.Equal(Inside, nat.TryFindMapping(first.Outside.Port));
        Assert.Null(nat.TryFindMapping(first.Outside.Port + 1));
    }

    [Fact]
    public void ExhaustedNatReturnsNull()
    {
        var nat = new NatTable(Spec(NatBehaviour.AddressAndPortDependent, NatBehaviour.AddressAndPortDependent), 42);

        for (int i = 0; i < 64_512; i++)
        {
            var destination = new IPEndPoint(IPAddress.Parse("203.0.113.20"), 1 + i);
            Assert.NotNull(nat.Outbound(Inside, destination, "k", 0));
        }

        for (int port = 1024; port <= 65535; port++)
        {
            Assert.NotNull(nat.TryFindMapping(port));
        }
        Assert.Null(nat.Outbound(Inside, R2P1, "k", 0));
    }

    [Fact]
    public void MappingsExpire()
    {
        var nat = new NatTable(Spec(NatBehaviour.EndpointIndependent, NatBehaviour.EndpointIndependent, timeout: 2), 42);
        int port = nat.Outbound(Inside, R1P1, "k", 0)!.Value.Outside.Port;
        nat.Outbound(Inside, R1P1, "k", 1_000_000);
        Assert.Equal(Inside, nat.Inbound(R1P1, port, 2_500_000));

        Assert.Empty(nat.Expire(2_999_999));
        var expired = Assert.Single(nat.Expire(3_000_000));

        Assert.Equal(
            new MappingRecord(
                3_000_000,
                "home-nat",
                "expired",
                Inside,
                new IPEndPoint(IPAddress.Parse("203.0.113.10"), port),
                "*"
            ),
            expired
        );
        Assert.Null(nat.Inbound(R1P1, port, 3_000_001));
        Assert.Null(nat.TryFindMapping(port));
    }

    private static int RandomPort(ulong seed, IPEndPoint inside, string key = "same key") =>
        new NatTable(Spec(NatBehaviour.EndpointIndependent, NatBehaviour.EndpointIndependent, PortPolicy.Random), seed)
            .Outbound(inside, R1P1, key, 0)!
            .Value.Outside.Port;

    private static NatSpec Spec(
        NatBehaviour mapping,
        NatBehaviour filtering,
        PortPolicy ports = PortPolicy.Preserve,
        int timeout = 120
    ) =>
        new(
            "home-nat",
            "home",
            "internet",
            IPAddress.Parse("203.0.113.10"),
            mapping,
            filtering,
            ports,
            timeout,
            QueueProfile.None,
            QueueProfile.None,
            QueueProfile.None,
            QueueProfile.None
        );

    private static IPEndPoint Endpoint(string text) => IPEndPoint.Parse(text);
}
