using System.Net;
using Doment.Protocol.Media;

namespace Doment.Host.Tests;

/// <summary>Acceptance tests of the media sources spec on the host, against a scripted client.</summary>
[Collection(HostGroup.Name)]
public sealed class MediaSourcesHostAcceptance
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);
    private static readonly IPEndPoint ClientAddress = new(IPAddress.Parse("10.0.0.2"), 40000);

    [Fact]
    public void a15_side_bounds_grant_2560x1440()
    {
        var request = new StreamParameters(30, 60, 2560, 1440, 8000, 8000);
        using var host = new HostHarness(HostHarness.Simulated());
        using var client = host.Client(ClientAddress);

        client.Hello(request);

        Received accept = client.WaitFor(r => r.Kind == RecordKind.StreamAccept, Generous);
        Assert.Equal(request, accept.Parameters);
    }

    [Theory]
    [InlineData(7681, 1440)]
    [InlineData(2560, 7681)]
    public void a15_side_bounds_refuse_7681(int width, int height)
    {
        using var host = new HostHarness(HostHarness.Simulated());
        using var client = host.Client(ClientAddress);

        client.Hello(new StreamParameters(30, 60, (ushort)width, (ushort)height, 8000, 8000));

        Assert.Equal(BusyReason.OutOfRange, client.WaitFor(r => r.Kind == RecordKind.StreamBusy, Generous).Busy);
        host.Log.WaitLine(l => l == "busy 2 peer 10.0.0.2:40000", Generous);
        Assert.Equal(0, host.LinksCreated);
    }
}
