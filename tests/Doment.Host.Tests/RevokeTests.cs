using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Protocol.Control;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Protocol.Skeleton;
using Doment.Simulation;

namespace Doment.Host.Tests;

[Collection(HostGroup.Name)]
public sealed class RevokeTests
{
    private const uint Session = 0x0a0b0c0d;
    private static readonly TimeSpan Generous = HostPairingTests.Generous;

    [Fact]
    public void RevokeEndsSessions()
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        using var client = new SecureRawClient(
            network.Open(HostPairingTests.ClientA),
            HostPairingTests.HostAddress,
            hostKey.PublicKey
        );
        devices.Put(client.Entry);
        using var host = new HostHarness(
            HostHarness.Simulated(),
            network: network,
            security: HostPairingTests.Security(hostKey, devices)
        );
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));
        StartStream(client);

        string display = client.Key.Id.Display;
        RevokeReply reply = Revoke(host, display);

        Assert.Equal(RevokeOutcome.Revoked, reply.Outcome);
        Assert.Equal(1, reply.Sessions);
        Assert.Equal(client.Key.Id, reply.Device!.Id);
        Assert.Null(reply.Path);
        Assert.Null(reply.Cause);
        Assert.Equal(3, ClosedReceived(client));
        TimedLine close = host.Log.WaitLine(
            l => l.StartsWith($"session {Session:x8} close ", StringComparison.Ordinal),
            Generous
        );
        Assert.Contains(" end revoked ", close.Text, StringComparison.Ordinal);
        host.Log.WaitLine(l => l == $"revoked {display} sessions 1 client", Generous);
        Assert.Empty(devices.Entries);
        AssertRefused(network, hostKey, client.Key);

        new SimulatedKeyStore().Open(out IDeviceKey? stranger);
        RevokeReply unknown = Revoke(host, stranger!.Id.Display);
        Assert.Equal(new RevokeReply(RevokeOutcome.NoDevice, 0, null, null, null), unknown);

        // Two ids that differ only after the 80 bits the display form shows.
        var first = new byte[32];
        var second = new byte[32];
        second[31] = 1;
        DeviceId a = DeviceId.FromHash(first);
        DeviceId b = DeviceId.FromHash(second);
        Assert.Equal(a.Display, b.Display);
        devices.Put(new PairedEntry(a, "one", [1], DateTimeOffset.UnixEpoch, null));
        devices.Put(new PairedEntry(b, "two", [2], DateTimeOffset.UnixEpoch, null));
        Assert.Equal(new RevokeReply(RevokeOutcome.Ambiguous, 0, null, null, null), Revoke(host, a.Display));
        Assert.Equal(2, devices.Entries.Count);
    }

    [Fact]
    public void RevokeWithListNotWritten()
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        using var client = new SecureRawClient(
            network.Open(HostPairingTests.ClientA),
            HostPairingTests.HostAddress,
            hostKey.PublicKey
        );
        devices.Put(client.Entry);
        using var host = new HostHarness(
            HostHarness.Simulated(),
            network: network,
            security: HostPairingTests.Security(hostKey, devices)
        );
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));
        StartStream(client);
        devices.FailWrites = new KeyStoreResult(KeyStoreStatus.Failed, "/state/paired-devices.json", "read-only file system");

        RevokeReply reply = Revoke(host, client.Key.Id.Full);

        Assert.Equal(RevokeOutcome.ListNotWritten, reply.Outcome);
        Assert.Equal(1, reply.Sessions);
        Assert.Equal(client.Key.Id, reply.Device!.Id);
        Assert.Equal("/state/paired-devices.json", reply.Path);
        Assert.Equal("read-only file system", reply.Cause);
        Assert.Equal(3, ClosedReceived(client));
        TimedLine close = host.Log.WaitLine(
            l => l.StartsWith($"session {Session:x8} close ", StringComparison.Ordinal),
            Generous
        );
        Assert.Contains(" end revoked ", close.Text, StringComparison.Ordinal);
        AssertRefused(network, hostKey, client.Key);
    }

    private static RevokeReply Revoke(HostHarness host, string id)
    {
        RevokeReply? reply = null;
        using var replied = new ManualResetEventSlim();
        host.Endpoint.Requests.Revoke(
            id,
            r =>
            {
                reply = r;
                replied.Set();
            }
        );
        Assert.True(replied.Wait(Generous), "no revoke reply");
        return reply!;
    }

    // Sends a sealed Hello for a 30-second stream and waits for its Accept.
    private static void StartStream(SecureRawClient client)
    {
        var buffer = new byte[SkeletonLimits.MaxDatagram];
        client.Send(buffer.AsSpan(0, SkeletonWriter.WriteHello(buffer, Session, new StreamParameters(900, 30, 64, 64))));
        var plaintext = new byte[SecureLimits.MaxDatagram];
        while (true)
        {
            Assert.True(client.TryReceive(plaintext, Generous, out int length), "no Accept");
            if (
                SkeletonParser.Parse(plaintext.AsSpan(0, length), out SkeletonMessage message) == Rejection.None
                && message.Type == MessageType.Accept
            )
            {
                return;
            }
        }
    }

    // Counts the inner Closed 1 messages the client opens until the host has been quiet for a second.
    private static int ClosedReceived(SecureRawClient client)
    {
        var plaintext = new byte[SecureLimits.MaxDatagram];
        int closed = 0;
        while (client.TryReceive(plaintext, TimeSpan.FromSeconds(1), out int length))
        {
            if (
                SecureParser.Parse(plaintext.AsSpan(0, length), out SecureMessage message) == SecureRejection.None
                && message.Type == SecureType.Closed
                && message.Reason == 1
            )
            {
                closed++;
            }
        }

        return closed;
    }

    private static void AssertRefused(SimulatedDatagramNetwork network, EcdsaDeviceKey hostKey, IDeviceKey key)
    {
        using var again = new SecureRawClient(
            network.Open(HostPairingTests.ClientB),
            HostPairingTests.HostAddress,
            hostKey.PublicKey,
            key
        );
        Assert.Equal(HostHelloResult.Accepted, again.Handshake(Generous));
        Assert.True(again.TryReceiveRaw(Generous, out byte[]? refused));
        Assert.True(again.OpenRefused(refused!, out byte reason));
        Assert.Equal(1, reason);
    }
}
