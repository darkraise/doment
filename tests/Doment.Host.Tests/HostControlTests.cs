using System.Net.Sockets;
using System.Text;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Protocol.Control;
using Doment.Protocol.Secure;
using Doment.Simulation;

namespace Doment.Host.Tests;

public enum ControlRule
{
    MalformedFrame,
    FifthConnection,
    OwnerCloses,
    StaleSocketFile,
    PathTooLong,
}

[Collection(HostGroup.Name)]
public sealed class HostControlTests
{
    private const byte NotAccepting = 1;
    private const byte Failed = 4;
    private static readonly TimeSpan Generous = HostPairingTests.Generous;

    [Fact]
    public void AdmitsOnlyAllowedPeers()
    {
        SkipUnlessLinux();
        using var scene = new ControlScene();
        var restricted = new List<(string Path, bool Bound)>();
        using var control = new HostControl(
            scene.SocketPath,
            scene.Host.Endpoint.Requests,
            _ => false,
            path =>
            {
                restricted.Add((path, File.Exists(path)));
                OwnerOnly(path);
            },
            scene.Host.Log
        );

        Assert.Equal(ControlStart.Listening, control.Start());
        Assert.Equal([(scene.SocketPath, true)], restricted);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(scene.SocketPath));
        }

        using var client = new ControlTestClient(scene.SocketPath);
        scene.Host.Log.WaitLine(l => l == "control connection refused", Generous);
        Assert.Equal(0, client.Socket.Receive(new byte[16]));
        client.TrySend(f => ControlWriter.WriteOpenPairing(f, 120));

        // Had the OpenPairing been read, a window would be open now.
        using var pairing = scene.PairingClient();
        pairing.SendHello();
        Assert.Equal(NotAccepting, pairing.ExpectRefused());
        Assert.Single(scene.Host.Log.Texts(), l => l.StartsWith("control ", StringComparison.Ordinal));
    }

    [Fact]
    public void AdmitFailureKeepsListening()
    {
        SkipUnlessLinux();
        using var scene = new ControlScene();
        int calls = 0;
        using var control = new HostControl(
            scene.SocketPath,
            scene.Host.Endpoint.Requests,
            _ => Interlocked.Increment(ref calls) > 1 ? true : throw new InvalidOperationException("no credentials"),
            OwnerOnly,
            scene.Host.Log
        );
        Assert.Equal(ControlStart.Listening, control.Start());

        using (var failed = new ControlTestClient(scene.SocketPath))
        {
            Assert.True(failed.ClosedByHost());
        }

        scene.Host.Log.WaitLine(l => l == "control connection failed InvalidOperationException", Generous);
        using var next = new ControlTestClient(scene.SocketPath);
        next.ListDevices();
        Assert.Single(scene.Host.Log.Texts(), l => l.StartsWith("control ", StringComparison.Ordinal));
    }

    [Fact]
    public void ServesRequests()
    {
        SkipUnlessLinux();
        using var scene = new ControlScene();
        PairedEntry phone = scene.Store("phone", 1_700_000_000);
        PairedEntry tablet = scene.Store("tablet", 1_700_000_500);
        using HostControl control = scene.Listening();
        using var client = new ControlTestClient(scene.SocketPath);

        client.Send(f => ControlWriter.WriteListDevices(f));
        foreach (PairedEntry entry in new[] { phone, tablet })
        {
            byte[] device = client.Expect(ControlType.Device);
            ControlParser.Parse(device, out ControlMessage m);
            Assert.Equal(entry.Id.Full, Encoding.ASCII.GetString(m.DeviceId));
            Assert.Equal(entry.PairedAt.ToUnixTimeSeconds(), m.PairedAt);
            Assert.Equal(entry.Name, Encoding.UTF8.GetString(m.Name));
        }

        client.Expect(ControlType.DeviceListEnd);

        client.Send(f => ControlWriter.WriteRevoke(f, Encoding.UTF8.GetBytes(phone.Id.Display)));
        byte[] revoked = client.Expect(ControlType.RevokeResult);
        ControlParser.Parse(revoked, out ControlMessage r);
        Assert.Equal((byte)RevokeOutcome.Revoked, r.Outcome);
        Assert.Equal(0, r.Sessions);
        Assert.Equal(phone.Id.Full, Encoding.ASCII.GetString(r.DeviceId));
        Assert.Equal("phone", Encoding.UTF8.GetString(r.Name));
        Assert.True(r.Path.IsEmpty && r.Cause.IsEmpty);
        Assert.Equal([tablet.Id], scene.Devices.Entries.Select(e => e.Id));

        new SimulatedKeyStore().Open(out IDeviceKey? stranger);
        client.Send(f => ControlWriter.WriteRevoke(f, Encoding.UTF8.GetBytes(stranger!.Id.Full)));
        byte[] unknown = client.Expect(ControlType.RevokeResult);
        ControlParser.Parse(unknown, out ControlMessage u);
        Assert.Equal((byte)RevokeOutcome.NoDevice, u.Outcome);
        Assert.True(u.DeviceId.IsEmpty);
        Assert.Equal(new byte[ControlLimits.DeviceIdBytes], unknown[6..(6 + ControlLimits.DeviceIdBytes)]);
        Assert.True(u.Name.IsEmpty);

        client.Send(f => ControlWriter.WriteOpenPairing(f, 120));
        ControlParser.Parse(client.Expect(ControlType.PairingWaiting), out ControlMessage waiting);
        Assert.Equal(120, waiting.Seconds);
        using var pairing = scene.PairingClient();
        int code = pairing.ToCode();
        byte[] request = client.Expect(ControlType.PairingRequest);
        ControlParser.Parse(request, out ControlMessage q);
        Assert.Equal(pairing.Key.Id.Full, Encoding.ASCII.GetString(q.DeviceId));
        Assert.Equal((uint)code, q.Code);
        Assert.Equal("laptop", Encoding.UTF8.GetString(q.Name));

        pairing.Confirm();
        client.Send(f => ControlWriter.WritePairingAnswer(f, accept: true));
        pairing.Expect(SecureType.PairDone);
        byte[] result = client.Expect(ControlType.PairingResult);
        ControlParser.Parse(result, out ControlMessage p);
        Assert.Equal((byte)PairingOutcome.Paired, p.Outcome);
        Assert.True(p.Path.IsEmpty && p.Cause.IsEmpty);
        Assert.Contains(scene.Devices.Entries, e => e.Id == pairing.Key.Id);
    }

    [Theory]
    [InlineData(ControlRule.MalformedFrame)]
    [InlineData(ControlRule.FifthConnection)]
    [InlineData(ControlRule.OwnerCloses)]
    [InlineData(ControlRule.StaleSocketFile)]
    [InlineData(ControlRule.PathTooLong)]
    public void ConnectionRules(ControlRule rule)
    {
        SkipUnlessLinux();
        using var scene = new ControlScene();
        switch (rule)
        {
            case ControlRule.MalformedFrame:
            {
                using HostControl control = scene.Listening();
                using (var zero = new ControlTestClient(scene.SocketPath))
                {
                    byte[] zeroLength = [0, 0];
                    zero.Socket.Send(zeroLength);
                    Assert.True(zero.ClosedByHost());
                }

                using (var badBody = new ControlTestClient(scene.SocketPath))
                {
                    byte[] answerOfSeven = [0, 2, (byte)ControlType.PairingAnswer, 7];
                    badBody.Socket.Send(answerOfSeven);
                    Assert.True(badBody.ClosedByHost());
                }

                // A frame only the host sends is no request.
                using (var reply = new ControlTestClient(scene.SocketPath))
                {
                    reply.Send(f => ControlWriter.WriteDeviceListEnd(f));
                    Assert.True(reply.ClosedByHost());
                }

                // A pairing window shorter than 10 seconds is refused like a malformed body; none opens.
                using (var shortWindow = new ControlTestClient(scene.SocketPath))
                {
                    shortWindow.Send(f => ControlWriter.WriteOpenPairing(f, 5));
                    Assert.True(shortWindow.ClosedByHost());
                }

                scene.Host.Log.WaitLine(l => l == "control connection closed length", Generous);
                scene.Host.Log.WaitLine(l => l == "control connection closed body", Generous);
                scene.Host.Log.WaitLine(l => l == "control connection closed type", Generous);
                using var after = new ControlTestClient(scene.SocketPath);
                after.ListDevices();
                break;
            }

            case ControlRule.FifthConnection:
            {
                using HostControl control = scene.Listening();
                var open = new List<ControlTestClient>();
                try
                {
                    for (int i = 0; i < 4; i++)
                    {
                        open.Add(new ControlTestClient(scene.SocketPath));
                        open[i].ListDevices();
                    }

                    using (var fifth = new ControlTestClient(scene.SocketPath))
                    {
                        Assert.True(fifth.ClosedByHost());
                    }

                    scene.Host.Log.WaitLine(l => l == "control connection refused limit 4", Generous);
                    Assert.False(scene.Connects(), "a fifth connection was served");
                    open[0].Dispose();
                    Assert.True(SpinWait.SpinUntil(scene.Connects, Generous), "no room after a connection closed");
                    foreach (ControlTestClient still in open.Skip(1))
                    {
                        still.ListDevices();
                    }
                }
                finally
                {
                    open.ForEach(c => c.Dispose());
                }

                break;
            }

            case ControlRule.OwnerCloses:
            {
                using HostControl control = scene.Listening();
                using var pairing = scene.PairingClient();
                using (var owner = new ControlTestClient(scene.SocketPath))
                {
                    owner.Send(f => ControlWriter.WriteOpenPairing(f, 120));
                    owner.Expect(ControlType.PairingWaiting);
                    pairing.ToCode();
                    owner.Expect(ControlType.PairingRequest);
                }

                Assert.Equal(Failed, pairing.ExpectRefused());
                using var next = new ControlTestClient(scene.SocketPath);
                next.Send(f => ControlWriter.WriteOpenPairing(f, 30));
                ControlParser.Parse(next.Expect(ControlType.PairingWaiting), out ControlMessage waiting);
                Assert.Equal(30, waiting.Seconds);
                break;
            }

            case ControlRule.StaleSocketFile:
            {
                // .NET deletes a socket's file when the socket that bound it is disposed, so the file is moved away first.
                string bound = scene.SocketPath + ".bound";
                using (var stale = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
                {
                    stale.Bind(new UnixDomainSocketEndPoint(bound));
                    File.Move(bound, scene.SocketPath);
                }

                Assert.True(File.Exists(scene.SocketPath));
                using HostControl control = scene.Listening();
                using var client = new ControlTestClient(scene.SocketPath);
                client.ListDevices();
                break;
            }

            case ControlRule.PathTooLong:
            {
                string tooLong = scene.PathOfBytes(108);
                int restricted = 0;
                using var refused = new HostControl(
                    tooLong,
                    scene.Host.Endpoint.Requests,
                    _ => true,
                    _ => restricted++,
                    scene.Host.Log
                );
                Assert.Equal(ControlStart.PathTooLong, refused.Start());
                Assert.False(File.Exists(tooLong));
                Assert.Equal(0, restricted);

                string longest = scene.PathOfBytes(107);
                using var control = new HostControl(longest, scene.Host.Endpoint.Requests, _ => true, OwnerOnly, scene.Host.Log);
                Assert.Equal(ControlStart.Listening, control.Start());
                using var client = new ControlTestClient(longest);
                client.ListDevices();
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(rule), rule, null);
        }
    }

    internal static void OwnerOnly(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static void SkipUnlessLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("the control socket tests need Linux");
        }
    }
}

