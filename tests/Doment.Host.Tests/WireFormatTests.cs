using System.Net;
using System.Reflection;
using Doment.Core;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Protocol.Secure;
using Doment.Simulation;

namespace Doment.Host.Tests;

[Collection(HostGroup.Name)]
public sealed class WireFormatTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(20);
    private static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);
    private static readonly IPEndPoint ClientAddress = new(IPAddress.Parse("10.0.0.2"), 40000);
    private static readonly StreamParameters Stream = new(30, 60, 64, 64, 8000, 8000);

    [Fact]
    public void a2_a_version_0_datagram_in_a_sealed_plaintext_is_rejected_as_version()
    {
        var network = new SimulatedDatagramNetwork();
        using EcdsaDeviceKey hostKey = EcdsaDeviceKey.Generate();
        var devices = new SimulatedPairedDevices();
        IDatagramSocket socket = network.Open(HostAddress);
        using var client = new SecureRawClient(
            network.Open(ClientAddress),
            socket.LocalAddress,
            hostKey.PublicKey,
            SecureHost.ClientKey(0)
        );
        devices.Put(client.Entry);
        using var host = new MediaHost(
            socket,
            new HostSecurity(hostKey, DeviceName.FromText("host"), devices, null),
            SystemClock.Instance,
            null
        );
        Assert.Equal(HostHelloResult.Accepted, client.Handshake(Generous));

        // Magic, version 0, type 1 (Hello), session 1, then frames 10, 30 fps, 64 x 64.
        client.Send([0x44, 0x4D, 0, 1, 0, 0, 0, 1, 0, 0, 0, 10, 0, 30, 0, 64, 0, 64]);

        // The reply to a Probe sent after it shows the host has read it.
        var viewer = new MediaEndpointTests.Viewer(client, Stream);
        viewer.Probe(1, 0);
        Assert.True(viewer.Run(() => viewer.ProbeReplies.Count == 1, Generous), "no ProbeReply arrived");
        Assert.True(host.Stop(Generous));

        List<string> log = host.Log.Texts();
        Assert.DoesNotContain(log, l => l.StartsWith("session ", StringComparison.Ordinal));
        Assert.Contains("rejected version 1", log);

        // Every Doment assembly this test project loads, the protocol's among them.
        Assembly protocol = typeof(StreamParameters).Assembly;
        List<Type> types =
        [
            .. AppDomain
                .CurrentDomain.GetAssemblies()
                .Append(protocol)
                .Distinct()
                .Where(a => a.GetName().Name!.StartsWith("Doment.", StringComparison.Ordinal))
                .SelectMany(a => a.GetTypes()),
        ];
        Assert.DoesNotContain(types, t => t.Namespace is { } name && name.Split('.') is ["Doment", "Protocol", "Skeleton", ..]);
        foreach (string name in new[] { "EndReason", "BusyReason", "StreamParameters", "MediaIdentifiers", "MediaRejection" })
        {
            Assert.NotNull(protocol.GetType($"Doment.Protocol.Media.{name}"));
        }

        Assert.Equal("control-timeout", EndReason.ControlTimeout.Identifier());
    }
}
