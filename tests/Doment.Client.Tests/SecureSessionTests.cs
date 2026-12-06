using System.Diagnostics;
using System.Net;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Timing;
using Doment.Core.Transport;
using Doment.Host;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Protocol.Skeleton;
using Doment.Simulation;
using Doment.Worker;

namespace Doment.Client.Tests;

public enum UntrustedRule
{
    OtherKey,
    SignatureOverOtherHello,
    NotOpenedThenValid,
}

public enum RefusalRule
{
    HandshakeRefused,
    FirstRefusalDropped,
    DeniedVideo,
    ClosedAfterFrames,
}

[Collection(ClientGroup.Name)]
public sealed class SecureSessionTests
{
    internal static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(400);
    private static readonly StreamParameters Three = new(3, 60, 64, 64);

    [Theory]
    [InlineData(UntrustedRule.OtherKey)]
    [InlineData(UntrustedRule.SignatureOverOtherHello)]
    [InlineData(UntrustedRule.NotOpenedThenValid)]
    public void RefusesUntrustedHosts(UntrustedRule rule)
    {
        using var scene = new SecureScene(Three);
        byte[] hello = scene.Host.Expect(SecureType.ClientHello);
        switch (rule)
        {
            case UntrustedRule.OtherKey:
            {
                new SimulatedKeyStore().Open(out IDeviceKey? other);
                scene.Host.Start(hello, other);
                ClientResult result = scene.Finish();
                Assert.Equal(7, result.ExitCode);
                Assert.Equal(other!.Id.Display, result.UntrustedKey);
                AssertOnlyClientHellos(scene);
                break;
            }

            case UntrustedRule.SignatureOverOtherHello:
            {
                // The host signs "doment v1 session host" (22 bytes) and the ClientHello: byte 600 lies in the ClientHello.
                scene.Host.Start(hello, new TamperingKey(scene.Host.Key, 22 + 600));
                ClientResult result = scene.Finish();
                Assert.Equal(7, result.ExitCode);
                Assert.Equal(scene.Host.Key.Id.Display, result.UntrustedKey);
                AssertOnlyClientHellos(scene);
                break;
            }

            case UntrustedRule.NotOpenedThenValid:
            {
                byte[] hostHello = scene.Host.Start(hello, send: false);
                byte[] changed = [.. hostHello];
                changed[150] ^= 0x01;
                scene.Host.Raw(changed);
                scene.Host.Raw(hostHello);
                scene.Host.Finish(scene.Host.Expect(SecureType.ClientFinish));
                scene.Host.TakeKeys();
                scene.Host.Closed();
                ClientResult result = scene.Finish();
                Assert.Equal(1, scene.Session.HostHellosDropped);
                Assert.Equal(8, result.ExitCode);
                Assert.Null(result.UntrustedKey);
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(rule), rule, null);
        }
    }