// A host endpoint over the simulated network, a paired store and a temporary state directory for control.sock.
internal sealed class ControlScene : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("dctl");
    private readonly EcdsaDeviceKey _hostKey = EcdsaDeviceKey.Generate();

    public ControlScene()
    {
        Host = new HostHarness(HostHarness.Simulated(), network: Network, security: HostPairingTests.Security(_hostKey, Devices));
    }

    public SimulatedDatagramNetwork Network { get; } = new();

    public SimulatedPairedDevices Devices { get; } = new();

    public HostHarness Host { get; }

    public string SocketPath => Path.Combine(_directory.FullName, "control.sock");

    public HostControl Listening()
    {
        var control = new HostControl(SocketPath, Host.Endpoint.Requests, _ => true, HostControlTests.OwnerOnly, Host.Log);
        Assert.Equal(ControlStart.Listening, control.Start());
        return control;
    }

    public PairedEntry Store(string name, long pairedAt)
    {
        new SimulatedKeyStore().Open(out IDeviceKey? key);
        var entry = new PairedEntry(key!.Id, name, key.PublicKey.ToArray(), DateTimeOffset.FromUnixTimeSeconds(pairedAt), null);
        Devices.Put(entry);
        return entry;
    }

    public PairingRawClient PairingClient() => new(Network.Open(HostPairingTests.ClientA), HostPairingTests.HostAddress);

    // A path in the temporary directory whose UTF-8 form has exactly this many bytes.
    public string PathOfBytes(int bytes)
    {
        string prefix = _directory.FullName + "/";
        Assert.True(prefix.Length < bytes, $"the temporary directory {prefix} is too long");
        return prefix + new string('c', bytes - prefix.Length);
    }

    // A refused connection turns readable when the host closes it, so after this wait its send always fails.
    public bool Connects()
    {
        using var client = new ControlTestClient(SocketPath);
        client.Socket.Poll(50_000, SelectMode.SelectRead);
        client.TrySend(f => ControlWriter.WriteListDevices(f));
        return client.TryExpectListEnd();
    }

    public void Dispose()
    {
        Host.Dispose();
        _hostKey.Dispose();
        _directory.Delete(recursive: true);
    }
}

