using System.Net;
using System.Net.Sockets;
using Doment.Core.Seams;
using Doment.Core.Transport;
using Doment.Protocol.Media;

namespace Doment.Simulation;

// In-order connections between addresses. Each direction is a pipe: what a connection sends drains at the pipe's rate
// on the network's clock, first from a kernel buffer of a fixed size and behind it from the connection's own send
// buffer, which is what QueuedBytes counts. A pipe never loses or reorders, and delivers a record once its last
// byte has left. Nothing runs between calls: every call brings the pipes it touches up to the clock's time.
//
// Built over a datagram network, it wakes that network's readiness wait for the socket at a listener's address and for
// the socket at the address a connection was made from.
public sealed class SimulatedStreamNetwork
{
    private const int DefaultKernelBytes = 64 * 1024;

    private readonly Lock _gate = new();
    private readonly IMonotonicClock _clock;
    private readonly SimulatedDatagramNetwork? _signals;
    private readonly Dictionary<SocketAddress, Listener> _listeners = [];
    private readonly Dictionary<SocketAddress, List<Connection>> _connected = [];
    private readonly Dictionary<(SocketAddress From, SocketAddress To), PipeSettings> _settings = [];
    private readonly Stack<byte[]> _pool = new();

    public SimulatedStreamNetwork(IMonotonicClock clock, SimulatedDatagramNetwork? signals = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        _signals = signals;
        signals?.Attach(this);
    }

    // What every listener and connection of this network answers to SetTrafficClass.
    public TrafficClassStatus Marking { get; set; } = TrafficClassStatus.Marked;

    public IStreamListener Listen(IPEndPoint address)
    {
        ArgumentNullException.ThrowIfNull(address);
        SocketAddress key = address.Serialize();
        lock (_gate)
        {
            if (_listeners.ContainsKey(key))
            {
                throw new InvalidOperationException($"{address} is already listening");
            }

            var listener = new Listener(this, key);
            _listeners[key] = listener;
            return listener;
        }
    }

    // Null when nothing listens at the address. The connection is made at once and may send before it is accepted.
    public IStreamConnection? Connect(IPEndPoint from, IPEndPoint to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        SocketAddress source = from.Serialize();
        SocketAddress target = to.Serialize();
        Connection client;
        lock (_gate)
        {
            if (!_listeners.TryGetValue(target, out Listener? listener))
            {
                return null;
            }

            var up = new PipeState(SettingsOf(source, target), _clock.Frequency, _clock.Now);
            var down = new PipeState(SettingsOf(target, source), _clock.Frequency, _clock.Now);
            client = new Connection(this, target, outbound: up, inbound: down, wakes: target) { ConnectedFrom = source };
            listener.Pending.Enqueue(
                new Connection(this, source, outbound: down, inbound: up, wakes: source) { From = listener }
            );
            if (!_connected.TryGetValue(source, out List<Connection>? connected))
            {
                connected = [];
                _connected[source] = connected;
            }

            connected.Add(client);
        }

        _signals?.Signal(target);
        return client;
    }

