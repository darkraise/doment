using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Doment.Bench;

internal static partial class ScenarioLoader
{
    private const int DefaultMappingTimeoutSeconds = 120;
    private const int MaxClockOffsetSeconds = 1_000_000;

    public static ScenarioResult Load(string json)
    {
        ScenarioDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize(json, ScenarioJsonContext.Default.ScenarioDto);
        }
        catch (JsonException e)
        {
            return new ScenarioError(e.Path ?? "$", FirstSentence(e.Message));
        }
        return dto is null ? new ScenarioError("$", "the scenario is null") : Validate(dto);
    }

    // Checks run in spec section 4's order, except that the checks the chain walk needs (known networks, one NAT per
    // inside network, no cycle) come before it.
    private static ScenarioResult Validate(ScenarioDto dto)
    {
        var networksDto = dto.Networks ?? [];
        var natsDto = dto.Nats ?? [];
        var nodesDto = dto.Nodes ?? [];
        if (networksDto.Count == 0)
        {
            return new ScenarioError("$.networks", "at least one network is required");
        }
        if (nodesDto.Count == 0)
        {
            return new ScenarioError("$.nodes", "at least one node is required");
        }

        var networks = new List<NetworkSpec>();
        for (int i = 0; i < networksDto.Count; i++)
        {
            string path = $"$.networks[{i}]";
            var n = networksDto[i];
            if (Name(n.Name, path) is { } nameError)
            {
                return nameError;
            }
            if (n.Subnet is null)
            {
                return Required(path, "subnet");
            }
            if (!IPNetwork.TryParse(n.Subnet, out var subnet) || subnet.BaseAddress.AddressFamily != AddressFamily.InterNetwork)
            {
                return new ScenarioError($"{path}.subnet", $"'{n.Subnet}' is not an IPv4 subnet such as 10.0.0.0/24");
            }
            networks.Add(new NetworkSpec(n.Name!, subnet));
        }

        var nats = new List<NatSpec>();
        for (int i = 0; i < natsDto.Count; i++)
        {
            var parsed = ParseNat(natsDto[i], $"$.nats[{i}]");
            if (parsed.Error is not null)
            {
                return parsed.Error;
            }
            nats.Add(parsed.Nat!);
        }

        var nodes = new List<NodeSpec>();
        for (int i = 0; i < nodesDto.Count; i++)
        {
            var parsed = ParseNode(nodesDto[i], $"$.nodes[{i}]");
            if (parsed.Error is not null)
            {
                return parsed.Error;
            }
            nodes.Add(parsed.Node!);
        }

        return DuplicateNames(networks, nats, nodes)
            ?? UnknownNetworks(networks, nats, nodes)
            ?? SharedInsides(nats)
            ?? Cycles(networks, nats)
            ?? Overlaps(networks, nats)
            ?? Addresses(networks, nats, nodes)
            ?? Ranges(dto, nats, nodes)
            ?? Waits(nodes)
            ?? (ScenarioResult)
                new Scenario(dto.Seed ?? 0, dto.TimeoutSeconds ?? Scenario.DefaultTimeoutSeconds, networks, nats, nodes);
    }

    private static (NatSpec? Nat, ScenarioError? Error) ParseNat(NatDto n, string path)
    {
        if (Name(n.Name, path) is { } nameError)
        {
            return (null, nameError);
        }
        if (n.Inside is null)
        {
            return (null, Required(path, "inside"));
        }
        if (n.Outside is null)
        {
            return (null, Required(path, "outside"));
        }
        if (Address(n.Address, path, out var address) is { } addressError)
        {
            return (null, addressError);
        }

        NatBehaviour mapping;
        NatBehaviour filtering;
        if (n.Type is not null)
        {
            if (n.Mapping is not null || n.Filtering is not null)
            {
                return (
                    null,
                    new ScenarioError(
                        $"{path}.{(n.Mapping is not null ? "mapping" : "filtering")}",
                        "give type, or mapping and filtering, not both"
                    )
                );
            }
            switch (n.Type)
            {
                case "full-cone":
                    (mapping, filtering) = (NatBehaviour.EndpointIndependent, NatBehaviour.EndpointIndependent);
                    break;
                case "restricted-cone":
                    (mapping, filtering) = (NatBehaviour.EndpointIndependent, NatBehaviour.AddressDependent);
                    break;
                case "port-restricted-cone":
                    (mapping, filtering) = (NatBehaviour.EndpointIndependent, NatBehaviour.AddressAndPortDependent);
                    break;
                case "symmetric":
                    (mapping, filtering) = (NatBehaviour.AddressAndPortDependent, NatBehaviour.AddressAndPortDependent);
                    break;
                default:
                    return (
                        null,
                        new ScenarioError(
                            $"{path}.type",
                            $"'{n.Type}' is not full-cone, restricted-cone, port-restricted-cone or symmetric"
                        )
                    );
            }
        }
        else
        {
            if (n.Mapping is null && n.Filtering is null)
            {
                return (null, new ScenarioError($"{path}.type", "give type, or mapping and filtering"));
            }
            if (Behaviour(n.Mapping, $"{path}.mapping", out mapping) is { } mappingError)
            {
                return (null, mappingError);
            }
            if (Behaviour(n.Filtering, $"{path}.filtering", out filtering) is { } filteringError)
            {
                return (null, filteringError);
            }
        }

        var ports = n.Ports switch
        {
            null or "preserve" => PortPolicy.Preserve,
            "random" => PortPolicy.Random,
            _ => (PortPolicy?)null,
        };
        if (ports is null)
        {
            return (null, new ScenarioError($"{path}.ports", $"'{n.Ports}' is not preserve or random"));
        }

        return (
            new NatSpec(
                n.Name!,
                n.Inside,
                n.Outside,
                address,
                mapping,
                filtering,
                ports.Value,
                n.MappingTimeoutSeconds ?? DefaultMappingTimeoutSeconds,
                Profile(n.InsideUp),
                Profile(n.InsideDown),
                Profile(n.OutsideUp),
                Profile(n.OutsideDown)
            ),
            null
        );
    }

    private static (NodeSpec? Node, ScenarioError? Error) ParseNode(NodeDto n, string path)
    {
        if (Name(n.Name, path) is { } nameError)
        {
            return (null, nameError);
        }
        if (n.Network is null)
        {
            return (null, Required(path, "network"));
        }
        if (Address(n.Address, path, out var address) is { } addressError)
        {
            return (null, addressError);
        }
        if (n.Command is null || n.Command.Count == 0)
        {
            return (null, new ScenarioError($"{path}.command", "a non-empty command is required"));
        }
        int clockOffset = 0;
        if (
            n.ClockOffsetSeconds is { } offset
            && (
                offset.ValueKind != JsonValueKind.Number
                || !offset.TryGetInt32(out clockOffset)
                || clockOffset is < 0 or > MaxClockOffsetSeconds
            )
        )
        {
            return (null, new ScenarioError($"{path}.clockOffsetSeconds", "must be an integer from 0 to 1000000"));
        }
        return (
            new NodeSpec(
                n.Name!,
                n.Network,
                address,
                n.Command,
                n.Env ?? [],
                n.Wait ?? false,
                Profile(n.Up),
                Profile(n.Down),
                clockOffset
            ),
            null
        );
    }

    private static ScenarioError? DuplicateNames(List<NetworkSpec> networks, List<NatSpec> nats, List<NodeSpec> nodes)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < networks.Count; i++)
        {
            if (!seen.Add(networks[i].Name))
            {
                return new ScenarioError($"$.networks[{i}].name", $"the network name '{networks[i].Name}' is used twice");
            }
        }
        seen.Clear();
        for (int i = 0; i < nats.Count; i++)
        {
            if (!seen.Add(nats[i].Name))
            {
                return new ScenarioError($"$.nats[{i}].name", $"the name '{nats[i].Name}' is used twice");
            }
        }
        for (int i = 0; i < nodes.Count; i++)
        {
            if (!seen.Add(nodes[i].Name))
            {
                return new ScenarioError($"$.nodes[{i}].name", $"the name '{nodes[i].Name}' is used twice");
            }
        }
        return null;
    }

    private static ScenarioError? UnknownNetworks(List<NetworkSpec> networks, List<NatSpec> nats, List<NodeSpec> nodes)
    {
        var known = networks.Select(n => n.Name).ToHashSet(StringComparer.Ordinal);
        for (int i = 0; i < nats.Count; i++)
        {
            if (!known.Contains(nats[i].Inside))
            {
                return UnknownNetwork($"$.nats[{i}].inside", nats[i].Inside);
            }
            if (!known.Contains(nats[i].Outside))
            {
                return UnknownNetwork($"$.nats[{i}].outside", nats[i].Outside);
            }
        }
        for (int i = 0; i < nodes.Count; i++)
        {
            if (!known.Contains(nodes[i].Network))
            {
                return UnknownNetwork($"$.nodes[{i}].network", nodes[i].Network);
            }
        }
        return null;
    }

    private static ScenarioError? SharedInsides(List<NatSpec> nats)
    {
        var insides = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < nats.Count; i++)
        {
            if (!insides.Add(nats[i].Inside))
            {
                return new ScenarioError(
                    $"$.nats[{i}].inside",
                    $"the network '{nats[i].Inside}' is already the inside of another NAT"
                );
            }
        }
        return null;
    }

    private static ScenarioError? Cycles(List<NetworkSpec> networks, List<NatSpec> nats)
    {
        foreach (var network in networks)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal) { network.Name };
            string current = network.Name;
            while (nats.FindIndex(n => n.Inside == current) is var k and >= 0)
            {
                current = nats[k].Outside;
                if (!visited.Add(current))
                {
                    return new ScenarioError($"$.nats[{k}].outside", $"the NAT '{nats[k].Name}' closes a NAT cycle");
                }
            }
        }
        return null;
    }

    private static ScenarioError? Overlaps(List<NetworkSpec> networks, List<NatSpec> nats)
    {
        for (int i = 0; i < networks.Count; i++)
        {
            foreach (int j in Chain(i, networks, nats).Skip(1))
            {
                if (Overlap(networks[i].Subnet, networks[j].Subnet))
                {
                    int later = Math.Max(i, j);
                    return new ScenarioError(
                        $"$.networks[{later}].subnet",
                        $"the subnets of '{networks[i].Name}' and '{networks[j].Name}' overlap on one NAT chain"
                    );
                }
            }
        }
        return null;
    }

    // The network at index i, then each network outward through the NATs it is the inside of.
    private static IEnumerable<int> Chain(int i, List<NetworkSpec> networks, List<NatSpec> nats)
    {
        string current = networks[i].Name;
        yield return i;
        while (nats.Find(n => n.Inside == current) is { } nat)
        {
            current = nat.Outside;
            yield return networks.FindIndex(n => n.Name == current);
        }
    }

    private static bool Overlap(IPNetwork a, IPNetwork b) => a.Contains(b.BaseAddress) || b.Contains(a.BaseAddress);

    private static ScenarioError? Addresses(List<NetworkSpec> networks, List<NatSpec> nats, List<NodeSpec> nodes)
    {
        var subnets = networks.ToDictionary(n => n.Name, n => n.Subnet, StringComparer.Ordinal);
        var used = new HashSet<(string, IPAddress)>();
        var attachments = nats.Select((n, i) => ($"$.nats[{i}].address", n.Outside, n.Address))
            .Concat(nodes.Select((n, i) => ($"$.nodes[{i}].address", n.Network, n.Address)));
        foreach (var (path, network, address) in attachments)
        {
            if (!subnets[network].Contains(address))
            {
                return new ScenarioError(path, $"{address} is outside the subnet {subnets[network]} of '{network}'");
            }
            if (!used.Add((network, address)))
            {
                return new ScenarioError(path, $"{address} is used twice in '{network}'");
            }
        }
        return null;
    }

    private static ScenarioError? Ranges(ScenarioDto dto, List<NatSpec> nats, List<NodeSpec> nodes)
    {
        if (dto.TimeoutSeconds is < 1)
        {
            return new ScenarioError("$.timeoutSeconds", "timeoutSeconds must be 1 or more");
        }
        var natsDto = dto.Nats ?? [];
        for (int i = 0; i < nats.Count; i++)
        {
            string path = $"$.nats[{i}]";
            if (nats[i].MappingTimeoutSeconds < 1)
            {
                return new ScenarioError($"{path}.mappingTimeoutSeconds", "mappingTimeoutSeconds must be 1 or more");
            }
            var error =
                ProfileRange(natsDto[i].InsideUp, $"{path}.insideUp")
                ?? ProfileRange(natsDto[i].InsideDown, $"{path}.insideDown")
                ?? ProfileRange(natsDto[i].OutsideUp, $"{path}.outsideUp")
                ?? ProfileRange(natsDto[i].OutsideDown, $"{path}.outsideDown");
            if (error is not null)
            {
                return error;
            }
        }
        var nodesDto = dto.Nodes!;
        for (int i = 0; i < nodes.Count; i++)
        {
            string path = $"$.nodes[{i}]";
            var error =
                ProfileRange(nodesDto[i].Up, $"{path}.up")
                ?? ProfileRange(nodesDto[i].Down, $"{path}.down")
                ?? ProbePorts(nodes[i].Command, $"{path}.command");
            if (error is not null)
            {
                return error;
            }
        }
        return null;
    }

    private static ScenarioError? ProfileRange(ProfileDto? p, string path)
    {
        if (p is null)
        {
            return null;
        }
        if (p.DelayMs is < 0)
        {
            return new ScenarioError($"{path}.delayMs", "delayMs must be 0 or more");
        }
        if (p.JitterMs is { } jitter && (jitter < 0 || jitter > (p.DelayMs ?? 0)))
        {
            return new ScenarioError($"{path}.jitterMs", "jitterMs must be between 0 and delayMs");
        }
        if (p.LossPercent is < 0 or > 100)
        {
            return new ScenarioError($"{path}.lossPercent", "lossPercent must be between 0 and 100");
        }
        if (p.RateKbps is < 1)
        {
            return new ScenarioError($"{path}.rateKbps", "rateKbps must be 1 or more");
        }
        if (p.QueueBytes is < 1)
        {
            return new ScenarioError($"{path}.queueBytes", "queueBytes must be 1 or more");
        }
        return null;
    }

    // A fixed port inside the ephemeral range could be taken by another socket before the probe binds it.
    private static ScenarioError? ProbePorts(IReadOnlyList<string> command, string path)
    {
        if (command[0] != "probe")
        {
            return null;
        }
        // After `probe <mode>`, every probe option takes one value.
        for (int i = 2; i < command.Count; i += 2)
        {
            if (command[i] is not ("--port" or "--bind"))
            {
                continue;
            }
            if (i + 1 == command.Count)
            {
                return new ScenarioError(path, $"{command[i]} has no value");
            }
            string value = command[i + 1];
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
            {
                return new ScenarioError(path, $"{command[i]} {value} is not a port number");
            }
            if (PortRange.Default.Contains(port))
            {
                return new ScenarioError(
                    path,
                    $"{command[i]} {port} is inside the ephemeral range {PortRange.Default}; pick a port outside it"
                );
            }
        }
        return null;
    }

    private static ScenarioError? Waits(List<NodeSpec> nodes) =>
        nodes.Any(n => n.Wait) ? null : new ScenarioError("$.nodes", "at least one node must have \"wait\": true");

    private static ScenarioError? Name(string? name, string path)
    {
        if (name is null)
        {
            return Required(path, "name");
        }
        return NamePattern().IsMatch(name)
            ? null
            : new ScenarioError($"{path}.name", $"'{name}' is not a name of letters, digits, '-' and '_'");
    }

    private static ScenarioError? Address(string? text, string path, out IPAddress address)
    {
        address = IPAddress.None;
        if (text is null)
        {
            return Required(path, "address");
        }
        if (
            !IPAddress.TryParse(text, out var parsed)
            || parsed.AddressFamily != AddressFamily.InterNetwork
            || parsed.ToString() != text
        )
        {
            return new ScenarioError($"{path}.address", $"'{text}' is not an IPv4 address");
        }
        address = parsed;
        return null;
    }

    private static ScenarioError? Behaviour(string? text, string path, out NatBehaviour behaviour)
    {
        behaviour = NatBehaviour.EndpointIndependent;
        switch (text)
        {
            case "endpoint-independent":
                return null;
            case "address-dependent":
                behaviour = NatBehaviour.AddressDependent;
                return null;
            case "address-and-port-dependent":
                behaviour = NatBehaviour.AddressAndPortDependent;
                return null;
            case null:
                return new ScenarioError(path, "mapping and filtering are both required without a type");
            default:
                return new ScenarioError(
                    path,
                    $"'{text}' is not endpoint-independent, address-dependent or address-and-port-dependent"
                );
        }
    }

    private static QueueProfile Profile(ProfileDto? p) =>
        p is null
            ? QueueProfile.None
            : new QueueProfile(
                p.DelayMs ?? 0,
                p.JitterMs ?? 0,
                p.LossPercent ?? 0,
                p.RateKbps,
                p.QueueBytes ?? QueueProfile.DefaultQueueBytes
            );

    private static ScenarioError Required(string path, string property) => new($"{path}.{property}", $"{property} is required");

    private static ScenarioError UnknownNetwork(string path, string name) => new(path, $"no network is named '{name}'");

    private static string FirstSentence(string message)
    {
        int end = message.IndexOf(" Path:", StringComparison.Ordinal);
        return end < 0 ? message : message[..end];
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]*$")]
    private static partial Regex NamePattern();
}

