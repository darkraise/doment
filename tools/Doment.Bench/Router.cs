using System.Buffers.Binary;
using System.Net;

namespace Doment.Bench;

internal readonly record struct Delivery(string Node, byte[] Packet);

internal sealed class Router
{
    private const int MaxHops = 64;

    private readonly Scenario _scenario;
    private readonly IBenchClock _clock;
    private readonly ITraceSink _sink;
    private readonly PortNames _names;
    private readonly Dictionary<string, NodeSpec> _nodes;
    private readonly Dictionary<string, NatTable> _tables;
    private readonly Dictionary<string, BenchQueue> _queues = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Node, string Source, string Destination), long> _sequences = [];
    private readonly HashSet<string> _exited = new(StringComparer.Ordinal);
    private readonly PriorityQueue<(Flight Flight, int Stage, long ReleaseUs), (long Time, long Order)> _events = new();
    private long _order;
    private bool _runEnded;

    public Router(Scenario s, ulong seed, IBenchClock clock, ITraceSink sink, IReadOnlyDictionary<string, PortRange> ephemeral)
    {
        _scenario = s;
        _clock = clock;
        _sink = sink;
        _names = new PortNames(s, ephemeral);
        _nodes = s.Nodes.ToDictionary(n => n.Name, StringComparer.Ordinal);
        _tables = s.Nats.ToDictionary(n => n.Name, n => new NatTable(n, seed), StringComparer.Ordinal);
        foreach (var node in s.Nodes)
        {
            AddQueue(node.Name, "up", node.Up, seed);
            AddQueue(node.Name, "down", node.Down, seed);
        }
        foreach (var nat in s.Nats)
        {
            AddQueue($"{nat.Name}.inside", "up", nat.InsideUp, seed);
            AddQueue($"{nat.Name}.inside", "down", nat.InsideDown, seed);
            AddQueue($"{nat.Name}.outside", "up", nat.OutsideUp, seed);
            AddQueue($"{nat.Name}.outside", "down", nat.OutsideDown, seed);
        }
    }

    public long? NextDeadlineMicroseconds => _events.TryPeek(out _, out var at) ? at.Time : null;

    public bool Drained => _runEnded && _events.Count == 0;

    public void NodeExited(string node) => _exited.Add(node);

    public void MarkRunEnd() => _runEnded = true;

    public void Read(string node, byte[] packet)
    {
        long now = _clock.NowMicroseconds;
        ExpireMappings(now);
        var sender = _nodes[node];
        var view = Packet.Parse(packet);

        if (!view.IsUdp || view.IsFragment)
        {
            Unsupported(now, sender, packet, view);
            return;
        }

        string source = _names.Source(node, view.Source.Port);
        string destination = _names.Destination(sender.Network, view.Destination, _tables);
        var id = new PacketIdentity(node, source, destination, NextSequence(node, source, destination));
        var flight = new Flight(id, $"{source}>{destination}", (byte[])packet.Clone());
        string flow = Flow(view);

        if (_runEnded && !_exited.Contains(node))
        {
            Drop(now, flight, flow, "run-ended");
            return;
        }
        flight.Network = sender.Network;
        flight.Attachment = sender.Name;
        if (NextHop(flight) is { } fate)
        {
            Drop(now, flight, flow, fate);
            return;
        }
        Offer(flight, 0, now);
    }

    public IReadOnlyList<Delivery> Release()
    {
        long now = _clock.NowMicroseconds;
        ExpireMappings(now);
        var deliveries = new List<Delivery>();
        while (_events.TryPeek(out var e, out var at) && at.Time <= now)
        {
            _events.Dequeue();
            var flight = e.Flight;
            _sink.Lateness(flight.Stages[e.Stage].Queue.Name, now - e.ReleaseUs);
            if (e.Stage + 1 < flight.Stages.Count)
            {
                Offer(flight, e.Stage + 1, e.ReleaseUs);
            }
            else if (flight.Receiver is null)
            {
                if (CrossNat(flight, now) is { } fate)
                {
                    Drop(now, flight, flight.Stages[e.Stage].Flow, fate);
                }
                else
                {
                    Offer(flight, e.Stage + 1, e.ReleaseUs);
                }
            }
            else if (_exited.Contains(flight.Receiver))
            {
                Drop(now, flight, flight.Stages[e.Stage].Flow, "node-exited");
            }
            else
            {
                deliveries.Add(new Delivery(flight.Receiver, flight.Packet));
            }
        }
        return deliveries;
    }

    // Adds the next hop from the flight's attachment (spec section 5): the attachment's up queue, then the down queue
    // of the attachment that owns the destination on its network, or of the NAT it crosses when none does. Only the
    // scenario decides the hop; the NAT's table is consulted when the packet leaves that down queue (CrossNat).
    private string? NextHop(Flight flight)
    {
        if (++flight.Hops > MaxHops)
        {
            return "no-route";
        }
        var view = Packet.Parse(flight.Packet);
        string flow = Flow(view);
        string network = flight.Network;
        if (
            _scenario.Nodes.FirstOrDefault(n => n.Network == network && n.Address.Equals(view.Destination.Address)) is
            { } receiver
        )
        {
            AddHop(flight, $"{receiver.Name}/down", flow);
            flight.Receiver = receiver.Name;
            return null;
        }
        if (_scenario.Nats.FirstOrDefault(n => n.Outside == network && n.Address.Equals(view.Destination.Address)) is { } inbound)
        {
            if (flight.TranslatedBy.Contains(inbound.Name))
            {
                return "hairpin";
            }
            AddHop(flight, $"{inbound.Name}.outside/down", flow);
            flight.Crossing = (inbound, Inbound: true);
            return null;
        }
        if (_scenario.Nats.FirstOrDefault(n => n.Inside == network) is { } outbound)
        {
            AddHop(flight, $"{outbound.Name}.inside/down", flow);
            flight.Crossing = (outbound, Inbound: false);
            return null;
        }
        return "no-route";
    }

    private void AddHop(Flight flight, string down, string flow)
    {
        flight.Stages.Add(new Stage(_queues[$"{flight.Attachment}/up"], flow));
        flight.Stages.Add(new Stage(_queues[down], flow));
    }

    // The packet has reached the NAT: it filters or translates with the mappings of this moment, so a packet lost or
    // still queued before the NAT neither opens nor refreshes a mapping.
    private string? CrossNat(Flight flight, long now)
    {
        var (nat, inbound) = flight.Crossing!.Value;
        var view = Packet.Parse(flight.Packet);
        if (inbound)
        {
            if (_tables[nat.Name].Inbound(view.Source, view.Destination.Port, now) is not { } inside)
            {
                return "filtered";
            }
            Packet.RewriteDestination(flight.Packet, inside);
            flight.Network = nat.Inside;
            flight.Attachment = $"{nat.Name}.inside";
        }
        else
        {
            if (nat.Mapping > flight.Precision)
            {
                flight.Precision = nat.Mapping;
            }
            string key = $"{flight.Id.Node} {flight.Id.SourceName} {AtPrecision(flight.Id.DestinationName, flight.Precision)}";
            if (_tables[nat.Name].Outbound(view.Source, view.Destination, key, now) is not { } mapped)
            {
                return "no-route";
            }
            if (mapped.Created is { } created)
            {
                _sink.Mapping(created);
            }
            Packet.RewriteSource(flight.Packet, mapped.Outside);
            flight.TranslatedBy.Add(nat.Name);
            flight.Network = nat.Outside;
            flight.Attachment = $"{nat.Name}.outside";
        }
        flight.Crossing = null;
        return NextHop(flight);
    }

    private void Offer(Flight flight, int stage, long timeUs)
    {
        var (queue, flow) = flight.Stages[stage];
        var id = flight.Id;
        switch (queue.Offer(id, flight.Packet.Length, timeUs))
        {
            case QueueOutcome.Scheduled s:
                Trace(timeUs, queue.Name, flight, flow, "delivered", s.DelayUs);
                _events.Enqueue((flight, stage, s.ReleaseUs), (s.ReleaseUs, _order++));
                break;
            case QueueOutcome.Overflowed:
                Trace(timeUs, queue.Name, flight, flow, "queue", null);
                break;
            default:
                Trace(timeUs, queue.Name, flight, flow, "loss", null);
                break;
        }
    }

    private void Unsupported(long now, NodeSpec sender, byte[] packet, PacketView view)
    {
        if (Ports(packet) is var (sourcePort, destinationPort))
        {
            var destinationEndpoint = new IPEndPoint(view.Destination.Address, destinationPort);
            string source = _names.Existing(sender.Name, sourcePort);
            string destination = _names.Destination(sender.Network, destinationEndpoint, _tables);
            long seq = NextSequence(sender.Name, source, destination);
            _sink.Packet(
                new TraceRecord(
                    now,
                    ReportBuilder.RouterQueue,
                    sender.Name,
                    $"{source}>{destination}",
                    $"{view.Source.Address}:{sourcePort}>{destinationEndpoint}",
                    seq,
                    packet.Length,
                    "unsupported",
                    null
                )
            );
            return;
        }
        string addresses = $"{view.Source.Address}>{view.Destination.Address}";
        _sink.Packet(
            new TraceRecord(
                now,
                ReportBuilder.RouterQueue,
                sender.Name,
                addresses,
                addresses,
                null,
                packet.Length,
                "unsupported",
                null
            )
        );
    }

    // TCP and UDP carry their ports in the first four bytes after the IPv4 header; a later fragment carries none.
    private static (int Source, int Destination)? Ports(ReadOnlySpan<byte> ip)
    {
        if (ip.Length < 20 || ip[0] >> 4 != 4)
        {
            return null;
        }
        int ihl = (ip[0] & 0x0F) * 4;
        bool laterFragment = (BinaryPrimitives.ReadUInt16BigEndian(ip[6..]) & 0x1FFF) != 0;
        if (ip[9] is not (6 or 17) || laterFragment || ip.Length < ihl + 4)
        {
            return null;
        }
        return (BinaryPrimitives.ReadUInt16BigEndian(ip[ihl..]), BinaryPrimitives.ReadUInt16BigEndian(ip[(ihl + 2)..]));
    }

    private void Drop(long now, Flight flight, string flow, string fate) =>
        Trace(now, ReportBuilder.RouterQueue, flight, flow, fate, null);

    private void Trace(long timeUs, string queue, Flight flight, string flow, string fate, long? delayUs) =>
        _sink.Packet(
            new TraceRecord(
                timeUs,
                queue,
                flight.Id.Node,
                flight.IdText,
                flow,
                flight.Id.Sequence,
                flight.Packet.Length,
                fate,
                delayUs
            )
        );

    private void ExpireMappings(long now)
    {
        foreach (var nat in _scenario.Nats)
        {
            foreach (var record in _tables[nat.Name].Expire(now))
            {
                _sink.Mapping(record);
            }
        }
    }

    private long NextSequence(string node, string source, string destination)
    {
        long seq = _sequences.GetValueOrDefault((node, source, destination));
        _sequences[(node, source, destination)] = seq + 1;
        return seq;
    }

    private void AddQueue(string attachment, string direction, QueueProfile profile, ulong seed)
    {
        string name = $"{attachment}/{direction}";
        _queues.Add(name, new BenchQueue(name, profile, seed));
    }

    private static string Flow(PacketView view) => $"{view.Source}>{view.Destination}";

    // A NAT-followed name (address:node/ordinal) keeps its address part at address precision.
    private static string AtPrecision(string destinationName, NatBehaviour precision) =>
        precision switch
        {
            NatBehaviour.EndpointIndependent => "*",
            NatBehaviour.AddressDependent => destinationName[..destinationName.IndexOf(':', StringComparison.Ordinal)],
            _ => destinationName,
        };

    private sealed record Stage(BenchQueue Queue, string Flow);

    private sealed class Flight(PacketIdentity id, string idText, byte[] packet)
    {
        public PacketIdentity Id { get; } = id;
        public string IdText { get; } = idText;
        public byte[] Packet { get; } = packet;
        public List<Stage> Stages { get; } = [];
        public string? Receiver { get; set; }
        public string Network { get; set; } = "";
        public string Attachment { get; set; } = "";
        public HashSet<string> TranslatedBy { get; } = new(StringComparer.Ordinal);
        public NatBehaviour Precision { get; set; } = NatBehaviour.EndpointIndependent;
        public (NatSpec Nat, bool Inbound)? Crossing { get; set; }
        public int Hops { get; set; }
    }
}
