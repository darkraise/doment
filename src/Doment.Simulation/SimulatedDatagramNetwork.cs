using System.Diagnostics;
using System.Net;
using Doment.Core;
using Doment.Core.Transport;

namespace Doment.Simulation;

public delegate bool DropRule(ReadOnlySpan<byte> datagram, long ordinal);

// Delivers every datagram a rule does not drop, at once and in order; the queues are unbounded so that no test sees
// loss it did not script.
public sealed class SimulatedDatagramNetwork
{
    private readonly Lock _gate = new();
    private readonly Dictionary<SocketAddress, Endpoint> _endpoints = [];
    private readonly Dictionary<(SocketAddress From, SocketAddress To), Direction> _directions = [];
    private readonly Stack<byte[]> _pool = new();

    // What every socket of this network answers to SetTrafficClass.
    public TrafficClassStatus Marking { get; set; } = TrafficClassStatus.Marked;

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
            if (direction.Rule?.Invoke(datagram, ordinal) == true || !_endpoints.TryGetValue(to, out Endpoint? target))
            {
                _pool.Push(buffer);
                return;
            }

            // Enqueued under the gate, so that two threads sending one way are delivered in ordinal order.
            target.Enqueue(new Queued(buffer, datagram.Length, source.Address));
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

        public long Next { get; set; }
    }

    private readonly record struct Queued(byte[] Buffer, int Length, SocketAddress From);

    private sealed class Endpoint(SimulatedDatagramNetwork network, SocketAddress address) : IDatagramSocket
    {
        private readonly object _queueGate = new();
        private readonly Queue<Queued> _queue = new();
        private bool _disposed;

        public SocketAddress Address { get; } = address;

        public SocketAddress LocalAddress => Copy(Address);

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
            long deadline = Stopwatch.GetTimestamp() + Timeouts.Ticks(timeout, Stopwatch.Frequency);
            Queued item;
            lock (_queueGate)
            {
                while (true)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    if (_queue.TryDequeue(out item))
                    {
                        break;
                    }

                    long remaining = deadline - Stopwatch.GetTimestamp();
                    if (remaining <= 0)
                    {
                        return false;
                    }

                    Monitor.Wait(_queueGate, TimeSpan.FromSeconds((double)remaining / Stopwatch.Frequency));
                }
            }

            length = Math.Min(item.Length, buffer.Length);
            item.Buffer.AsSpan(0, length).CopyTo(buffer);
            from.Size = item.From.Size;
            item.From.Buffer.CopyTo(from.Buffer);
            network.Return(item.Buffer);
            return true;
        }

        public TrafficClassStatus SetTrafficClass(int dscp) => network.Marking;

        public void Enqueue(Queued item)
        {
            lock (_queueGate)
            {
                if (_disposed)
                {
                    return;
                }

                _queue.Enqueue(item);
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
    }
}
