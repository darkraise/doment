using System.Net;
using System.Text.Json.Nodes;

namespace Doment.Bench.Tests;

public sealed class ScenarioTests
{
    private const string Example = """
        {
          "seed": 42,
          "timeoutSeconds": 30,
          "networks": [
            { "name": "internet", "subnet": "203.0.113.0/24" },
            { "name": "home", "subnet": "192.168.1.0/24" }
          ],
          "nats": [
            { "name": "home-nat", "inside": "home", "outside": "internet", "address": "203.0.113.10",
              "type": "port-restricted-cone", "ports": "preserve", "mappingTimeoutSeconds": 7 }
          ],
          "nodes": [
            { "name": "reflector", "network": "internet", "address": "203.0.113.20",
              "command": ["probe", "reflect", "--port", "4000"] },
            { "name": "client", "network": "home", "address": "192.168.1.2", "wait": true,
              "command": ["probe", "send", "--to", "203.0.113.20:4000", "--count", "1000", "--interval-us", "500",
                          "--out", "client.tsv"],
              "up": { "delayMs": 20, "jitterMs": 5, "lossPercent": 1, "rateKbps": 10000, "queueBytes": 4096 } }
          ]
        }
        """;

    [Fact]
    public void ExampleLoads()
    {
        var scenario = Assert.IsType<Scenario>(ScenarioLoader.Load(Example));

        Assert.Equal(42UL, scenario.Seed);
        Assert.Equal(30, scenario.TimeoutSeconds);
        Assert.Equal(["internet", "home"], scenario.Networks.Select(n => n.Name));
        Assert.Equal(IPNetwork.Parse("192.168.1.0/24"), scenario.Networks[1].Subnet);
        var nat = Assert.Single(scenario.Nats);
        Assert.Equal("home-nat", nat.Name);
        Assert.Equal(NatBehaviour.EndpointIndependent, nat.Mapping);
        Assert.Equal(NatBehaviour.AddressAndPortDependent, nat.Filtering);
        Assert.Equal(PortPolicy.Preserve, nat.Ports);
        Assert.Equal(IPAddress.Parse("203.0.113.10"), nat.Address);
        Assert.Equal(7, nat.MappingTimeoutSeconds);
        var client = scenario.Nodes[1];
        Assert.Equal(new QueueProfile(20, 5, 1, 10000, 4096), client.Up);
        Assert.Equal(QueueProfile.None, client.Down);
        Assert.True(client.Wait);
        Assert.False(scenario.Nodes[0].Wait);

        var root = JsonNode.Parse(Example)!.AsObject();
        root.Remove("timeoutSeconds");
        root["nats"]![0]!.AsObject().Remove("mappingTimeoutSeconds");
        root["nodes"]![1]!["up"]!.AsObject().Remove("queueBytes");
        var defaults = Assert.IsType<Scenario>(ScenarioLoader.Load(root.ToJsonString()));
        Assert.Equal(60, defaults.TimeoutSeconds);
        Assert.Equal(120, defaults.Nats[0].MappingTimeoutSeconds);
        Assert.Equal(65536, defaults.Nodes[1].Up.QueueBytes);
    }

    [Theory]
    [InlineData("-1", null)]
    [InlineData("1.5", null)]
    [InlineData("\"5\"", null)]
    [InlineData("1000001", null)]
    [InlineData("0", 0)]
    [InlineData("5", 5)]
    [InlineData(null, 0)]
    public void ClockOffsetSecondsBounds(string? value, int? expected)
    {
        var root = JsonNode.Parse(Example)!.AsObject();
        if (value is not null)
        {
            root["nodes"]![0]!["clockOffsetSeconds"] = JsonNode.Parse(value);
        }

        var result = ScenarioLoader.Load(root.ToJsonString());

        if (expected is null)
        {
            var error = Assert.IsType<ScenarioError>(result);
            Assert.Equal("$.nodes[0].clockOffsetSeconds", error.JsonPath);
            Assert.Equal("must be an integer from 0 to 1000000", error.Message);
        }
        else
        {
            Assert.Equal(expected, Assert.IsType<Scenario>(result).Nodes[0].ClockOffsetSeconds);
        }
    }

    [Fact]
    public void RandomPortsLoad()
    {
        var root = JsonNode.Parse(Example)!.AsObject();
        root["nats"]![0]!["ports"] = "random";

        Assert.Equal(PortPolicy.Random, Assert.IsType<Scenario>(ScenarioLoader.Load(root.ToJsonString())).Nats[0].Ports);
    }

    [Fact]
    public void ProbeOptionValuesAreNotOptions()
    {
        var root = JsonNode.Parse(Example)!.AsObject();
        root["nodes"]![1]!["command"] = new JsonArray("probe", "send", "--to", "203.0.113.20:4000", "--out", "--port");

        Assert.IsType<Scenario>(ScenarioLoader.Load(root.ToJsonString()));
    }

    [Theory]
    [InlineData("full-cone", "EndpointIndependent", "EndpointIndependent")]
    [InlineData("restricted-cone", "EndpointIndependent", "AddressDependent")]
    [InlineData("port-restricted-cone", "EndpointIndependent", "AddressAndPortDependent")]
    [InlineData("symmetric", "AddressAndPortDependent", "AddressAndPortDependent")]
    public void PresetsResolve(string preset, string mapping, string filtering)
    {
        var root = JsonNode.Parse(Example)!.AsObject();
        root["nats"]![0]!["type"] = preset;

        var nat = Assert.IsType<Scenario>(ScenarioLoader.Load(root.ToJsonString())).Nats[0];

        Assert.Equal(Enum.Parse<NatBehaviour>(mapping), nat.Mapping);
        Assert.Equal(Enum.Parse<NatBehaviour>(filtering), nat.Filtering);
    }

