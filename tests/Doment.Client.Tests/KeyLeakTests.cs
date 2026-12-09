using System.Collections.Concurrent;
using System.Net.Sockets;
using Doment.Core;
using Doment.Core.Security;
using Doment.Core.TestStream;
using Doment.Host;
using Doment.Protocol.Control;
using Doment.Protocol.Media;
using Doment.Simulation;

namespace Doment.Client.Tests;

[Collection(ClientGroup.Name)]
public sealed class KeyLeakTests
{
    // A4: no datagram of a pairing and a 10-second session, and no control-socket frame, carries either device's
    // private scalar.
    [Fact]
    public void PrivateScalarsNeverSent()
    {
        using var scene = new PairingScene(startHost: false);
        var datagrams = new ConcurrentQueue<byte[]>();
        scene.Network.Drop(PairingClientTests.ClientAddress, PairingClientTests.HostAddress, Capture(datagrams));
        scene.Network.Drop(PairingClientTests.HostAddress, PairingClientTests.ClientAddress, Capture(datagrams));
        scene.StartHost();
        DirectoryInfo directory = Directory.CreateTempSubdirectory("doment-leak-");
        try
        {
            var frames = new List<byte[]>();
            using var control = new HostControl(
                Path.Combine(directory.FullName, "control.sock"),
                scene.Endpoint!.Requests,
                _ => true,
                _ => { },
                scene.Log
            );
            Assert.Equal(ControlStart.Listening, control.Start());
            using var line = new ControlLine(Path.Combine(directory.FullName, "control.sock"), frames);

            line.Send(f => ControlWriter.WriteOpenPairing(f, 120));
            line.Expect(ControlType.PairingWaiting);
            PairingClientResult? paired = null;
            var pairing = new Thread(() => paired = scene.Client.Run((_, _) => true, CancellationToken.None))
            {
                IsBackground = true,
            };
            pairing.Start();
            line.Expect(ControlType.PairingRequest);
            line.Send(f => ControlWriter.WritePairingAnswer(f, true));
            byte[] outcome = line.Expect(ControlType.PairingResult);
            ControlParser.Parse(outcome, out ControlMessage result);
            Assert.Equal(PairingOutcome.Paired, (PairingOutcome)result.Outcome);
            Assert.True(pairing.Join(SecureSessionTests.Generous), "the pairing client did not end");
            Assert.Equal(PairingClientOutcome.Paired, paired!.Outcome);
            line.Send(f => ControlWriter.WriteListDevices(f));
            line.Expect(ControlType.Device);
            line.Expect(ControlType.DeviceListEnd);

            var parameters = new StreamParameters(600, 60, 64, 64);
            var media = new SimulatedMedia(parameters);
            var session = new ClientSession(
                scene.ClientSocket,
                PairingClientTests.HostAddress,
                parameters,
                new VerifyingSink(SinkChecks.Integrity),
                media.Decoder,
                media.Presenter,
                media.Options,
                SystemClock.Instance,
                TimeSpan.FromSeconds(30),
                new ClientSecurity(scene.ClientKey, paired.Host!.PublicKey)
            );
            ClientResult streamed = session.Run(CancellationToken.None);
            Assert.Equal(0, streamed.ExitCode);
            Assert.True(streamed.Complete > 0, $"complete {streamed.Complete}");

            // The capture sees what was sent: the client's public key travels in its PairHello and ClientHello.
            Assert.Contains(datagrams, d => d.AsSpan().IndexOf(scene.ClientKey.PublicKey.Span) >= 0);
            Assert.Contains(frames, f => f.AsSpan().IndexOf("client"u8) >= 0);
            foreach (byte[] scalar in new[] { scene.HostScalar, scene.ClientScalar })
            {
                Assert.All(datagrams, d => Assert.True(d.AsSpan().IndexOf(scalar) < 0, "a datagram carries a private scalar"));
                Assert.All(frames, f => Assert.True(f.AsSpan().IndexOf(scalar) < 0, "a frame carries a private scalar"));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static DropRule Capture(ConcurrentQueue<byte[]> datagrams) =>
        (d, _) =>
        {
            datagrams.Enqueue(d.ToArray());
            return false;
        };
}

// A control-socket client that records every frame it sends and receives.
internal sealed class ControlLine : IDisposable
{
    private readonly Socket _socket;
    private readonly List<byte[]> _frames;
    private readonly byte[] _buffer = new byte[ControlLimits.MaxFrameBytes];

    public ControlLine(string path, List<byte[]> frames)
    {
        _frames = frames;
        _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
        {
            ReceiveTimeout = (int)SecureSessionTests.Generous.TotalMilliseconds,
        };
        _socket.Connect(new UnixDomainSocketEndPoint(path));
    }

    public void Send(Func<byte[], int> write)
    {
        var frame = new byte[ControlLimits.MaxFrameBytes];
        int length = write(frame);
        _frames.Add(frame[..length]);
        _socket.Send(frame.AsSpan(0, length));
    }

    public byte[] Expect(ControlType type)
    {
        ReadExactly(0, ControlLimits.PrefixBytes);
        int length = ControlParser.FrameLength(_buffer);
        Assert.True(length > 0, "bad frame length from the host");
        ReadExactly(ControlLimits.PrefixBytes, length);
        byte[] frame = _buffer[..(ControlLimits.PrefixBytes + length)];
        _frames.Add(frame);
        Assert.Equal(ControlRejection.None, ControlParser.Parse(frame, out ControlMessage message));
        Assert.Equal(type, message.Type);
        return frame;
    }

    public void Dispose() => _socket.Dispose();

    private void ReadExactly(int at, int count)
    {
        while (count > 0)
        {
            int read = _socket.Receive(_buffer.AsSpan(at, count));
            Assert.True(read > 0, "the host closed the control connection");
            at += read;
            count -= read;
        }
    }
}