    [Theory]
    [InlineData(RefusalRule.HandshakeRefused)]
    [InlineData(RefusalRule.FirstRefusalDropped)]
    [InlineData(RefusalRule.DeniedVideo)]
    [InlineData(RefusalRule.ClosedAfterFrames)]
    public void RefusalsExitEight(RefusalRule rule)
    {
        using var scene = new SecureScene(Three);
        switch (rule)
        {
            case RefusalRule.HandshakeRefused:
            {
                scene.Host.Start(scene.Host.Expect(SecureType.ClientHello));
                scene.Host.Finish(scene.Host.Expect(SecureType.ClientFinish));
                scene.Host.Raw(scene.Host.Refused());
                ClientResult result = scene.Finish();
                Assert.Equal(8, result.ExitCode);
                Assert.Equal(0, result.Complete);
                Assert.False(result.Accepted);
                break;
            }

            case RefusalRule.FirstRefusalDropped:
            {
                int refusals = 0;
                scene.Network.Drop(
                    SecureScene.HostAddress,
                    SecureScene.ClientAddress,
                    (d, _) => SecureRawHost.IsType(d, SecureType.HandshakeRefused) && Interlocked.Increment(ref refusals) == 1
                );
                scene.Host.Start(scene.Host.Expect(SecureType.ClientHello));
                byte[] finish = scene.Host.Expect(SecureType.ClientFinish);
                scene.Host.Finish(finish);
                byte[] refused = scene.Host.Refused();
                scene.Host.Raw(refused);
                Assert.Equal(finish, scene.Host.Expect(SecureType.ClientFinish, nth: 2));
                scene.Host.Raw(refused);
                ClientResult result = scene.Finish();
                Assert.Equal(2, Volatile.Read(ref refusals));
                Assert.Equal(8, result.ExitCode);
                break;
            }

            case RefusalRule.DeniedVideo:
            {
                scene.Host.Connect();
                scene.Host.SealedHello();
                scene.Host.Denied(2);
                ClientResult result = scene.Finish();
                Assert.Equal(8, result.ExitCode);
                Assert.False(result.Accepted);
                break;
            }

            case RefusalRule.ClosedAfterFrames:
            {
                scene.Host.Connect();
                uint session = scene.Host.SealedHello();
                scene.Host.Accept(session, Three);
                scene.Host.Frame(session, 0, Three);
                scene.Host.Frame(session, 1, Three);
                Thread.Sleep(Quiet);
                var watch = Stopwatch.StartNew();
                scene.Host.Closed();
                ClientResult result = scene.Finish();
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"ended {watch.Elapsed} after Closed");
                Assert.Equal(8, result.ExitCode);
                Assert.True(result.Accepted);
                Assert.Equal(2, result.Complete);
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(rule), rule, null);
        }
    }

    [Fact]
    public void HelloRefusedAndRetry()
    {
        // An unauthenticated HelloRefused does not end a handshake the host answers.
        using (var scene = new SecureScene(Three))
        {
            byte[] hello = scene.Host.Expect(SecureType.ClientHello);
            scene.Host.HelloRefused();
            scene.Host.Start(hello);
            scene.Host.Finish(scene.Host.Expect(SecureType.ClientFinish));
            scene.Host.TakeKeys();
            scene.Host.Closed();
            ClientResult result = scene.Finish();
            Assert.Equal(8, result.ExitCode);
            Assert.False(result.NoCommonSuite);
        }

        // A HelloRefused during a slow handshake that then succeeds: the sealed Hellos keep their 200 ms spacing from the
        // first one, and a later exit 4 for want of an answer is not "no common suite".
        using (var scene = new SecureScene(Three))
        {
            byte[] hello = scene.Host.Expect(SecureType.ClientHello);
            scene.Host.Expect(SecureType.ClientHello, nth: 6);
            scene.Host.HelloRefused();
            scene.Host.Start(hello);
            scene.Host.Expect(SecureType.ClientFinish);
            Thread.Sleep(100);
            Assert.True(scene.Host.Count(SecureType.Sealed) <= 2, $"{scene.Host.Count(SecureType.Sealed)} sealed Hellos");
            ClientResult result = scene.Finish();
            Assert.Equal(4, result.ExitCode);
            Assert.False(result.NoCommonSuite);
            Assert.Equal(25, scene.Host.Count(SecureType.Sealed));
        }

        // Only HelloRefused: 25 ClientHellos, then exit 4 with no common suite.
        using (var scene = new SecureScene(Three))
        {
            scene.Host.RefuseHellos = true;
            ClientResult result = scene.Finish();
            Assert.Equal(4, result.ExitCode);
            Assert.True(result.NoCommonSuite);
            Assert.Equal(25, scene.Host.Count(SecureType.ClientHello));
        }

        byte[] token = [.. Enumerable.Range(1, SecureLimits.TokenBytes).Select(i => (byte)i)];

        // A Retry does not reset the 25 attempts; every ClientHello after it carries the token.
        using (var scene = new SecureScene(Three))
        {
            scene.Host.Expect(SecureType.ClientHello);
            scene.Host.Retry(token);
            ClientResult result = scene.Finish();
            Assert.Equal(4, result.ExitCode);
            Assert.False(result.NoCommonSuite);
            List<byte[]> hellos = [.. scene.Host.Received().Where(d => SecureRawHost.IsType(d, SecureType.ClientHello))];
            Assert.Equal(25, hellos.Count);
            Assert.True(Token(hellos[0]).IsEmpty);
            Assert.All(hellos.Skip(1), h => Assert.Equal(token, Token(h).ToArray()));
        }

        // After a Retry the handshake completes on the ClientHello with the token; a second Retry is ignored.
        using (var scene = new SecureScene(Three))
        {
            scene.Host.Expect(SecureType.ClientHello);
            scene.Host.Retry(token);
            byte[] withToken = scene.Host.Expect(SecureType.ClientHello, nth: 2);
            Assert.Equal(token, Token(withToken).ToArray());
            scene.Host.Retry(new byte[SecureLimits.TokenBytes]);
            Assert.Equal(token, Token(scene.Host.Expect(SecureType.ClientHello, nth: 3)).ToArray());
            scene.Host.Start(withToken);
            scene.Host.Finish(scene.Host.Expect(SecureType.ClientFinish));
            scene.Host.TakeKeys();
            scene.Host.Closed();
            Assert.Equal(8, scene.Finish().ExitCode);
        }
    }

    [Fact]
    public void SecureThreadsDoNotAllocate()
    {
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        new SimulatedKeyStore().Open(out IDeviceKey? clientKey);
        var devices = new SimulatedPairedDevices();
        devices.Put(new PairedEntry(clientKey!.Id, "client", clientKey.PublicKey.ToArray(), DateTimeOffset.UnixEpoch, null));
        var hostSocket = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
        var hostAddress = (IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(hostSocket.LocalAddress);
        using var stop = new CancellationTokenSource();
        var endpoint = new HostEndpoint(
            hostSocket,
            SecureScene.Links,
            SystemClock.Instance,
            new LockedLog(),
            new HostSecurity(hostKey, DeviceName.FromText("host"), devices)
        );
        var hostThread = new Thread(() => endpoint.Run(stop.Token)) { IsBackground = true };
        hostThread.Start();

        var parameters = new StreamParameters(1500, 120, 64, 64);
        using UdpDatagramSocket clientSocket = UdpDatagramSocket.Open(null);
        var media = new SimulatedMedia(parameters);
        var session = new ClientSession(
            clientSocket,
            hostAddress,
            parameters,
            new VerifyingSink(parameters),
            media.Decoder,
            media.Presenter,
            media.Options,
            SystemClock.Instance,
            TimeSpan.FromSeconds(30),
            new ClientSecurity(clientKey, hostKey.PublicKey)
        );
        using var interrupt = new CancellationTokenSource();
        ClientResult? result = null;
        var clientThread = new Thread(() => result = session.Run(interrupt.Token)) { IsBackground = true };
        clientThread.Start();

        var watch = Stopwatch.StartNew();
        while (
            (
                session.MainSteadyAllocatedBytes is null
                || session.ReceiveSteadyAllocatedBytes is null
                || session.PresentSteadyAllocatedBytes is null
            )
            && clientThread.IsAlive
            && watch.Elapsed.TotalSeconds < 30
        )
        {
            Thread.Sleep(50);
        }

        interrupt.Cancel();
        Assert.True(clientThread.Join(TimeSpan.FromSeconds(5)));
        stop.Cancel();
        Assert.True(hostThread.Join(TimeSpan.FromSeconds(5)));
        Assert.NotNull(result);
        Assert.True(result.Accepted);
        Assert.Equal(0, session.MainSteadyAllocatedBytes);
        Assert.Equal(0, session.ReceiveSteadyAllocatedBytes);
        Assert.Equal(0, session.PresentSteadyAllocatedBytes);
    }

    private static ReadOnlySpan<byte> Token(byte[] clientHello)
    {
        Assert.Equal(SecureRejection.None, SecureParser.Parse(clientHello, out SecureMessage message));
        return message.Token;
    }

    private static void AssertOnlyClientHellos(SecureScene scene)
    {
        Thread.Sleep(Quiet);
        Assert.All(scene.Host.Received(), d => Assert.True(SecureRawHost.IsType(d, SecureType.ClientHello)));
    }
}

