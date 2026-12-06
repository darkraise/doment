using System.Diagnostics;
using System.Net.Sockets;
using Doment.Platform.Linux;

namespace Doment.Platform.Linux.Tests;

public sealed class PeerCredentialsTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("doment-peer-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void ReportsPeerUid()
    {
        var endpoint = new UnixDomainSocketEndPoint(Path.Combine(root, "s.sock"));
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(endpoint);
        listener.Listen(1);
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        client.Connect(endpoint);
        using Socket accepted = listener.Accept();

        Assert.True(PeerCredentials.TryGetUid(accepted, out uint uid));
        Assert.Equal(PeerCredentials.EffectiveUid, uid);
        Assert.Equal(IdU(), PeerCredentials.EffectiveUid);

        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        Assert.False(PeerCredentials.TryGetUid(udp, out _));
        using var unconnected = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        Assert.False(PeerCredentials.TryGetUid(unconnected, out _));
    }

    [Theory]
    [InlineData(0u, 1000u, true)]
    [InlineData(1000u, 1000u, true)]
    [InlineData(0u, 0u, true)]
    [InlineData(1001u, 1000u, false)]
    [InlineData(65534u, 1000u, false)]
    [InlineData(1000u, 0u, false)]
    [InlineData(0xE8030000u, 1000u, false)]
    public void AllowsOnlyRootAndTheOwnUid(uint peer, uint effective, bool allowed) =>
        Assert.Equal(allowed, PeerCredentials.IsAllowedPeer(peer, effective));

    private static uint IdU()
    {
        using var process = Process.Start(
            new ProcessStartInfo("id", "-u") { RedirectStandardOutput = true, UseShellExecute = false }
        )!;
        string output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(10_000), "id -u did not exit");
        return uint.Parse(output.Trim(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
