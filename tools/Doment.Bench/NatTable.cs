using System.Net;

namespace Doment.Bench;

internal sealed record MappingRecord(
    long TimeUs,
    string Nat,
    string Event,
    IPEndPoint Inside,
    IPEndPoint Outside,
    string Destination
);

internal readonly record struct NatOutbound(IPEndPoint Outside, MappingRecord? Created);

internal sealed class NatTable
{
    private const int LowPort = 1024;
    private const int PortCount = 65536 - LowPort;
    private const int End = 65536;

    private readonly NatSpec _spec;
    private readonly ulong _seed;
    private readonly long _timeoutUs;
    private readonly Dictionary<(IPEndPoint Inside, string Destination), Mapping> _byKey = [];
    private readonly Dictionary<int, Mapping> _byPort = [];

    // _next[p] == p when port p is free; otherwise it points towards the next port that may be free (index End
    // means none above). Expiry frees ports, which this structure cannot undo, so it is rebuilt lazily.
    private readonly int[] _next = new int[End + 1];
    private bool _nextStale;

    public NatTable(NatSpec spec, ulong seed)
    {
        _spec = spec;
        _seed = seed;
        _timeoutUs = spec.MappingTimeoutSeconds * 1_000_000L;
        RebuildNext();
    }

    public NatOutbound? Outbound(IPEndPoint inside, IPEndPoint destination, string portKey, long nowUs)
    {
        string mappingDestination = AtPrecision(_spec.Mapping, destination);
        if (_byKey.TryGetValue((inside, mappingDestination), out var mapping))
        {
            mapping.LastOutboundUs = nowUs;
            mapping.Allowed.Add(AtPrecision(_spec.Filtering, destination));
            return new NatOutbound(mapping.Outside, null);
        }

        int? port = _spec.Ports == PortPolicy.Preserve ? FreeFrom(inside.Port) : RandomPort(portKey);
        if (port is not { } chosen)
        {
            return null;
        }
        mapping = new Mapping(inside, new IPEndPoint(_spec.Address, chosen), mappingDestination, nowUs);
        mapping.Allowed.Add(AtPrecision(_spec.Filtering, destination));
        _byKey.Add((inside, mappingDestination), mapping);
        _byPort.Add(chosen, mapping);
        _next[chosen] = chosen + 1;
        return new NatOutbound(
            mapping.Outside,
            new MappingRecord(nowUs, _spec.Name, "created", inside, mapping.Outside, mappingDestination)
        );
    }

    public IPEndPoint? Inbound(IPEndPoint source, int outsidePort, long nowUs)
    {
        // Only outbound packets refresh a mapping (spec section 4), so the time is not used here.
        _ = nowUs;
        if (!_byPort.TryGetValue(outsidePort, out var mapping))
        {
            return null;
        }
        return
            _spec.Filtering == NatBehaviour.EndpointIndependent || mapping.Allowed.Contains(AtPrecision(_spec.Filtering, source))
            ? mapping.Inside
            : null;
    }

    public IPEndPoint? TryFindMapping(int outsidePort) =>
        _byPort.TryGetValue(outsidePort, out var mapping) ? mapping.Inside : null;

    public IReadOnlyList<MappingRecord> Expire(long nowUs)
    {
        var expired = _byPort.Values.Where(m => nowUs - m.LastOutboundUs >= _timeoutUs).ToList();
        if (expired.Count == 0)
        {
            return [];
        }
        foreach (var m in expired)
        {
            _byKey.Remove((m.Inside, m.Destination));
            _byPort.Remove(m.Outside.Port);
        }
        _nextStale = true;
        return
        [
            .. expired
                .OrderBy(m => m.LastOutboundUs)
                .ThenBy(m => m.Outside.Port)
                .Select(m => new MappingRecord(
                    m.LastOutboundUs + _timeoutUs,
                    _spec.Name,
                    "expired",
                    m.Inside,
                    m.Outside,
                    m.Destination
                )),
        ];
    }

    private static string AtPrecision(NatBehaviour behaviour, IPEndPoint endpoint) =>
        behaviour switch
        {
            NatBehaviour.EndpointIndependent => "*",
            NatBehaviour.AddressDependent => endpoint.Address.ToString(),
            _ => endpoint.ToString(),
        };

    private int? RandomPort(string portKey)
    {
        int port = LowPort;
        for (int attempt = 0; attempt < PortCount; attempt++)
        {
            port = LowPort + (int)(Fate.PortDraw(_seed, _spec.Name, portKey, attempt) % PortCount);
            if (!_byPort.ContainsKey(port))
            {
                return port;
            }
        }
        return FreeFrom(port);
    }

    // The first free port at or above start, wrapping from 65535 to 1024.
    private int? FreeFrom(int start)
    {
        if (_nextStale)
        {
            RebuildNext();
        }
        int port = Find(start);
        if (port == End)
        {
            port = Find(LowPort);
        }
        return port == End ? null : port;
    }

    private int Find(int port)
    {
        int root = port;
        while (_next[root] != root)
        {
            root = _next[root];
        }
        while (_next[port] != root)
        {
            (port, _next[port]) = (_next[port], root);
        }
        return root;
    }

    private void RebuildNext()
    {
        for (int p = 0; p < End; p++)
        {
            _next[p] = _byPort.ContainsKey(p) ? p + 1 : p;
        }
        _next[End] = End;
        _nextStale = false;
    }

    private sealed class Mapping(IPEndPoint inside, IPEndPoint outside, string destination, long lastOutboundUs)
    {
        public IPEndPoint Inside { get; } = inside;
        public IPEndPoint Outside { get; } = outside;
        public string Destination { get; } = destination;
        public long LastOutboundUs { get; set; } = lastOutboundUs;
        public HashSet<string> Allowed { get; } = new(StringComparer.Ordinal);
    }
}