internal sealed class ControlTestClient : IDisposable
{
    private readonly byte[] _frame = new byte[ControlLimits.MaxFrameBytes];

    public ControlTestClient(string path)
    {
        Socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
        {
            ReceiveTimeout = (int)HostPairingTests.Generous.TotalMilliseconds,
        };
        Socket.Connect(new UnixDomainSocketEndPoint(path));
    }

    public Socket Socket { get; }

    public void Send(Func<byte[], int> write)
    {
        var frame = new byte[ControlLimits.MaxFrameBytes];
        int length = write(frame);
        Socket.Send(frame.AsSpan(0, length));
    }

    // The host may already have closed the connection, so the send may fail.
    public void TrySend(Func<byte[], int> write)
    {
        try
        {
            Send(write);
        }
        catch (SocketException) { }
    }

    public byte[] Expect(ControlType type)
    {
        byte[]? frame = ReadFrame();
        Assert.NotNull(frame);
        Assert.Equal(ControlRejection.None, ControlParser.Parse(frame, out ControlMessage message));
        Assert.Equal(type, message.Type);
        return frame;
    }

    public void ListDevices()
    {
        Send(f => ControlWriter.WriteListDevices(f));
        Assert.True(TryExpectListEnd(), "no DeviceListEnd");
    }