// A ClientSession pinned to a SecureRawHost's key over SimulatedDatagramNetwork, run on its own thread.
internal sealed class SecureScene : IDisposable
{
    public static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);
    public static readonly IPEndPoint ClientAddress = new(IPAddress.Parse("10.0.0.2"), 40000);

    private readonly IDatagramSocket _clientSocket;
    private readonly CancellationTokenSource _interrupt = new();
    private readonly Thread _thread;
    private ClientResult? _result;

    public SecureScene(StreamParameters parameters)
    {
        new SimulatedKeyStore().Open(out IDeviceKey? hostKey);
        new SimulatedKeyStore().Open(out IDeviceKey? clientKey);
        Host = new SecureRawHost(Network.Open(HostAddress), ClientAddress.Serialize(), hostKey!);
        _clientSocket = Network.Open(ClientAddress);
        var media = new SimulatedMedia(parameters);
        Session = new ClientSession(
            _clientSocket,
            HostAddress,
            parameters,
            new VerifyingSink(parameters),
            media.Decoder,
            media.Presenter,
            media.Options,
            SystemClock.Instance,
            TimeSpan.FromSeconds(30),
            new ClientSecurity(clientKey!, hostKey!.PublicKey)
        );
        _thread = new Thread(() => Volatile.Write(ref _result, Session.Run(_interrupt.Token))) { IsBackground = true };
        _thread.Start();
    }

    public static Func<IMediaLink> Links =>
        () =>
        {
            var screen = new SimulatedScreen(SystemClock.Instance);
            return new InProcessWorkerLink(
                () => new SimulatedCapture(screen),
                () => new SimulatedEncoder(screen.Clock, TimeSpan.Zero),
                screen.Clock
            );
        };

    public SimulatedDatagramNetwork Network { get; } = new();

    public SecureRawHost Host { get; }

    public ClientSession Session { get; }

    public ClientResult Finish()
    {
        Assert.True(_thread.Join(SecureSessionTests.Generous), "the client session did not end");
        return Volatile.Read(ref _result)!;
    }

    public void Dispose()
    {
        _interrupt.Cancel();
        _thread.Join(SecureSessionTests.Generous);
        _interrupt.Dispose();
        _clientSocket.Dispose();
        Host.Dispose();
    }
}
