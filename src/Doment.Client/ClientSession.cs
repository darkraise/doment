using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using Doment.Core.Seams;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Protocol.Skeleton;

namespace Doment.Client;

public sealed class ClientSession(
    IDatagramSocket socket,
    IPEndPoint host,
    StreamParameters requested,
    IFrameSink sink,
    IMonotonicClock clock,
    TimeSpan timeout
)
{
    private const int Hellos = 25;
    private const int SteadyFrom = 100;
    private const int SteadyTo = 1100;
    private const int EstimatorSamples = 64;
    private const int DefaultDeadlineMs = 33;
    private static readonly TimeSpan ReceiveSlice = TimeSpan.FromMilliseconds(20);

    private readonly SocketAddress _host = host.Serialize();
    private readonly Reassembler _reassembler = new(requested.Frames, requested.FrameBytes, sink);
    private readonly long[] _rejected = new long[(int)Rejection.AcceptMismatch + 1];
    private readonly byte[] _receiveBuffer = new byte[SkeletonLimits.MaxDatagram * 2];
    private readonly byte[] _replyBuffer = new byte[SkeletonLimits.HeaderBytes];
    private readonly ClockOffsetEstimator _estimator = new(EstimatorSamples);
    private uint _session;
    private volatile bool _stopReceiving;
    private volatile bool _started;
    private volatile bool _accepted;
    private int _busy;
    private long _lastHeard;
    private long _firstEndAt = -1;
    private uint _ringDrops;
    private uint _encodeFailures;
    private long _steadyAllocatedBytes = -1;
    private uint _publishedProbe;
    private uint _highestReply;
    private ulong _seenReplies;

    // Read after Run returns.
    public FrameTimeline Timeline { get; } = new(requested.Frames, DefaultDeadlineMs);

    public long? ReceiveSteadyAllocatedBytes => Volatile.Read(ref _steadyAllocatedBytes) is >= 0 and var bytes ? bytes : null;

    // The socket stays open: it belongs to the caller.
    public ClientResult Run(CancellationToken interrupt)
    {
        do
        {
            _session = BinaryPrimitives.ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
        } while (_session == 0);

        long frequency = clock.Frequency;
        long helloInterval = frequency / 5;
        long keepaliveInterval = frequency / 2;
        long probeInterval = frequency / 5;
        long byeWindow = frequency / 2;
        long stall = 3 * frequency;
        long start = clock.Now;
        long deadline = start + (long)(timeout.TotalSeconds * frequency);
        var control = new byte[SkeletonLimits.MaxDatagram];

        Send(control, SkeletonWriter.WriteHello(control, _session, requested));
        int hellos = 1;
        long nextHello = start + helloInterval;
        long nextKeepalive = long.MaxValue;
        long nextProbe = long.MaxValue;
        uint probes = 0;
        var receiver = new Thread(Receive) { IsBackground = true, Name = "doment-client-receive" };
        receiver.Start();

        bool noAnswer = false;
        while (true)
        {
            long now = clock.Now;
            if (interrupt.IsCancellationRequested || Volatile.Read(ref _busy) != 0 || now >= deadline)
            {
                break;
            }

            long endedAt = Volatile.Read(ref _firstEndAt);
            if (endedAt >= 0 && now >= endedAt + byeWindow)
            {
                break;
            }

            if (!_started)
            {
                // An End whose Accept was lost still ends the session: no Hello after it.
                if (endedAt < 0 && now >= nextHello)
                {
                    if (hellos == Hellos)
                    {
                        noAnswer = true;
                        break;
                    }

                    Send(control, SkeletonWriter.WriteHello(control, _session, requested));
                    hellos++;
                    nextHello += helloInterval;
                }
            }
            else
            {
                if (nextKeepalive == long.MaxValue)
                {
                    nextKeepalive = now;
                    nextProbe = now;
                }

                if (now >= nextKeepalive)
                {
                    Send(control, SkeletonWriter.WriteKeepalive(control, _session));
                    nextKeepalive += keepaliveInterval;
                }

                if (endedAt < 0 && now >= nextProbe)
                {
                    // Published before t1 is taken, so a reply that beats the send is still accepted.
                    Volatile.Write(ref _publishedProbe, ++probes);
                    ulong t1 = (ulong)Nanoseconds.FromTicks(clock.Now, frequency);
                    Send(control, SkeletonWriter.WriteProbe(control, _session, probes, t1));
                    nextProbe += probeInterval;
                }

                if (endedAt < 0 && now - Volatile.Read(ref _lastHeard) >= stall)
                {
                    break;
                }
            }

            clock.WaitUntil(Math.Min(now + frequency / 100, deadline), interrupt);
        }

        // The receiver stops first, so that an End it handles is either in the result or never seen.
        _stopReceiving = true;
        receiver.Join();
        bool ended = Volatile.Read(ref _firstEndAt) >= 0;
        if (_started && !ended && Volatile.Read(ref _busy) == 0)
        {
            Send(control, SkeletonWriter.WriteBye(control, _session));
        }

        return Result(noAnswer, ended);
    }

    private ClientResult Result(bool noAnswer, bool ended)
    {
        var rejected = new List<KeyValuePair<string, long>>();
        for (int i = 1; i < _rejected.Length; i++)
        {
            if (_rejected[i] > 0)
            {
                rejected.Add(new KeyValuePair<string, long>(((Rejection)i).Identifier(), _rejected[i]));
            }
        }

        BusyReason? busy = _busy == 0 ? null : (BusyReason)_busy;
        int exitCode =
            noAnswer ? 4
            : busy is not null ? 5
            : !ended ? 3
            : _reassembler.Corrupt > 0 ? 1
            : 0;
        return new ClientResult(
            _session,
            host.ToString(),
            requested.Frames,
            _accepted,
            _reassembler.Complete,
            _reassembler.Incomplete,
            _reassembler.Late,
            requested.Frames - _reassembler.Complete - _reassembler.Incomplete,
            _reassembler.Corrupt,
            _reassembler.OutOfOrder,
            _ringDrops,
            rejected,
            ended,
            exitCode,
            busy
        );
    }

    private void Send(byte[] buffer, int length) => socket.Send(buffer.AsSpan(0, length), _host);

    private void Receive()
    {
        var from = new SocketAddress(_host.Family);
        long completedAtSteadyFrom = 0;
        bool steadyFromTaken = false;
        while (!_stopReceiving)
        {
            if (!socket.TryReceive(_receiveBuffer, from, ReceiveSlice, out int length))
            {
                continue;
            }

            long now = clock.Now;
            if (!from.Equals(_host))
            {
                continue;
            }

            Rejection rejection = SkeletonParser.Parse(_receiveBuffer.AsSpan(0, length), out SkeletonMessage message);
            if (rejection != Rejection.None)
            {
                _rejected[(int)rejection]++;
                continue;
            }

            if (message.Session != _session)
            {
                continue;
            }

            switch (message.Type)
            {
                case MessageType.Accept:
                    Heard(now);
                    if (message.Parameters != requested)
                    {
                        _rejected[(int)Rejection.AcceptMismatch]++;
                        break;
                    }

                    _accepted = true;
                    _started = true;
                    break;

                case MessageType.Busy:
                    Heard(now);
                    if (!_started)
                    {
                        Interlocked.CompareExchange(ref _busy, (int)message.Busy, 0);
                    }

                    break;

                case MessageType.Fragment:
                    Heard(now);
                    _started = true;
                    long before = _reassembler.Complete;
                    rejection = _reassembler.Offer(message);
                    if (rejection != Rejection.None)
                    {
                        _rejected[(int)rejection]++;
                        break;
                    }

                    long complete = _reassembler.Complete;
                    if (complete > before)
                    {
                        long receivedNs = Nanoseconds.FromTicks(now, clock.Frequency);
                        Timeline.Completed(
                            message.FrameNumber,
                            receivedNs,
                            _estimator.TryEstimate(receivedNs, out OffsetEstimate estimate) ? estimate : null
                        );
                    }

                    if (!steadyFromTaken && complete >= SteadyFrom)
                    {
                        steadyFromTaken = true;
                        completedAtSteadyFrom = GC.GetAllocatedBytesForCurrentThread();
                    }
                    else if (steadyFromTaken && complete >= SteadyTo && ReceiveSteadyAllocatedBytes is null)
                    {
                        Volatile.Write(ref _steadyAllocatedBytes, GC.GetAllocatedBytesForCurrentThread() - completedAtSteadyFrom);
                    }

                    break;

                case MessageType.Timing:
                    Heard(now);
                    if (message.FrameNumber >= requested.Frames)
                    {
                        _rejected[(int)Rejection.FrameNumber]++;
                        break;
                    }

                    Timeline.HostInstants(
                        message.FrameNumber,
                        (long)message.CaptureNs,
                        (long)message.EncodedNs,
                        (long)message.SentNs
                    );
                    break;

                case MessageType.ProbeReply:
                    Heard(now);
                    if (FirstReply(message.ProbeSequence))
                    {
                        _estimator.Add(
                            (long)message.T1,
                            (long)message.T2,
                            (long)message.T3,
                            Nanoseconds.FromTicks(now, clock.Frequency)
                        );
                    }

                    break;

                case MessageType.End:
                    Heard(now);
                    End(now, message.RingDrops, message.EncodeFailures);
                    break;

                default:
                    break;
            }
        }
    }

    // The first End closes the stream and is answered with Bye; each further End within 500 ms gets a Bye too.
    private void End(long now, uint ringDrops, uint encodeFailures)
    {
        long first = Volatile.Read(ref _firstEndAt);
        if (first < 0)
        {
            _ringDrops = ringDrops;
            _encodeFailures = encodeFailures;
            _reassembler.End();
            Volatile.Write(ref _firstEndAt, now);
        }
        else if (now >= first + clock.Frequency / 2)
        {
            return;
        }

        int n = SkeletonWriter.WriteBye(_replyBuffer, _session);
        socket.Send(_replyBuffer.AsSpan(0, n), _host);
    }

    private void Heard(long now) => Volatile.Write(ref _lastHeard, now);

    // A sliding window over the last 64 sequences: a reply older than that is too old for the estimate anyway.
    private bool FirstReply(uint sequence)
    {
        if (sequence == 0 || sequence > Volatile.Read(ref _publishedProbe))
        {
            return false;
        }

        if (sequence > _highestReply)
        {
            uint shift = sequence - _highestReply;
            _seenReplies = shift >= 64 ? 1UL : (_seenReplies << (int)shift) | 1UL;
            _highestReply = sequence;
            return true;
        }

        uint age = _highestReply - sequence;
        if (age >= 64 || (_seenReplies & (1UL << (int)age)) != 0)
        {
            return false;
        }

        _seenReplies |= 1UL << (int)age;
        return true;
    }
}