    // The rate of every connection's bytes from one address to the other (0 is unlimited) and the size of the sending
    // kernel's buffer. Without a call a pipe is unlimited.
    public void Pipe(IPEndPoint from, IPEndPoint to, int rateKbps, int kernelBufferBytes)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentOutOfRangeException.ThrowIfNegative(rateKbps);
        ArgumentOutOfRangeException.ThrowIfLessThan(kernelBufferBytes, 1);
        lock (_gate)
        {
            PipeSettings settings = SettingsOf(from.Serialize(), to.Serialize());
            settings.RateKbps = rateKbps;
            settings.KernelBytes = kernelBufferBytes;
        }
    }

    // The pipe's rate from a time on the network's clock, in its ticks.
    public void Schedule(IPEndPoint from, IPEndPoint to, long at, int rateKbps)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentOutOfRangeException.ThrowIfNegative(rateKbps);
        lock (_gate)
        {
            List<(long At, int RateKbps)> changes = SettingsOf(from.Serialize(), to.Serialize()).Changes;
            int index = changes.Count;
            while (index > 0 && changes[index - 1].At > at)
            {
                index--;
            }

            changes.Insert(index, (at, rateKbps));
        }
    }

    // When the listener at the address next has something to accept or read, or a connection made from the address
    // something to read: at or before now when it is there already, long.MaxValue when nothing is on its way.
    internal long NextDue(SocketAddress address, long now)
    {
        lock (_gate)
        {
            long due = long.MaxValue;
            if (_connected.TryGetValue(address, out List<Connection>? connected))
            {
                foreach (Connection connection in connected)
                {
                    due = Math.Min(due, connection.Inbound.NextDue(now));
                }
            }

            if (!_listeners.TryGetValue(address, out Listener? listener))
            {
                return due;
            }

            if (listener.Pending.Count > 0)
            {
                return now;
            }

            foreach (Connection connection in listener.Accepted)
            {
                due = Math.Min(due, connection.Inbound.NextDue(now));
            }

            return due;
        }
    }

    private PipeSettings SettingsOf(SocketAddress from, SocketAddress to)
    {
        if (!_settings.TryGetValue((from, to), out PipeSettings? settings))
        {
            settings = new PipeSettings();
            _settings[(from, to)] = settings;
        }

        return settings;
    }

    private byte[] Rent() => _pool.TryPop(out byte[]? buffer) ? buffer : new byte[MediaLimits.MaxDatagram];

    private sealed class PipeSettings
    {
        public int RateKbps { get; set; }

        public int KernelBytes { get; set; } = DefaultKernelBytes;

        public List<(long At, int RateKbps)> Changes { get; } = [];

        public long BytesPerSecondAt(long time)
        {
            int rate = RateKbps;
            foreach ((long at, int changed) in Changes)
            {
                if (at > time)
                {
                    break;
                }

                rate = changed;
            }

            return rate * 125L;
        }

        public long NextChangeAfter(long time)
        {
            foreach ((long at, _) in Changes)
            {
                if (at > time)
                {
                    return at;
                }
            }

            return long.MaxValue;
        }
    }

    private readonly record struct Sent(byte[] Buffer, int Length, long End);

    // One direction of one connection. Offsets count the bytes written since the connection opened, prefixes included.
    private sealed class PipeState(PipeSettings settings, long frequency, long now)
    {
        private readonly Queue<Sent> _records = new();
        private long _at = now;
        private long _left;

        // Byte-ticks of sending not yet amounting to a whole byte.
        private long _carry;

        public long Written { get; private set; }

        public bool SenderClosed { get; private set; }

        public bool ReceiverClosed { get; private set; }

        public int Queued => (int)Math.Max(0, Written - _left - settings.KernelBytes);

        public void Advance(long time)
        {
            while (_left < Written)
            {
                long rate = settings.BytesPerSecondAt(_at);
                if (rate == 0)
                {
                    _left = Written;
                    break;
                }

                if (_at >= time)
                {
                    break;
                }

                long until = Math.Min(time, settings.NextChangeAfter(_at));
                Int128 sending = _carry + ((Int128)rate * (until - _at));
                _left = (long)Int128.Min(Written, _left + (sending / frequency));
                _carry = (long)(sending % frequency);
                _at = until;
            }

            _at = Math.Max(_at, time);
            if (_left == Written)
            {
                _carry = 0;
            }
        }

        public void Write(byte[] buffer, int length)
        {
            Written += StreamTransport.PrefixBytes + length;
            _records.Enqueue(new Sent(buffer, length, Written));
            Advance(_at);
        }

        public bool TryTake(out Sent record)
        {
            if (_records.TryPeek(out record) && record.End <= _left)
            {
                _records.Dequeue();
                return true;
            }

            record = default;
            return false;
        }

        public bool Ended => SenderClosed && _records.Count == 0 && _left == Written;

        // When the next record, or the sender's close, can be read; long.MaxValue with nothing on its way.
        public long NextDue(long time)
        {
            Advance(time);
            if (_records.TryPeek(out Sent record))
            {
                return TimeOf(record.End);
            }

            return SenderClosed ? TimeOf(Written) : long.MaxValue;
        }

        // What the kernel holds still goes out; the records behind it are dropped and returned through the callback.
        public void CloseSender(long time, Action<byte[]> dropped)
        {
            if (SenderClosed)
            {
                return;
            }

            Advance(time);
            SenderClosed = true;
            long end = Math.Min(Written, _left + settings.KernelBytes);
            for (int count = _records.Count; count > 0; count--)
            {
                Sent record = _records.Dequeue();
                if (record.End <= end)
                {
                    _records.Enqueue(record);
                }
                else
                {
                    dropped(record.Buffer);
                }
            }

            Written = end;
        }

        public void CloseReceiver(Action<byte[]> dropped)
        {
            ReceiverClosed = true;
            while (_records.TryDequeue(out Sent record))
            {
                dropped(record.Buffer);
            }
        }

        private long TimeOf(long offset)
        {
            long time = _at;
            long left = _left;
            long carry = _carry;
            while (left < offset)
            {
                long rate = settings.BytesPerSecondAt(time);
                if (rate == 0)
                {
                    break;
                }

                long change = settings.NextChangeAfter(time);
                Int128 needed = ((Int128)(offset - left) * frequency) - carry;
                Int128 ticks = (needed + rate - 1) / rate;
                if (change == long.MaxValue || ticks <= change - time)
                {
                    return time + (long)ticks;
                }

                Int128 sending = carry + ((Int128)rate * (change - time));
                left += (long)(sending / frequency);
                carry = (long)(sending % frequency);
                time = change;
            }

            return time;
        }
    }

    private sealed class Listener(SimulatedStreamNetwork network, SocketAddress address) : IStreamListener
    {
        private bool _disposed;

        public Queue<Connection> Pending { get; } = new();

        public List<Connection> Accepted { get; } = [];

        public SocketAddress LocalAddress
        {
            get
            {
                var copy = new SocketAddress(address.Family, address.Size);
                address.Buffer.CopyTo(copy.Buffer);
                return copy;
            }
        }

        public bool TryAccept(out IStreamConnection? connection)
        {
            lock (network._gate)
            {
                if (!_disposed && Pending.TryDequeue(out Connection? pending))
                {
                    Accepted.Add(pending);
                    connection = pending;
                    return true;
                }
            }

            connection = null;
            return false;
        }

        public SocketError TakeFailure() => SocketError.Success;

        public TrafficClassStatus SetTrafficClass(int dscp) => network.Marking;

        public void Dispose()
        {
            Connection[] refused;
            lock (network._gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                network._listeners.Remove(address);
                refused = [.. Pending];
                Pending.Clear();
            }

            foreach (Connection connection in refused)
            {
                connection.Dispose();
            }
        }
    }

    // One end, with the address whose wait its records and its close wake: the other end's. A host end knows the
    // listener it came from, a client end the address it was connected from.
    private sealed class Connection(
        SimulatedStreamNetwork network,
        SocketAddress peer,
        PipeState outbound,
        PipeState inbound,
        SocketAddress? wakes
    ) : IStreamConnection
    {
        private int _bound = StreamTransport.InitialBufferBytes;
        private bool _disposed;

        public Listener? From { get; init; }

        public SocketAddress? ConnectedFrom { get; init; }

        public PipeState Inbound => inbound;

        public SocketAddress Peer
        {
            get
            {
                var copy = new SocketAddress(peer.Family, peer.Size);
                peer.Buffer.CopyTo(copy.Buffer);
                return copy;
            }
        }

        public int QueuedBytes
        {
            get
            {
                lock (network._gate)
                {
                    if (_disposed)
                    {
                        return 0;
                    }

                    outbound.Advance(network._clock.Now);
                    return outbound.Queued;
                }
            }
        }

        public StreamSend Send(ReadOnlySpan<byte> sealedRecord, bool reserved)
        {
            if (sealedRecord.Length is < 1 or > MediaLimits.MaxDatagram)
            {
                throw new ArgumentException("a record is 1 to 1,200 bytes", nameof(sealedRecord));
            }

            lock (network._gate)
            {
                if (_disposed || outbound.ReceiverClosed)
                {
                    return StreamSend.Closed;
                }

                outbound.Advance(network._clock.Now);
                int limit = reserved ? _bound : _bound - StreamTransport.ReservedBytes;
                if (outbound.Queued + StreamTransport.PrefixBytes + sealedRecord.Length > limit)
                {
                    return StreamSend.Full;
                }

                byte[] buffer = network.Rent();
                sealedRecord.CopyTo(buffer);
                outbound.Write(buffer, sealedRecord.Length);
            }

            Wake();
            return StreamSend.Queued;
        }

        public StreamReceive TryReceive(Span<byte> record, out int length)
        {
            length = 0;
            lock (network._gate)
            {
                if (_disposed)
                {
                    return StreamReceive.Closed;
                }

                inbound.Advance(network._clock.Now);
                if (inbound.TryTake(out Sent sent))
                {
                    length = sent.Length;
                    sent.Buffer.AsSpan(0, length).CopyTo(record);
                    network._pool.Push(sent.Buffer);
                    return StreamReceive.Record;
                }

                return inbound.Ended ? StreamReceive.Closed : StreamReceive.None;
            }
        }

        public void SetBufferBytes(int bytes)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(bytes, StreamTransport.MinimumBufferBytes);
            lock (network._gate)
            {
                _bound = bytes;
            }
        }

        public TrafficClassStatus SetTrafficClass(int dscp) => network.Marking;

        public void Dispose()
        {
            lock (network._gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                outbound.CloseSender(network._clock.Now, network._pool.Push);
                inbound.CloseReceiver(network._pool.Push);
                From?.Accepted.Remove(this);
                if (ConnectedFrom is not null && network._connected.TryGetValue(ConnectedFrom, out List<Connection>? connected))
                {
                    connected.Remove(this);
                    if (connected.Count == 0)
                    {
                        network._connected.Remove(ConnectedFrom);
                    }
                }
            }

            Wake();
        }

        private void Wake()
        {
            if (wakes is not null)
            {
                network._signals?.Signal(wakes);
            }
        }
    }
}