    [Theory]
    [InlineData("overlap on one chain", "$.networks[2].subnet")]
    [InlineData("address outside its subnet", "$.nodes[1].address")]
    [InlineData("address used twice", "$.nodes[2].address")]
    [InlineData("duplicate name", "$.nodes[2].name")]
    [InlineData("unknown network", "$.nodes[0].network")]
    [InlineData("two NATs on one inside", "$.nats[1].inside")]
    [InlineData("NAT cycle", "$.nats[2].outside")]
    [InlineData("jitter above delay", "$.nodes[1].up.jitterMs")]
    [InlineData("loss above 100", "$.nodes[1].up.lossPercent")]
    [InlineData("unknown property", "$.nodes[0].colour")]
    [InlineData("no node waits", "$.nodes")]
    [InlineData("probe port in the ephemeral range", "$.nodes[0].command")]
    [InlineData("probe bind in the ephemeral range", "$.nodes[1].command")]
    [InlineData("probe port without a value", "$.nodes[0].command")]
    public void InvalidScenariosNameTheirPath(string edit, string path)
    {
        var root = JsonNode.Parse(Example)!.AsObject();
        Apply(edit, root);

        var error = Assert.IsType<ScenarioError>(ScenarioLoader.Load(root.ToJsonString()));

        Assert.Equal(path, error.JsonPath);
        Assert.NotEmpty(error.Message);
        if (edit.EndsWith("ephemeral range", StringComparison.Ordinal))
        {
            Assert.Contains("32768-60999", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OverlapAcrossChainsLoads()
    {
        var root = JsonNode.Parse(Example)!.AsObject();
        Networks(root).Add(Network("home2", "192.168.1.0/24"));
        Nats(root).Add(Nat("home2-nat", "home2", "internet", "203.0.113.11"));
        Nodes(root).Add(Node("client2", "home2", "192.168.1.2"));

        var scenario = Assert.IsType<Scenario>(ScenarioLoader.Load(root.ToJsonString()));

        Assert.Equal(3, scenario.Nodes.Count);
    }

    private static void Apply(string edit, JsonObject root)
    {
        switch (edit)
        {
            case "overlap on one chain":
                Networks(root).Add(Network("inner", "192.168.0.0/16"));
                Nats(root).Add(Nat("inner-nat", "inner", "home", "192.168.1.1"));
                break;
            case "address outside its subnet":
                Nodes(root)[1]!["address"] = "10.0.0.2";
                break;
            case "address used twice":
                Nodes(root).Add(Node("second", "internet", "203.0.113.20"));
                break;
            case "duplicate name":
                Nodes(root).Add(Node("client", "home", "192.168.1.3"));
                break;
            case "unknown network":
                Nodes(root)[0]!["network"] = "nowhere";
                break;
            case "two NATs on one inside":
                Nats(root).Add(Nat("other-nat", "home", "internet", "203.0.113.11"));
                break;
            case "NAT cycle":
                Networks(root).Add(Network("back", "10.9.0.0/24"));
                Nats(root).Add(Nat("n1", "internet", "back", "10.9.0.1"));
                Nats(root).Add(Nat("n2", "back", "internet", "203.0.113.11"));
                break;
            case "jitter above delay":
                Nodes(root)[1]!["up"]!["jitterMs"] = 30;
                break;
            case "loss above 100":
                Nodes(root)[1]!["up"]!["lossPercent"] = 101;
                break;
            case "unknown property":
                Nodes(root)[0]!["colour"] = "blue";
                break;
            case "no node waits":
                Nodes(root)[1]!.AsObject().Remove("wait");
                break;
            case "probe port in the ephemeral range":
                Nodes(root)[0]!["command"] = new JsonArray("probe", "reflect", "--port", "40000");
                break;
            case "probe port without a value":
                Nodes(root)[0]!["command"] = new JsonArray("probe", "reflect", "--port");
                break;
            case "probe bind in the ephemeral range":
                Nodes(root)[1]!["command"]!.AsArray().Add("--bind");
                Nodes(root)[1]!["command"]!.AsArray().Add("40000");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(edit), edit, "no such edit");
        }
    }

    private static JsonArray Networks(JsonObject root) => root["networks"]!.AsArray();

    private static JsonArray Nats(JsonObject root) => root["nats"]!.AsArray();

    private static JsonArray Nodes(JsonObject root) => root["nodes"]!.AsArray();

    private static JsonObject Network(string name, string subnet) => new() { ["name"] = name, ["subnet"] = subnet };

    private static JsonObject Nat(string name, string inside, string outside, string address) =>
        new()
        {
            ["name"] = name,
            ["inside"] = inside,
            ["outside"] = outside,
            ["address"] = address,
            ["type"] = "full-cone",
        };

    private static JsonObject Node(string name, string network, string address) =>
        new()
        {
            ["name"] = name,
            ["network"] = network,
            ["address"] = address,
            ["command"] = new JsonArray("probe", "echo", "--port", "5000"),
        };
}