    public bool TryExpectListEnd()
    {
        try
        {
            while (ReadFrame() is { } frame)
            {
                ControlParser.Parse(frame, out ControlMessage message);
                if (message.Type == ControlType.DeviceListEnd)
                {
                    return true;
                }
            }
        }
        catch (SocketException) { }

        return false;
    }

    // True when the host ends the connection: a read returns 0 bytes, or a reset when unread bytes were left.
    public bool ClosedByHost()
    {
        try
        {
            return Socket.Receive(new byte[16]) == 0;
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
        {
            return true;
        }
    }

    public void Dispose() => Socket.Dispose();

    private byte[]? ReadFrame()
    {
        if (!ReadExactly(0, ControlLimits.PrefixBytes))
        {
            return null;
        }

        int length = ControlParser.FrameLength(_frame);
        Assert.True(length > 0, "bad frame length from the host");
        Assert.True(ReadExactly(ControlLimits.PrefixBytes, length), "the host closed inside a frame");
        return _frame[..(ControlLimits.PrefixBytes + length)];
    }

    private bool ReadExactly(int at, int count)
    {
        while (count > 0)
        {
            int read = Socket.Receive(_frame.AsSpan(at, count));
            if (read == 0)
            {
                return false;
            }

            at += read;
            count -= read;
        }

        return true;
    }
}
