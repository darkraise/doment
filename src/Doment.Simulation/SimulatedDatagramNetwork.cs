using System.Diagnostics;
using System.Net;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Transport;

namespace Doment.Simulation;

public delegate bool DropRule(ReadOnlySpan<byte> datagram, long ordinal);

// Delivers every datagram a rule does not drop, in order and at once unless its direction has a link, which gives
// each datagram a delivery time on the network's clock or drops it. The queues are unbounded so that no test sees
// loss it did not script.
//
// A receive or readiness wait with nothing in flight blocks in real time until something is sent; with something in
// flight it waits on the network's clock, so a ManualClock moves to the delivery time and never past the timeout.
public sealed class SimulatedDatagramNetwork
{
    private readonly Lock _gate = new();
    private readonly IMonotonicClock _clock;
    private ulong _seed;
    private bool _refuse;
    private volatile SimulatedStreamNetwork? _streams;
    private readonly Dictionary<SocketAddress, Endpoint> _endpoints = [];
    private readonly Dictionary<(SocketAddress From, SocketAddress To), Direction> _directions = [];
    private readonly Stack<byte[]> _pool = new();

    // What every socket of this network answers to SetTrafficClass.
    public TrafficClassStatus Marking { get; set; } = TrafficClassStatus.Marked;

    public SimulatedDatagramNetwork()
        : this(SystemClock.Instance) { }