internal sealed class ScenarioDto
{
    public ulong? Seed { get; init; }
    public int? TimeoutSeconds { get; init; }
    public List<NetworkDto>? Networks { get; init; }
    public List<NatDto>? Nats { get; init; }
    public List<NodeDto>? Nodes { get; init; }
}

internal sealed class NetworkDto
{
    public string? Name { get; init; }
    public string? Subnet { get; init; }
}

internal sealed class NatDto
{
    public string? Name { get; init; }
    public string? Inside { get; init; }
    public string? Outside { get; init; }
    public string? Address { get; init; }
    public string? Type { get; init; }
    public string? Mapping { get; init; }
    public string? Filtering { get; init; }
    public string? Ports { get; init; }
    public int? MappingTimeoutSeconds { get; init; }
    public ProfileDto? InsideUp { get; init; }
    public ProfileDto? InsideDown { get; init; }
    public ProfileDto? OutsideUp { get; init; }
    public ProfileDto? OutsideDown { get; init; }
}

internal sealed class NodeDto
{
    public string? Name { get; init; }
    public string? Network { get; init; }
    public string? Address { get; init; }
    public List<string>? Command { get; init; }
    public Dictionary<string, string>? Env { get; init; }
    public bool? Wait { get; init; }
    public ProfileDto? Up { get; init; }
    public ProfileDto? Down { get; init; }
    public JsonElement? ClockOffsetSeconds { get; init; }
}

internal sealed class ProfileDto
{
    public double? DelayMs { get; init; }
    public double? JitterMs { get; init; }
    public double? LossPercent { get; init; }
    public long? RateKbps { get; init; }
    public int? QueueBytes { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
)]
[JsonSerializable(typeof(ScenarioDto))]
internal sealed partial class ScenarioJsonContext : JsonSerializerContext;
