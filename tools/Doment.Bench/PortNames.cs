using System.Globalization;
using System.Net;

namespace Doment.Bench;

// Spec section 6: a port inside a node's ephemeral range is named by its ordinal among that node's source ports, in
// order of first use; any other port keeps its number.
internal sealed class PortNames(Scenario scenario, IReadOnlyDictionary<string, PortRange> ephemeral)
{
    private readonly Dictionary<(string Node, int Port), string> _ordinals = [];
    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

    public string Source(string node, int port)
    {
        if (_ordinals.TryGetValue((node, port), out string? name))
        {
            return name;
        }
        if (!Range(node).Contains(port))
        {
            return Number(port);
        }
        int ordinal = _counts.GetValueOrDefault(node);
        _counts[node] = ordinal + 1;
        name = "p" + ordinal.ToString(CultureInfo.InvariantCulture);
        _ordinals.Add((node, port), name);
        return name;
    }

    public string Existing(string node, int port) => _ordinals.TryGetValue((node, port), out string? name) ? name : Number(port);

    public string Destination(string network, IPEndPoint destination, IReadOnlyDictionary<string, NatTable> tables)
    {
        string? current = network;
        while (current is not null)
        {
            if (Owner(current, destination.Address) is { } node)
            {
                return $"{destination.Address}:{Existing(node.Name, destination.Port)}";
            }
            if (OutsideOwner(current, destination.Address) is { } nat)
            {
                return Inward(nat, destination.Port, tables) is var (inner, ordinal)
                    ? $"{destination.Address}:{inner}/{ordinal}"
                    : destination.ToString();
            }
            current = scenario.Nats.FirstOrDefault(n => n.Inside == current)?.Outside;
        }
        return destination.ToString();
    }

    private (string Node, string Ordinal)? Inward(NatSpec nat, int port, IReadOnlyDictionary<string, NatTable> tables)
    {
        if (tables[nat.Name].TryFindMapping(port) is not { } inside)
        {
            return null;
        }
        if (Owner(nat.Inside, inside.Address) is { } node)
        {
            return _ordinals.TryGetValue((node.Name, inside.Port), out string? ordinal) ? (node.Name, ordinal) : null;
        }
        return OutsideOwner(nat.Inside, inside.Address) is { } inner ? Inward(inner, inside.Port, tables) : null;
    }

    private NodeSpec? Owner(string network, IPAddress address) =>
        scenario.Nodes.FirstOrDefault(n => n.Network == network && n.Address.Equals(address));

    private NatSpec? OutsideOwner(string network, IPAddress address) =>
        scenario.Nats.FirstOrDefault(n => n.Outside == network && n.Address.Equals(address));

    private PortRange Range(string node) => ephemeral.TryGetValue(node, out var range) ? range : PortRange.Default;

    private static string Number(int port) => port.ToString(CultureInfo.InvariantCulture);
}