    public SimulatedDatagramNetwork(IMonotonicClock clock, ulong seed = 1)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        _seed = seed;
    }

    public IDatagramSocket Open(IPEndPoint address)
    {
        ArgumentNullException.ThrowIfNull(address);
        SocketAddress key = address.Serialize();
        lock (_gate)
        {
            if (_endpoints.ContainsKey(key))
            {
                throw new InvalidOperationException($"{address} is already open");
            }

            var endpoint = new Endpoint(this, key);
            _endpoints[key] = endpoint;
            return endpoint;
        }
    }

    public void Drop(IPEndPoint from, IPEndPoint to, DropRule rule)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        lock (_gate)
        {
            DirectionOf(from.Serialize(), to.Serialize()).Rule = rule;
        }
    }

    // The model's frequency is this network's clock's.
    public void Link(IPEndPoint from, IPEndPoint to, LinkModel model)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(model);
        lock (_gate)
        {
            DirectionOf(from.Serialize(), to.Serialize()).Link = model;
        }
    }

    // A link whose draws follow from the network's seed and the order of these calls.
    public void Link(IPEndPoint from, IPEndPoint to, LinkProfile profile)
    {
        ulong seed;
        lock (_gate)
        {
            seed = SplitMix64.Next(ref _seed);
        }

        Link(from, to, new LinkModel(profile, seed, _clock.Frequency));
    }

    // While refused, every datagram sent on this network is dropped: the blocked-UDP case.
    public void RefuseUdp(bool refuse)
    {
        lock (_gate)
        {
            _refuse = refuse;
        }
    }

    // True once a datagram can be received on the socket; with a stream network built over this one, also once its
    // listener at the socket's address has a connection to accept, or a connection accepted from it has a record or
    // its peer's close to read.
    public IReadinessWait Readiness(IDatagramSocket socket)
    {
        if (socket is not Endpoint endpoint || !endpoint.BelongsTo(this))
        {
            throw new ArgumentException("the socket is not one of this network's", nameof(socket));
        }

        return endpoint;
    }

    internal void Attach(SimulatedStreamNetwork streams)
    {
        lock (_gate)
        {
            if (_streams is not null)
            {
                throw new InvalidOperationException("the network already signals for a stream network");
            }

            _streams = streams;
        }
    }

    // Called with no stream network lock held: a waiter holds its socket's lock while it asks the stream network.
    internal void Signal(SocketAddress address)
    {
        Endpoint? endpoint;
        lock (_gate)
        {
            _endpoints.TryGetValue(address, out endpoint);
        }

        endpoint?.Signal();
    }

    private Direction DirectionOf(SocketAddress from, SocketAddress to)
    {
        if (!_directions.TryGetValue((from, to), out Direction? direction))
        {
            direction = new Direction();
            _directions[(Copy(from), Copy(to))] = direction;
        }

        return direction;
    }

    private void Send(Endpoint source, ReadOnlySpan<byte> datagram, SocketAddress to)
    {
        byte[] buffer = Rent(datagram.Length);
        datagram.CopyTo(buffer);
        lock (_gate)
        {
            Direction direction = DirectionOf(source.Address, to);
            long ordinal = direction.Next++;
            long due = _clock.Now;
            if (
                _refuse
                || direction.Rule?.Invoke(datagram, ordinal) == true
                || !_endpoints.TryGetValue(to, out Endpoint? target)
                || direction.Link?.Offer(Math.Max(1, datagram.Length), due, out due) == false
            )
            {
                _pool.Push(buffer);
                return;
            }

            // Enqueued under the gate, so that two threads sending one way are delivered in ordinal order.
            target.Enqueue(new Queued(buffer, datagram.Length, source.Address), due);
        }
    }

    private byte[] Rent(int length)
    {
        lock (_gate)
        {
            if (_pool.TryPop(out byte[]? buffer) && buffer.Length >= length)
            {
                return buffer;
            }
        }

        return new byte[Math.Max(length, 1500)];
    }

    private void Return(byte[] buffer)
    {
        lock (_gate)
        {
            _pool.Push(buffer);
        }
    }

    private void Close(Endpoint endpoint)
    {
        lock (_gate)
        {
            if (_endpoints.TryGetValue(endpoint.Address, out Endpoint? open) && ReferenceEquals(open, endpoint))
            {
                _endpoints.Remove(endpoint.Address);
            }
        }
    }

    private static SocketAddress Copy(SocketAddress address)
    {
        var copy = new SocketAddress(address.Family, address.Size);
        address.Buffer.CopyTo(copy.Buffer);
        return copy;
    }

    private sealed class Direction
    {
        public DropRule? Rule { get; set; }

        public LinkModel? Link { get; set; }

        public long Next { get; set; }
    }

    private readonly record struct Queued(byte[] Buffer, int Length, SocketAddress From);

    private sealed class Endpoint(SimulatedDatagramNetwork network, SocketAddress address) : IDatagramSocket, IReadinessWait
    {
        private static readonly TimeSpan StopSlice = TimeSpan.FromMilliseconds(50);

        private readonly object _queueGate = new();

        // Ordered by delivery time, then by arrival: a link with independent jitter delivers out of sending order.
        private readonly PriorityQueue<Queued, (long Due, long Arrival)> _queue = new();
        private long _arrivals;
        private bool _disposed;

        public SocketAddress Address { get; } = address;

        public SocketAddress LocalAddress => Copy(Address);

        public bool BelongsTo(SimulatedDatagramNetwork other) => ReferenceEquals(network, other);

        public void Send(ReadOnlySpan<byte> datagram, SocketAddress to)
        {
            if (!Volatile.Read(ref _disposed))
            {
                network.Send(this, datagram, to);
            }
        }

        public bool TryReceive(Span<byte> buffer, SocketAddress from, TimeSpan timeout, out int length)
        {
            length = 0;
            if (!Await(timeout, take: true, CancellationToken.None, out Queued item))
            {
                return false;
            }

            length = Math.Min(item.Length, buffer.Length);
            item.Buffer.AsSpan(0, length).CopyTo(buffer);
            from.Size = item.From.Size;
            item.From.Buffer.CopyTo(from.Buffer);
            network.Return(item.Buffer);
            return true;
        }

        public bool Wait(TimeSpan timeout, CancellationToken stop) => Await(timeout, take: false, stop, out _);

        public TrafficClassStatus SetTrafficClass(int dscp) => network.Marking;

        public void Enqueue(Queued item, long due)
        {
            lock (_queueGate)
            {
                if (_disposed)
                {
                    return;
                }

                _queue.Enqueue(item, (due, _arrivals++));
                Monitor.PulseAll(_queueGate);
            }
        }

        public void Signal()
        {
            lock (_queueGate)
            {
                Monitor.PulseAll(_queueGate);
            }
        }

        public void Dispose()
        {
            lock (_queueGate)
            {
                _disposed = true;
                Monitor.PulseAll(_queueGate);
            }

            network.Close(this);
        }

        // Taking waits for a datagram only; a readiness wait also asks the stream network, and takes nothing.
        private bool Await(TimeSpan timeout, bool take, CancellationToken stop, out Queued item)
        {
            IMonotonicClock clock = network._clock;
            long realDeadline = Stopwatch.GetTimestamp() + Timeouts.Ticks(timeout, Stopwatch.Frequency);
            long deadline = clock.Now + Timeouts.Ticks(timeout, clock.Frequency);
            long slice = Math.Max(1, clock.Frequency / 200);
            item = default;
            while (!stop.IsCancellationRequested)
            {
                long now;
                long due = long.MaxValue;
                lock (_queueGate)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    now = clock.Now;
                    if (_queue.TryPeek(out _, out (long Due, long Arrival) first))
                    {
                        due = first.Due;
                    }

                    if (due <= now && take)
                    {
                        item = _queue.Dequeue();
                        return true;
                    }

                    if (!take && network._streams is { } streams)
                    {
                        due = Math.Min(due, streams.NextDue(Address, now));
                    }

                    if (due <= now)
                    {
                        return true;
                    }

                    if (due == long.MaxValue)
                    {
                        long remaining = realDeadline - Stopwatch.GetTimestamp();
                        if (remaining <= 0)
                        {
                            return false;
                        }

                        var wait = TimeSpan.FromSeconds((double)remaining / Stopwatch.Frequency);
                        Monitor.Wait(_queueGate, stop.CanBeCanceled && wait > StopSlice ? StopSlice : wait);
                        continue;
                    }
                }

                if (now >= deadline)
                {
                    return false;
                }

                // In slices, so that something sent meanwhile and due sooner is at most one slice late.
                clock.WaitUntil(Math.Min(Math.Min(due, deadline), now + slice), stop);
            }

            return false;
        }
    }
}
