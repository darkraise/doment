using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Control;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Host.Tests;

[Collection(HostGroup.Name)]
public sealed class StreamEndpointTests
{
    private const int StartsAtOnce = 64;
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(20);
    private static readonly StreamParameters Stream = new(120, 60, 64, 64, 8000, 8000);
    private static readonly StreamParameters Short = new(30, 60, 64, 64, 8000, 8000);

    [Fact]
    public void StreamsOverTcp()
    {
        using var rig = new Rig();
        SecureRawClient client = rig.Tcp(0);
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));
        string id = client.ConnectionId.ToString("x8", CultureInfo.InvariantCulture);
        rig.Host.Log.WaitLine(l => l.StartsWith($"connection {id} open ", StringComparison.Ordinal), Generous);

        // The ClientHello keeps its padding over TCP, and the host answers it with HostHello, never Retry.
        Assert.Equal(MediaLimits.MaxDatagram, client.ClientHello!.Length);
        Assert.Equal(SecureRejection.None, SecureParser.Parse(Assert.Single(client.Received), out SecureMessage first));
        Assert.Equal(SecureType.HostHello, first.Type);

        // Each accepted connection is marked like the listener.
        Assert.Equal(34, Assert.Single(rig.Accepted).Dscp);

        var viewer = new MediaEndpointTests.Viewer(client, Stream);
        viewer.Request(Stream);
        viewer.Probe(7, 1000);
        Assert.True(viewer.Run(() => viewer.End is not null, Generous), "no StreamEnd arrived");

        Assert.Equal(Stream, Assert.Single(viewer.Records, r => r.Kind == RecordKind.StreamAccept).Parameters);
        Assert.Equal(Enumerable.Range(0, 120).Select(i => (uint)i), viewer.Frames);
        Assert.Equal(0, viewer.Unverified);
        Assert.Equal(0, viewer.ParityShards);
        Assert.Equal(
            new MediaEndpointTests.Got(RecordKind.StreamEnd, default, default, 120, 0, 0, 0, EndReason.Done),
            viewer.End
        );
        Assert.Equal(7u, Assert.Single(viewer.ProbeReplies).Sequence);

        client.SendRecord(RecordKind.Bye, default);
        Assert.True(viewer.Run(() => client.Control.AllAcknowledged, Generous), "the Bye was not acknowledged");
        TimedLine close = rig.Host.Log.WaitLine(l => l.StartsWith($"connection {id} close ", StringComparison.Ordinal), Generous);
        Assert.EndsWith(" end bye", close.Text, StringComparison.Ordinal);
        Assert.Contains(
            $"session {id} close peer {Rig.Client(0)} frames 120 ringDrops 0 encodeFailed 0 recreated 0 rejected 0 end bye worker done",
            rig.Host.Log.Texts()
        );

        // The host closes the TCP connection once what it queued has left.
        Assert.True(Wait(() => rig.Socket(0).Closed, Generous), "the host did not close the TCP connection");
        Assert.Empty(rig.Host.Endpoint.StreamConnections);
    }

    [Fact]
    public void KeepsAConnectionToItsCarrier()
    {
        using var rig = new Rig(clients: 2);
        SecureRawClient tcp = rig.Tcp(0);
        Assert.Equal(HostHelloResult.Accepted, tcp.Handshake(Generous));
        SecureRawClient udp = rig.Udp(1);
        Assert.Equal(HostHelloResult.Accepted, udp.Handshake(Generous));
        byte[] buffer = new byte[MediaLimits.MaxPlaintext];
        int keepalive = MediaWriter.WriteKeepalive(buffer);

        // A record of the TCP connection arriving as a datagram from the same address, and a record of the UDP
        // connection arriving on a TCP connection from the same address.
        using (IDatagramSocket datagrams = rig.Datagrams.Open(Rig.Client(0)))
        {
            datagrams.Send(tcp.Seal(buffer.AsSpan(0, keepalive)), Rig.HostAddress.Serialize());
        }

        rig.Open(Rig.Client(1)).Send(udp.Seal(buffer.AsSpan(0, keepalive)), reserved: true);

        // Wire format 0 does not run over TCP: its Hello starts no session.
        // Magic, version 0, type 1 (Hello), session 1, then frames 10, 30 fps, 64 x 64.
        tcp.Send([0x44, 0x4D, 0, 1, 0, 0, 0, 1, 0, 0, 0, 10, 0, 30, 0, 64, 0, 64]);

        // The reply to a Probe sent once all three have arrived shows the host has read them.
        Thread.Sleep(50);
        var viewer = new MediaEndpointTests.Viewer(tcp, Short);
        viewer.Probe(3, 0);
        Assert.True(viewer.Run(() => viewer.ProbeReplies.Count == 1, Generous), "no ProbeReply arrived");
        Assert.True(rig.Host.Stop(Generous));

        List<string> log = rig.Host.Log.Texts();
        Assert.DoesNotContain(log, l => l.StartsWith("session ", StringComparison.Ordinal));
        Assert.Contains("rejected version 1", log);
        foreach (SecureRawClient client in new[] { tcp, udp })
        {
            string close = Assert.Single(
                log,
                l => l.StartsWith($"connection {client.ConnectionId:x8} close ", StringComparison.Ordinal)
            );
            Assert.EndsWith(" failedOpen 0 replayed 0 wrongPeer 1 denied 0 end stopped", close, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void HandshakeStarts()
    {
        // One connection starts one handshake: after a ClientFinish that does not open, another ClientHello gets nothing.
        using (var one = new Rig(clock: new ManualClock()))
        {
            SecureRawClient client = one.Tcp(0);
            byte[] first = client.SendClientHello();
            Assert.True(client.TryReceiveRaw(Generous, out byte[]? hostHello));
            one.Socket(0).Corrupt = true;
            Assert.Equal(HostHelloResult.Accepted, client.Finish(hostHello!));
            one.Socket(0).Corrupt = false;
            one.Host.Log.WaitLine(l => l.StartsWith("handshake failed ", StringComparison.Ordinal), Generous);
            SecureRawClient again = one.Again(0);
            Assert.NotEqual(first, again.SendClientHello());
            Assert.False(again.TryReceiveRaw(TimeSpan.FromMilliseconds(300), out _));

            Assert.True(one.Host.Stop(Generous));
            Assert.Contains(one.Host.Log.Texts(), l => l.EndsWith(" handshakesDropped 1", StringComparison.Ordinal));
            Assert.DoesNotContain(one.Host.Log.Texts(), l => l.Contains(" open peer ", StringComparison.Ordinal));
        }

        // 64 starts with the clock held, each on a connection from an address of its own.
        var clock = new ManualClock();
        using var rig = new Rig(clock: clock);
        var sockets = new StreamSocket[StartsAtOnce];
        for (int i = 0; i < StartsAtOnce; i++)
        {
            SecureRawClient started = rig.Tcp(new IPEndPoint(new IPAddress([10, 1, 0, (byte)(i + 1)]), 2000), out sockets[i]);
            started.SendClientHello();
            Assert.True(started.TryReceiveRaw(Generous, out _), $"start {i} got no HostHello");
        }

        // A closed connection leaves room for a 65th, which stays open but finds no start left; UDP has its own.
        sockets[0].Dispose();
        Assert.True(Wait(() => rig.Host.Endpoint.StreamConnections.Count == StartsAtOnce - 1, Generous));
        SecureRawClient late = rig.Tcp(new IPEndPoint(IPAddress.Parse("10.1.1.1"), 2000), out StreamSocket lateSocket);
        byte[] hello = late.SendClientHello();
        Assert.False(late.TryReceiveRaw(TimeSpan.FromMilliseconds(300), out _));
        Assert.False(lateSocket.Closed);
        SecureRawClient udp = rig.Udp(0);
        udp.SendClientHello();
        Assert.True(udp.TryReceiveRaw(Generous, out _), "UDP got no start while TCP had none left");

        // The drop used up nothing of the connection: the same ClientHello starts its handshake after the refill.
        clock.WaitUntil(clock.Now + clock.Frequency / 50, CancellationToken.None);
        late.SendRaw(hello);
        Assert.True(late.TryReceiveRaw(Generous, out _), "no start after the refill");

        Assert.True(rig.Host.Stop(Generous));
        Assert.Contains(rig.Host.Log.Texts(), l => l.EndsWith(" handshakesDropped 1", StringComparison.Ordinal));
    }

    [Fact]
    public void PeerCloseEndsTheConnection()
    {
        using var rig = new Rig();
        SecureRawClient client = rig.Tcp(0);
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));
        string id = client.ConnectionId.ToString("x8", CultureInfo.InvariantCulture);
        rig.Host.Log.WaitLine(l => l.StartsWith($"connection {id} open ", StringComparison.Ordinal), Generous);

        rig.Socket(0).Dispose();

        TimedLine close = rig.Host.Log.WaitLine(l => l.StartsWith($"connection {id} close ", StringComparison.Ordinal), Generous);
        Assert.EndsWith(" end client-lost", close.Text, StringComparison.Ordinal);
        Assert.True(Wait(() => rig.Host.Endpoint.StreamConnections.Count == 0, Generous), "the connection was kept");
    }

    // Closing an unfinished connection does not free its slot: a source that connects, sends a ClientHello and closes
    // would otherwise take every handshake start.
    [Fact]
    public void ClosedUnfinishedConnectionsKeepTheirSlot()
    {
        var clock = new ManualClock();
        using var rig = new Rig(clock: clock);
        IPAddress address = IPAddress.Parse("10.0.9.9");
        var opened = new IStreamConnection[4];
        for (int i = 0; i < opened.Length; i++)
        {
            opened[i] = rig.Open(new IPEndPoint(address, 1000 + i));
        }

        Assert.True(Wait(() => rig.Host.Endpoint.StreamConnections.Count == 4, Generous), "four connections were not accepted");
        foreach (IStreamConnection connection in opened)
        {
            connection.Dispose();
        }

        Assert.True(Wait(() => rig.Host.Endpoint.StreamConnections.Count == 0, Generous), "a closed connection was kept");

        IStreamConnection fifth = rig.Open(new IPEndPoint(address, 2000));
        Assert.True(Wait(() => IsClosed(fifth), Generous), "a fifth connection inside 5 s of the accepts stayed open");

        // Another address is not held back, and the first one's slots come free 5 s after the accepts.
        IStreamConnection other = rig.Open(new IPEndPoint(IPAddress.Parse("10.0.9.10"), 2000));
        Assert.True(Wait(() => rig.Host.Endpoint.StreamConnections.Count == 1, Generous), "another address was held back");
        Assert.False(IsClosed(other));
        clock.WaitUntil(clock.Now + 5 * clock.Frequency, CancellationToken.None);
        IStreamConnection later = rig.Open(new IPEndPoint(address, 3000));
        Assert.True(Wait(() => IsClosed(other), Generous), "an unfinished connection stayed open 5 s after accept");
        Assert.True(Wait(() => rig.Host.Endpoint.StreamConnections.Count == 1, Generous), "the slot was not freed");
        Assert.False(IsClosed(later));
    }

    [Fact]
    public void PendingLimits()
    {
        var clock = new ManualClock();
        using (var rig = new Rig(clock: clock))
        {
            // Four unfinished connections from one address; the fifth is closed at accept.
            var sameAddress = new IStreamConnection[5];
            for (int i = 0; i < sameAddress.Length; i++)
            {
                sameAddress[i] = rig.Open(new IPEndPoint(IPAddress.Parse("10.0.9.9"), 1000 + i));
            }

            Assert.True(Wait(() => IsClosed(sameAddress[4]), Generous), "the fifth connection from one address stayed open");
            Assert.All(sameAddress.Take(4), c => Assert.False(IsClosed(c)));

            // 64 in all: 60 more from distinct addresses fit, the next does not.
            var distinct = new IStreamConnection[61];
            for (int i = 0; i < distinct.Length; i++)
            {
                distinct[i] = rig.Open(new IPEndPoint(new IPAddress([10, 1, (byte)(i / 200), (byte)(i % 200 + 1)]), 2000));
            }

            Assert.True(Wait(() => IsClosed(distinct[60]), Generous), "the 65th unfinished connection stayed open");
            Assert.All(distinct.Take(60), c => Assert.False(IsClosed(c)));

            // UDP's pending handshakes are counted apart: a UDP client completes while the TCP limit is reached.
            SecureRawClient udp = rig.Udp(0);
            Assert.Equal(HostHelloResult.Accepted, udp.Handshake(Generous));
            rig.Host.Log.WaitLine(
                l => l.StartsWith($"connection {udp.ConnectionId:x8} open ", StringComparison.Ordinal),
                Generous
            );

            // Still open just before 5 s after accept; each closed connection below shows one more pass of the loop.
            clock.WaitUntil(clock.Now + 49 * clock.Frequency / 10, CancellationToken.None);
            for (int i = 0; i < 2; i++)
            {
                IStreamConnection over = rig.Open(new IPEndPoint(IPAddress.Parse("10.0.9.9"), 3000 + i));
                Assert.True(Wait(() => IsClosed(over), Generous), "a connection over the limit stayed open");
            }

            Assert.All(sameAddress.Take(4), c => Assert.False(IsClosed(c)));
            Assert.All(distinct.Take(60), c => Assert.False(IsClosed(c)));

            clock.WaitUntil(clock.Now + clock.Frequency / 10, CancellationToken.None);
            Assert.True(
                Wait(() => sameAddress.Take(4).All(IsClosed) && distinct.Take(60).All(IsClosed), Generous),
                "an unfinished connection stayed open 5 s after accept"
            );
            Assert.True(Wait(() => rig.Host.Endpoint.StreamConnections.Count == 0, Generous));

            // The room is free again.
            IStreamConnection again = rig.Open(new IPEndPoint(IPAddress.Parse("10.0.9.9"), 4000));
            Assert.False(Wait(() => IsClosed(again), TimeSpan.FromMilliseconds(300)));
        }

        // A length prefix of 0 closes the connection: over real sockets, where a client can write one.
        using var hostKey = EcdsaDeviceKey.Generate();
        var udpSocket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        var listener = TcpStreamListener.Open(new IPEndPoint(IPAddress.Loopback, 0));
        MediaHost? host = null;
        var readiness = new SocketReadiness(udpSocket, listener, () => Volatile.Read(ref host)?.Endpoint.StreamConnections ?? []);
        using var real = new MediaHost(
            udpSocket,
            new HostSecurity(hostKey, DeviceName.FromText("host"), new SimulatedPairedDevices(), null),
            SystemClock.Instance,
            null,
            listener,
            readiness
        );
        Volatile.Write(ref host, real);
        var address = (IPEndPoint)new IPEndPoint(IPAddress.Loopback, 0).Create(listener.LocalAddress);
        using var quiet = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var malformed = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        quiet.Connect(address);
        malformed.Connect(address);
        malformed.Send([0, 0]);
        malformed.ReceiveTimeout = (int)Generous.TotalMilliseconds;
        Assert.Equal(0, malformed.Receive(new byte[16]));

        // A connection that sent nothing is still open.
        quiet.ReceiveTimeout = 300;
        SocketException timeout = Assert.Throws<SocketException>(() => quiet.Receive(new byte[16]));
        Assert.Equal(SocketError.TimedOut, timeout.SocketErrorCode);
    }

    [Fact]
    public void AcceptFailureLinesAreRateLimited()
    {
        var clock = new ManualClock();
        using var rig = new Rig(clock: clock);

        rig.Listener.Failures = 5;
        // Asked again, the endpoint has written or held back the line of the last failure.
        Assert.True(Wait(() => rig.Listener.Failures == 0, Generous), "the endpoint does not ask for failures");
        int asked = rig.Listener.Asked;
        Assert.True(Wait(() => rig.Listener.Asked > asked, Generous), "the endpoint stopped asking");
        clock.WaitUntil(clock.Now + clock.Frequency, CancellationToken.None);
        rig.Listener.Failures = 1;
        rig.Host.Log.WaitLine(l => l.EndsWith(" held back)", StringComparison.Ordinal), Generous);

        Assert.Equal(
            ["tcp accept failed TooManyOpenSockets", "tcp accept failed TooManyOpenSockets (4 held back)"],
            rig.Host.Log.Texts().Where(l => l.StartsWith("tcp accept ", StringComparison.Ordinal))
        );
    }

    [Fact]
    public void SkipsOnFullBuffer()
    {
        using var rig = new Rig(clients: 2);
        StreamParameters request = new(180, 60, 64, 64, 20000, 20000);
        int bound = StreamTransport.StreamBufferBytes(request);
        rig.Streams.Pipe(Rig.HostAddress, Rig.Client(0), 10000, 8192);
        rig.Streams.Pipe(Rig.HostAddress, Rig.Client(1), 10000, 8192);

        SecureRawClient client = rig.Tcp(0);
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));
        var viewer = new MediaEndpointTests.Viewer(client, request);
        viewer.Request(request);
        int most = 0;
        bool probed = false;
        Assert.True(
            viewer.Run(
                () =>
                {
                    int queued = rig.Accepted[0].QueuedBytes;
                    most = Math.Max(most, queued);
                    if (!probed && queued > StreamTransport.ReservedBytes)
                    {
                        // Sent while the buffer holds more than a record that is not reserved could add to.
                        probed = true;
                        viewer.Probe(9, 0);
                    }

                    return viewer.End is not null;
                },
                Generous
            ),
            "no StreamEnd arrived"
        );

        // More than the unreserved room of a connection whose bound was never set, and never past the bound.
        Assert.InRange(most, StreamTransport.ReservedBytes + 1, bound);
        Assert.True(viewer.End!.CongestionSkips > 0, "no frame was skipped");
        Assert.Equal(EndReason.Done, viewer.End.End);

        // The opening key frame leaves the buffer eight frame intervals of this pipe, so the buffer's occupancy skips
        // the frames right behind it; the pacing backlog alone skips none before the buffer is full, at frame 11.
        Assert.Contains(viewer.Timings, t => t is { Outcome: TimingOutcome.Skipped, Frame: < 10 });
        Assert.Equal(viewer.Timings.Where(t => t.Outcome == TimingOutcome.Sent).Select(t => t.Frame), viewer.Frames);
        Assert.Equal(0, viewer.Unverified);
        Assert.Equal(9u, Assert.Single(viewer.ProbeReplies).Sequence);
        client.SendRecord(RecordKind.Bye, default);
        Assert.True(viewer.Run(() => client.Control.AllAcknowledged, Generous), "the Bye was not acknowledged");

        // Closed goes out behind a loaded buffer: the device is revoked in mid-stream.
        SecureRawClient revoked = rig.Tcp(1);
        Assert.Equal(HostHelloResult.Accepted, revoked.Handshake(Generous));
        var second = new MediaEndpointTests.Viewer(revoked, request);
        second.Request(request);
        Assert.True(
            second.Run(() => rig.Accepted[1].QueuedBytes > StreamTransport.ReservedBytes, Generous),
            "the second stream's buffer never filled"
        );
        RevokeReply? reply = null;
        rig.Host.Endpoint.Requests.Revoke(revoked.Key.Id.Full, r => Volatile.Write(ref reply, r));
        Assert.True(second.Run(() => revoked.Other.Count > 0, Generous), "no Closed arrived");
        Assert.Equal(SecureRejection.None, SecureParser.Parse(revoked.Other[0], out SecureMessage closed));
        Assert.Equal(SecureType.Closed, closed.Type);
        Assert.True(Wait(() => rig.Socket(1).Closed, Generous), "the host did not close the revoked connection");
        Assert.Equal(RevokeOutcome.Revoked, Volatile.Read(ref reply)?.Outcome);
    }

    [Fact]
    public void KeepsRecordsOnAFullBuffer()
    {
        // An encoder that hears no request keeps 20,000 kbit/s coming for a 10,000 kbit/s pipe, so the buffer fills
        // and stays full.
        using var rig = new Rig(wrap: link => new DeafLink(link));
        StreamParameters request = new(120, 60, 64, 64, 20000, 20000);
        int bound = StreamTransport.StreamBufferBytes(request);
        int room = bound - StreamTransport.ReservedBytes;
        rig.Streams.Pipe(Rig.HostAddress, Rig.Client(0), 10000, 8192);

        SecureRawClient client = rig.Tcp(0);
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));
        var viewer = new MediaEndpointTests.Viewer(client, request);
        viewer.Request(request);
        const int Probes = 64;
        int most = 0;
        bool probed = false;
        Assert.True(
            viewer.Run(
                () =>
                {
                    int queued = rig.Accepted[0].QueuedBytes;
                    most = Math.Max(most, queued);
                    if (!probed && queued > room - (MediaLimits.MaxDatagram + StreamTransport.PrefixBytes))
                    {
                        // No Media record fits now; the replies to these take more than a Media record's room.
                        probed = true;
                        for (uint i = 0; i < Probes; i++)
                        {
                            viewer.Probe(i, 0);
                        }
                    }

                    return viewer.End is not null;
                },
                Generous
            ),
            "no StreamEnd arrived"
        );

        Assert.True(probed, "the buffer never filled");
        Assert.InRange(most, 0, bound);

        // Nothing the buffer refused was dropped or sent out of order: every frame reported sent arrived whole.
        Assert.Equal(viewer.Timings.Where(t => t.Outcome == TimingOutcome.Sent).Select(t => t.Frame), viewer.Frames);
        Assert.NotEmpty(viewer.Frames);
        Assert.Equal(0, viewer.Lost);
        Assert.Equal(0, viewer.Unverified);

        // Replies use the reserved room: all of them went out past a buffer with no room for Media.
        Assert.Equal(Enumerable.Range(0, Probes).Select(i => (uint)i), viewer.ProbeReplies.Select(p => p.Sequence));
        Assert.Equal(EndReason.Done, viewer.End!.End);
    }

    [Fact]
    public void StopSendsWhatItQueued()
    {
        using var rig = new Rig();
        StreamParameters request = new(600, 60, 64, 64, 20000, 20000);
        rig.Streams.Pipe(Rig.HostAddress, Rig.Client(0), 10000, 8192);
        SecureRawClient client = rig.Tcp(0);
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));
        var viewer = new MediaEndpointTests.Viewer(client, request);
        viewer.Request(request);
        Assert.True(
            viewer.Run(() => rig.Accepted[0].QueuedBytes > StreamTransport.ReservedBytes, Generous),
            "the stream's buffer never filled"
        );

        // The StreamEnd of a stop is queued behind the Media in the buffer; it leaves before the connection closes.
        Assert.True(rig.Host.Stop(Generous));

        Assert.True(viewer.Run(() => viewer.End is not null, Generous), "no StreamEnd arrived");
        Assert.Equal(EndReason.Stopped, viewer.End!.End);
        Assert.True(Wait(() => rig.Socket(0).Closed, Generous), "the host did not close the TCP connection");
    }

    [Theory]
    [InlineData(TrafficClassStatus.Marked, TrafficClassStatus.Marked, "dscp 34")]
    [InlineData(TrafficClassStatus.Failed, TrafficClassStatus.Marked, "dscp off failed")]
    [InlineData(TrafficClassStatus.Marked, TrafficClassStatus.Unsupported, "dscp off unsupported")]
    public void DscpLine(TrafficClassStatus datagrams, TrafficClassStatus streams, string line)
    {
        using var rig = new Rig(datagramMarking: datagrams, streamMarking: streams);
        SecureRawClient client = rig.Udp(0);
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));
        var viewer = new MediaEndpointTests.Viewer(client, Short);
        viewer.Request(Short);
        Assert.True(viewer.Run(() => viewer.End is not null, Generous), "no StreamEnd arrived");

        Assert.Equal(Enumerable.Range(0, 30).Select(i => (uint)i), viewer.Frames);
        Assert.Equal(0, viewer.Unverified);
        List<string> log = rig.Host.Log.Texts();
        Assert.Equal(line, log[0]);
        Assert.Single(log, l => l.StartsWith("dscp ", StringComparison.Ordinal));
    }

    private static bool Wait(Func<bool> until, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!until())
        {
            if (watch.Elapsed > timeout)
            {
                return false;
            }

            Thread.Sleep(2);
        }

        return true;
    }

    private static bool IsClosed(IStreamConnection connection) =>
        connection.TryReceive(new byte[MediaLimits.MaxDatagram], out _) == StreamReceive.Closed;

    // A client's end of a stream connection as the datagram socket SecureRawClient is written over: each datagram is
    // one record.
    private sealed class StreamSocket(IStreamConnection connection, IPEndPoint local, IPEndPoint remote) : IDatagramSocket
    {
        private readonly SocketAddress _remote = remote.Serialize();
        private int _closed;

        // While set, the last byte of each record sent is changed.
        public bool Corrupt { get; set; }

        public bool Closed
        {
            get
            {
                if (Volatile.Read(ref _closed) == 0 && IsClosed(connection))
                {
                    Volatile.Write(ref _closed, 1);
                }

                return Volatile.Read(ref _closed) == 1;
            }
        }

        public SocketAddress LocalAddress => local.Serialize();

        public void Send(ReadOnlySpan<byte> datagram, SocketAddress to)
        {
            if (Corrupt)
            {
                byte[] changed = datagram.ToArray();
                changed[^1] ^= 1;
                connection.Send(changed, reserved: true);
                return;
            }

            connection.Send(datagram, reserved: true);
        }

        public bool TryReceive(Span<byte> buffer, SocketAddress from, TimeSpan timeout, out int length)
        {
            var watch = Stopwatch.StartNew();
            while (true)
            {
                StreamReceive received = connection.TryReceive(buffer, out length);
                if (received == StreamReceive.Record)
                {
                    from.Size = _remote.Size;
                    _remote.Buffer.CopyTo(from.Buffer);
                    return true;
                }

                if (received == StreamReceive.Closed)
                {
                    Volatile.Write(ref _closed, 1);
                    return false;
                }

                if (watch.Elapsed >= timeout)
                {
                    return false;
                }

                Thread.Sleep(1);
            }
        }

        public void Dispose() => connection.Dispose();
    }

    // A worker link whose encoder hears no request: no skip, no rate change.
    private sealed class DeafLink(IMediaLink inner) : IMediaLink
    {
        public EndReason? EndReason => inner.EndReason;

        public long RingDrops => inner.RingDrops;

        public int Recreations => inner.Recreations;

        public long EncodeFailures => inner.EncodeFailures;

        public MediaStartStatus Start(CaptureFormat format, uint frames, int slotBytes) => inner.Start(format, frames, slotBytes);

        public void Request(in EncoderRequest request) { }

        public RingTake Take(TimeSpan timeout, CancellationToken stop, out RingLease lease) =>
            inner.Take(timeout, stop, out lease);

        public void Release(in RingLease lease) => inner.Release(lease);

        public void Stop() => inner.Stop();

        public void Dispose() => inner.Dispose();
    }

    // The host end of a connection, for a test to read its send buffer and the mark the host asked for.
    private sealed class RecordedConnection(IStreamConnection inner) : IStreamConnection
    {
        private int _dscp = -1;

        // The last traffic class the host set, or -1.
        public int Dscp => Volatile.Read(ref _dscp);

        public SocketAddress Peer => inner.Peer;

        public int QueuedBytes => inner.QueuedBytes;

        public StreamSend Send(ReadOnlySpan<byte> sealedRecord, bool reserved) => inner.Send(sealedRecord, reserved);

        public StreamReceive TryReceive(Span<byte> record, out int length) => inner.TryReceive(record, out length);

        public void SetBufferBytes(int bytes) => inner.SetBufferBytes(bytes);

        public TrafficClassStatus SetTrafficClass(int dscp)
        {
            Volatile.Write(ref _dscp, dscp);
            return inner.SetTrafficClass(dscp);
        }

        public void Dispose() => inner.Dispose();
    }

    // Records the connections a listener hands out.
    private sealed class RecordingListener(IStreamListener inner, List<RecordedConnection> accepted) : IStreamListener
    {
        private int _failures;
        private int _asked;

        // Failures not taken yet.
        public int Failures
        {
            get => Volatile.Read(ref _failures);
            set => Volatile.Write(ref _failures, value);
        }

        // How often the endpoint asked for a failure.
        public int Asked => Volatile.Read(ref _asked);

        public SocketAddress LocalAddress => inner.LocalAddress;

        public bool TryAccept(out IStreamConnection? connection)
        {
            if (!inner.TryAccept(out IStreamConnection? raw))
            {
                connection = null;
                return false;
            }

            var recorded = new RecordedConnection(raw!);
            lock (accepted)
            {
                accepted.Add(recorded);
            }

            connection = recorded;
            return true;
        }

        public SocketError TakeFailure()
        {
            Interlocked.Increment(ref _asked);
            if (Failures == 0)
            {
                return inner.TakeFailure();
            }

            Failures--;
            return SocketError.TooManyOpenSockets;
        }

        public TrafficClassStatus SetTrafficClass(int dscp) => inner.SetTrafficClass(dscp);

        public void Dispose() => inner.Dispose();
    }

    // A host endpoint with a listener over the simulated networks, and its paired clients.
    private sealed class Rig : IDisposable
    {
        public static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);

        private readonly EcdsaDeviceKey _hostKey = EcdsaDeviceKey.Generate();
        private readonly List<RecordedConnection> _accepted = [];
        private readonly List<IDisposable> _opened = [];
        private readonly StreamSocket?[] _sockets;
        private readonly IDatagramSocket _socket;

        public Rig(
            int clients = 1,
            IMonotonicClock? clock = null,
            TrafficClassStatus datagramMarking = TrafficClassStatus.Marked,
            TrafficClassStatus streamMarking = TrafficClassStatus.Marked,
            Func<IMediaLink, IMediaLink>? wrap = null
        )
        {
            Datagrams.Marking = datagramMarking;
            Streams = new SimulatedStreamNetwork(SystemClock.Instance, Datagrams) { Marking = streamMarking };
            var devices = new SimulatedPairedDevices();
            _sockets = new StreamSocket?[clients];
            for (int i = 0; i < clients; i++)
            {
                devices.Put(new PairedEntry(Key(i).Id, "client", Key(i).PublicKey.ToArray(), DateTimeOffset.UnixEpoch, null));
            }

            _socket = Datagrams.Open(HostAddress);
            Listener = new RecordingListener(Streams.Listen(HostAddress), _accepted);
            Host = new MediaHost(
                _socket,
                new HostSecurity(_hostKey, DeviceName.FromText("host"), devices, null),
                clock ?? SystemClock.Instance,
                null,
                Listener,
                Datagrams.Readiness(_socket),
                wrap
            );
        }

        public SimulatedDatagramNetwork Datagrams { get; } = new();

        public SimulatedStreamNetwork Streams { get; }

        public MediaHost Host { get; }

        public RecordingListener Listener { get; }

        // The host ends of the connections the endpoint accepted, in order.
        public IReadOnlyList<RecordedConnection> Accepted
        {
            get
            {
                lock (_accepted)
                {
                    return [.. _accepted];
                }
            }
        }

        public static IPEndPoint Client(int index) => new(new IPAddress([10, 0, 0, (byte)(index + 2)]), 40000);

        public static IDeviceKey Key(int index) => SecureHost.ClientKey(index);

        public StreamSocket Socket(int index) => _sockets[index]!;

        public IStreamConnection Open(IPEndPoint from)
        {
            IStreamConnection connection = Streams.Connect(from, HostAddress)!;
            _opened.Add(connection);
            return connection;
        }

        public SecureRawClient Tcp(int index)
        {
            SecureRawClient client = Tcp(Client(index), out StreamSocket socket, index);
            _sockets[index] = socket;
            return client;
        }

        public SecureRawClient Tcp(IPEndPoint from, out StreamSocket socket, int key = 0)
        {
            socket = new StreamSocket(Streams.Connect(from, HostAddress)!, from, HostAddress);
            var client = new SecureRawClient(socket, HostAddress.Serialize(), _hostKey.PublicKey, Key(key));
            _opened.Add(client);
            return client;
        }

        // A second client on the connection Tcp(index) opened: its ClientHello differs from the first's.
        public SecureRawClient Again(int index)
        {
            var client = new SecureRawClient(
                Socket(index),
                HostAddress.Serialize(),
                _hostKey.PublicKey,
                Key(index),
                ownsSocket: false
            );
            _opened.Add(client);
            return client;
        }

        public SecureRawClient Udp(int index)
        {
            var client = new SecureRawClient(
                Datagrams.Open(Client(index)),
                HostAddress.Serialize(),
                _hostKey.PublicKey,
                Key(index)
            );
            _opened.Add(client);
            return client;
        }

        public void Dispose()
        {
            Host.Dispose();
            foreach (IDisposable opened in _opened)
            {
                opened.Dispose();
            }

            _hostKey.Dispose();
        }
    }
}
