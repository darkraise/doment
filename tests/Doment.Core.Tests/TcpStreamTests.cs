using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Doment.Core.Transport;
using Doment.Protocol.Media;

namespace Doment.Core.Tests;

// Loopback sockets; the waits are timed, so the class runs alone.
[Collection(TimedGroup.Name)]
public sealed class TcpStreamTests
{
    private const int PrefixBytes = 2;
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(5);
    private static readonly StreamParameters Granted = new(600, 120, 256, 256, 20000, 20000);

    [Fact]
    public void RecordsCrossWhole()
    {
        using TcpStreamListener listener = Listen();
        using TcpStreamConnection sender = Connect(listener);
        using IStreamConnection receiver = Accept(listener);
        const int PerThread = 5000;
        var failures = new string?[2];
        var threads = new Thread[2];
        for (int t = 0; t < threads.Length; t++)
        {
            int id = t;
            threads[t] = new Thread(() =>
            {
                var random = new Random(100 + id);
                var record = new byte[MediaLimits.MaxDatagram];
                var deadline = Stopwatch.StartNew();
                for (int i = 0; i < PerThread && failures[id] is null; i++)
                {
                    int length = Fill(random, id, record);
                    StreamSend sent;
                    while ((sent = sender.Send(record.AsSpan(0, length), reserved: false)) == StreamSend.Full)
                    {
                        if (deadline.Elapsed > TimeSpan.FromSeconds(60))
                        {
                            failures[id] = $"record {i} stayed Full";
                            break;
                        }
                        Thread.Yield();
                    }
                    if (sent == StreamSend.Closed)
                    {
                        failures[id] = $"record {i} was refused: Closed";
                    }
                }
            });
        }
        foreach (Thread thread in threads)
        {
            thread.Start();
        }

        Random[] expected = [new Random(100), new Random(101)];
        int[] received = new int[2];
        var want = new byte[MediaLimits.MaxDatagram];
        var got = new byte[MediaLimits.MaxDatagram];
        var watch = Stopwatch.StartNew();
        while (received[0] + received[1] < 2 * PerThread)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"received {received[0]} and {received[1]} records");
            StreamReceive status = receiver.TryReceive(got, out int length);
            if (status == StreamReceive.None)
            {
                Thread.Yield();
                continue;
            }
            Assert.Equal(StreamReceive.Record, status);
            int id = got[0] >> 7;
            int wanted = Fill(expected[id], id, want);
            Assert.True(
                want.AsSpan(0, wanted).SequenceEqual(got.AsSpan(0, length)),
                $"thread {id} record {received[id]}: {length} bytes for {wanted}, or other bytes"
            );
            received[id]++;
        }
        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Assert.Equal([null, null], failures);
        Assert.Equal([PerThread, PerThread], received);
        Assert.Equal(StreamReceive.None, receiver.TryReceive(got, out _));
    }

    [Fact]
    public void BufferBound()
    {
        using TcpStreamListener listener = Listen();
        using TcpStreamConnection sender = Connect(listener);
        using IStreamConnection idle = Accept(listener);
        var record = new byte[MediaLimits.MaxDatagram];
        int whole = PrefixBytes + record.Length;

        // Before a stream is granted the buffer holds the reserved room twice.
        int bound = 2 * StreamTransport.ReservedBytes;
        FillUntilFull(sender, record, reserved: false, bound - StreamTransport.ReservedBytes);

        bound = StreamTransport.StreamBufferBytes(Granted);
        sender.SetBufferBytes(bound);
        int unreserved = FillUntilFull(sender, record, reserved: false, bound - StreamTransport.ReservedBytes);
        Assert.Equal(StreamSend.Queued, sender.Send(record, reserved: true));
        Assert.Equal(unreserved + whole, sender.QueuedBytes);
        Assert.Equal(StreamSend.Full, sender.Send(record, reserved: false));
        FillUntilFull(sender, record, reserved: true, bound);

        Assert.InRange(SocketOf(sender).SendBufferSize, 1, 2 * 64 * 1024);
        Assert.True(SocketOf(sender).NoDelay);
        Assert.False(SocketOf(sender).Blocking);
    }

    [Fact]
    public void LowestGrantBoundsTheBufferBelowItsStart()
    {
        using TcpStreamListener listener = Listen();
        using TcpStreamConnection sender = Connect(listener);
        using IStreamConnection idle = Accept(listener);
        var record = new byte[MediaLimits.MaxDatagram];
        int bound = StreamTransport.StreamBufferBytes(Granted with { BitrateKbps = 500, MaxBitrateKbps = 500 });
        Assert.InRange(bound, StreamTransport.MinimumBufferBytes, StreamTransport.InitialBufferBytes - 1);
        Assert.Equal(16 * 1024 + PrefixBytes + 1200, StreamTransport.MinimumBufferBytes);

        sender.SetBufferBytes(bound);

        int unreserved = FillUntilFull(sender, record, reserved: false, bound - StreamTransport.ReservedBytes);
        Assert.Equal(StreamSend.Queued, sender.Send(record, reserved: true));
        Assert.Equal(unreserved + PrefixBytes + record.Length, sender.QueuedBytes);
        FillUntilFull(sender, record, reserved: true, bound);
        sender.SetBufferBytes(StreamTransport.MinimumBufferBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => sender.SetBufferBytes(StreamTransport.MinimumBufferBytes - 1));
    }

    [Fact]
    public void BufferSizeFollowsTheGrant()
    {
        // 20,000 kbit/s at 120 fps: a key frame's budget is 83,333 sealed bytes, one frame interval 20,834 bytes.
        FramePlan key = Packetiser.Plan(Packetiser.MaxFrameBytes(2_500_000, 120, 0, false, keyFrame: true), 0, false);
        Assert.Equal(
            key.SealedBytes + key.Packets * PrefixBytes + 20_834 + StreamTransport.ReservedBytes,
            StreamTransport.StreamBufferBytes(Granted)
        );
        Assert.Equal(16 * 1024, StreamTransport.ReservedBytes);
        Assert.InRange(key.SealedBytes, 83_333 - key.Packets, 83_333);
        Assert.Throws<ArgumentException>(() => StreamTransport.StreamBufferBytes(Granted with { MaxBitrateKbps = 100_001 }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1201)]
    public void BadPrefixCloses(int prefix)
    {
        using TcpStreamListener listener = Listen();
        using Socket raw = RawConnect(listener);
        using IStreamConnection connection = Accept(listener);
        var record = new byte[MediaLimits.MaxDatagram];
        var bytes = new byte[PrefixBytes + 8];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)prefix);

        raw.Send(bytes);

        Assert.Equal(StreamReceive.Closed, ReceiveNext(connection, record, out _));
        Assert.Equal(StreamReceive.Closed, connection.TryReceive(record, out _));
        Assert.Equal(StreamSend.Closed, connection.Send(record, reserved: true));
        Assert.True(PeerSeesTheEnd(raw));
    }

    [Fact]
    public void GoodPrefixesArriveAndPeerCloseEndsTheConnection()
    {
        using TcpStreamListener listener = Listen();
        using Socket raw = RawConnect(listener);
        using IStreamConnection connection = Accept(listener);
        var record = new byte[MediaLimits.MaxDatagram];
        byte[] smallest = [0, 1, 0xA5];
        var largest = new byte[PrefixBytes + MediaLimits.MaxDatagram];
        BinaryPrimitives.WriteUInt16BigEndian(largest, MediaLimits.MaxDatagram);
        largest.AsSpan(PrefixBytes).Fill(0x5A);

        raw.Send(smallest);
        raw.Send(largest.AsSpan(0, 1));
        Assert.Equal(StreamReceive.Record, ReceiveNext(connection, record, out int length));
        Assert.Equal([0xA5], record[..length]);
        Assert.Equal(StreamReceive.None, connection.TryReceive(record, out _));

        raw.Send(largest.AsSpan(1));
        Assert.Equal(StreamReceive.Record, ReceiveNext(connection, record, out length));
        Assert.Equal(largest[PrefixBytes..], record[..length]);
        Assert.Equal(raw.LocalEndPoint!.Serialize(), connection.Peer);

        raw.Send(largest.AsSpan(0, 100));
        raw.Shutdown(SocketShutdown.Send);
        Assert.Equal(StreamReceive.Closed, ReceiveNext(connection, record, out _));
        Assert.Equal(StreamSend.Closed, connection.Send(record, reserved: true));
    }

    [Fact]
    public void ConnectFailsQuietly()
    {
        IPEndPoint closed;
        using (TcpStreamListener listener = Listen())
        {
            closed = Endpoint(listener);
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using TcpStreamListener open = Listen();

        Assert.Null(TcpStreamConnection.Connect(closed, Generous, CancellationToken.None));
        Assert.Null(TcpStreamConnection.Connect(Endpoint(open), Generous, cancelled.Token));
        Assert.False(open.TryAccept(out IStreamConnection? none));
        Assert.Null(none);
    }

    [Fact]
    public void ReadinessFlushesQueuedBytes()
    {
        using var udp = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        using TcpStreamListener listener = Listen();
        using TcpStreamConnection sender = Connect(listener);
        using IStreamConnection receiver = Accept(listener);
        IStreamConnection[] connections = [sender];
        var readiness = new SocketReadiness(udp, null, () => connections);
        var record = new byte[MediaLimits.MaxDatagram];
        int queued = FillUntilFull(sender, record, reserved: true, 2 * StreamTransport.ReservedBytes);
        Assert.True(queued > 0);

        var watch = Stopwatch.StartNew();
        while (sender.QueuedBytes > 0)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"{sender.QueuedBytes} bytes stay queued");
            while (receiver.TryReceive(record, out _) == StreamReceive.Record) { }
            Assert.False(readiness.Wait(TimeSpan.FromMilliseconds(5), CancellationToken.None));
        }
    }

    [Fact]
    public void MarksAndWaits()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the marking is read back on Linux");
        using var udp = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        using var peer = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        using TcpStreamListener listener = Listen();
        var connections = new List<IStreamConnection>();
        var readiness = new SocketReadiness(udp, listener, () => connections);
        var buffer = new byte[1500];
        var from = new SocketAddress(AddressFamily.InterNetwork);

        Assert.Equal(TrafficClassStatus.Marked, listener.SetTrafficClass(34));
        Assert.Equal(0x88, TypeOfService(SocketOf(listener)));

        var watch = Stopwatch.StartNew();
        Assert.False(readiness.Wait(TimeSpan.FromMilliseconds(100), CancellationToken.None));
        Assert.InRange(watch.ElapsedMilliseconds, 100, 600);

        double datagramMs = WokenAfter(readiness, () => peer.Send(new byte[100], udp.LocalAddress));
        Assert.True(udp.TryReceive(buffer, from, TimeSpan.Zero, out _));

        using var raw = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        double acceptMs = WokenAfter(readiness, () => raw.Connect(Endpoint(listener)));
        Assert.True(listener.TryAccept(out IStreamConnection? accepted));
        using IStreamConnection connection = accepted!;
        connections.Add(connection);
        Assert.Equal(TrafficClassStatus.Marked, connection.SetTrafficClass(34));
        Assert.Equal(TrafficClassStatus.Marked, connection.SetTrafficClass(34));
        Assert.Equal(0x88, TypeOfService(SocketOf(connection)));

        double recordMs = WokenAfter(readiness, () => raw.Send([0, 3, 1, 2, 3]));
        Assert.Equal(StreamReceive.Record, connection.TryReceive(buffer, out int length));
        Assert.Equal([1, 2, 3], buffer[..length]);

        Assert.False(readiness.Wait(TimeSpan.FromMilliseconds(20), CancellationToken.None));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        watch.Restart();
        Assert.False(readiness.Wait(Generous, stop.Token));
        Assert.True(watch.ElapsedMilliseconds < 1000, $"a cancelled wait took {watch.ElapsedMilliseconds} ms");

        for (int i = 0; i < 100; i++)
        {
            readiness.Wait(TimeSpan.Zero, CancellationToken.None);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            readiness.Wait(TimeSpan.Zero, CancellationToken.None);
        }
        long idle = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            readiness.Wait(TimeSpan.FromMilliseconds(1), CancellationToken.None);
        }
        long blocking = GC.GetAllocatedBytesForCurrentThread() - before;

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"woken {datagramMs:F2} ms after a datagram, {acceptMs:F2} ms after a connection, {recordMs:F2} ms after a record; "
                + $"1,000 waits over 3 sockets allocate {idle} bytes with no timeout and {blocking} bytes with 1 ms"
        );
        Assert.True(datagramMs <= 5, $"woken {datagramMs:F2} ms after a datagram");
        Assert.True(acceptMs <= 5, $"woken {acceptMs:F2} ms after a connection");
        Assert.True(recordMs <= 5, $"woken {recordMs:F2} ms after a record");
    }

    [Fact]
    public void FailingAcceptsRest()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux fails every accept of a shut down listening socket");
        using var udp = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        using var peer = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        using TcpStreamListener listener = Listen();
        var readiness = new SocketReadiness(udp, listener, () => []);
        Assert.False(listener.TryAccept(out _));
        Assert.Equal(SocketError.Success, listener.TakeFailure());
        SocketOf(listener).Shutdown(SocketShutdown.Both);

        int wakes = 0;
        int failures = 0;
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(1))
        {
            wakes += readiness.Wait(TimeSpan.FromMilliseconds(100), CancellationToken.None) ? 1 : 0;
            failures += AcceptFails() ? 1 : 0;
        }
        Assert.InRange(wakes, 1, 20);
        Assert.InRange(failures, 1, 20);

        // A rest that held up the thread would delay every datagram sent as it begins; a late wake delays one.
        int prompt = 0;
        var from = new SocketAddress(AddressFamily.InterNetwork);
        for (int i = 0; i < 10; i++)
        {
            watch.Restart();
            while (!AcceptFails())
            {
                Assert.True(watch.Elapsed < Generous, "no accept failed");
                readiness.Wait(TimeSpan.FromMilliseconds(100), CancellationToken.None);
            }

            watch.Restart();
            peer.Send(new byte[100], udp.LocalAddress);
            while (!udp.TryReceive(new byte[1500], from, TimeSpan.Zero, out _))
            {
                Assert.True(watch.Elapsed < Generous, "the datagram did not arrive");
                readiness.Wait(Generous, CancellationToken.None);
                AcceptFails();
            }
            prompt += watch.ElapsedMilliseconds < 20 ? 1 : 0;
        }
        Assert.True(prompt > 0, "every datagram waited 20 ms or more");

        bool AcceptFails()
        {
            Assert.False(listener.TryAccept(out _));
            SocketError failure = listener.TakeFailure();
            Assert.True(failure is SocketError.Success or SocketError.InvalidArgument, $"accept failed {failure}");
            return failure != SocketError.Success;
        }
    }

    [Fact]
    public void ClosedSocketsEndTheWait()
    {
        var udp = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        using TcpStreamListener listener = Listen();
        using TcpStreamConnection client = Connect(listener);
        using IStreamConnection accepted = Accept(listener);
        IStreamConnection[] connections = [accepted];
        var readiness = new SocketReadiness(udp, listener, () => connections);
        Assert.False(readiness.Wait(TimeSpan.FromMilliseconds(20), CancellationToken.None));

        accepted.Dispose();
        var watch = Stopwatch.StartNew();
        Assert.True(readiness.Wait(Generous, CancellationToken.None));
        Assert.Equal(StreamReceive.Closed, accepted.TryReceive(new byte[MediaLimits.MaxDatagram], out _));

        connections = [];
        listener.Dispose();
        Assert.False(readiness.Wait(TimeSpan.FromMilliseconds(20), CancellationToken.None));

        var closer = new Thread(() =>
        {
            Thread.Sleep(20);
            udp.Dispose();
        });
        closer.Start();
        Assert.False(readiness.Wait(Generous, CancellationToken.None));
        closer.Join();
        Assert.False(readiness.Wait(Generous, CancellationToken.None));
        Assert.True(watch.ElapsedMilliseconds < 2000, $"the waits took {watch.ElapsedMilliseconds} ms");
    }

    // Milliseconds from the action's end, on another thread 50 ms into the wait, to the wait's return.
    private static double WokenAfter(SocketReadiness readiness, Action action)
    {
        long done = 0;
        var thread = new Thread(() =>
        {
            Thread.Sleep(50);
            action();
            Volatile.Write(ref done, Stopwatch.GetTimestamp());
        });
        thread.Start();
        bool woken = readiness.Wait(Generous, CancellationToken.None);
        long returned = Stopwatch.GetTimestamp();
        thread.Join();

        Assert.True(woken);
        return Math.Max(0, returned - Volatile.Read(ref done)) * 1000.0 / Stopwatch.Frequency;
    }

    // The first byte's top bit names the sending thread; the rest is the thread's own random sequence.
    private static int Fill(Random random, int id, byte[] record)
    {
        int length = random.Next(1, MediaLimits.MaxDatagram + 1);
        random.NextBytes(record.AsSpan(0, length));
        record[0] = (byte)((record[0] & 0x7F) | (id << 7));
        return length;
    }

    // Sends until Full with the peer not reading, and returns the bytes then queued: the most the limit lets in.
    private static int FillUntilFull(TcpStreamConnection sender, byte[] record, bool reserved, int limit)
    {
        int whole = PrefixBytes + record.Length;
        for (int i = 0; i < 100_000; i++)
        {
            int before = sender.QueuedBytes;
            StreamSend sent = sender.Send(record, reserved);
            if (sent == StreamSend.Full)
            {
                Assert.InRange(sender.QueuedBytes, limit - whole + 1, limit);
                return sender.QueuedBytes;
            }
            Assert.Equal(StreamSend.Queued, sent);
            Assert.InRange(sender.QueuedBytes, 0, Math.Min(limit, before + whole));
        }
        Assert.Fail("the connection never reported Full");
        return 0;
    }

    private static StreamReceive ReceiveNext(IStreamConnection connection, byte[] record, out int length)
    {
        var watch = Stopwatch.StartNew();
        StreamReceive status;
        while ((status = connection.TryReceive(record, out length)) == StreamReceive.None && watch.Elapsed < Generous)
        {
            Thread.Sleep(1);
        }
        return status;
    }

    private static bool PeerSeesTheEnd(Socket raw)
    {
        raw.ReceiveTimeout = (int)Generous.TotalMilliseconds;
        try
        {
            return raw.Receive(new byte[16]) == 0;
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
        {
            return true;
        }
    }

    private static TcpStreamListener Listen() => TcpStreamListener.Open(new IPEndPoint(IPAddress.Loopback, 0));

    private static IPEndPoint Endpoint(TcpStreamListener listener) =>
        (IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(listener.LocalAddress);

    private static TcpStreamConnection Connect(TcpStreamListener listener)
    {
        TcpStreamConnection? connection = TcpStreamConnection.Connect(Endpoint(listener), Generous, CancellationToken.None);
        Assert.NotNull(connection);
        return connection;
    }

    private static Socket RawConnect(TcpStreamListener listener)
    {
        var raw = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        raw.Connect(Endpoint(listener));
        return raw;
    }

    private static IStreamConnection Accept(TcpStreamListener listener)
    {
        var watch = Stopwatch.StartNew();
        IStreamConnection? connection;
        while (!listener.TryAccept(out connection))
        {
            Assert.True(watch.Elapsed < Generous, "no connection to accept");
            Thread.Sleep(1);
        }
        Assert.NotNull(connection);
        return connection;
    }

    // The socket as the operating system holds it: the classes expose none.
    private static Socket SocketOf(object transport)
    {
        FieldInfo field = transport.GetType().GetField("_socket", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Socket)field.GetValue(transport)!;
    }

    private static int TypeOfService(Socket socket) =>
        (int)socket.GetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService)!;
}
