using System.Diagnostics;
using System.Net;
using Doment.Core;
using Doment.Core.TestStream;
using Doment.Core.Transport;
using Doment.Protocol.Media;
using Doment.Simulation;

namespace Doment.Client.Tests;

[Collection(ClientGroup.Name)]
public sealed class WireFormatTests
{
    private const int RecordHeaderBytes = 3;
    private static readonly IPEndPoint HostAddress = new(IPAddress.Parse("10.0.0.1"), 7000);
    private static readonly IPEndPoint ClientAddress = new(IPAddress.Parse("10.0.0.2"), 40000);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(20);

    [Fact]
    public void a2_a_version_0_accept_is_rejected_as_version()
    {
        var parameters = new StreamParameters(30, 60, 64, 64, 8000, 8000);
        var network = new SimulatedDatagramNetwork();
        var keys = new PairedKeys();
        using var raw = new SecureRawHost(network.Open(HostAddress), ClientAddress.Serialize(), keys.Host);
        raw.ServeMedia();
        using IDatagramSocket clientSocket = network.Open(ClientAddress);
        var media = new SimulatedMedia(parameters);
        var session = new ClientSession(
            clientSocket,
            HostAddress,
            parameters,
            new VerifyingSink(SinkChecks.Integrity),
            media.Decoder,
            media.Presenter,
            media.Options,
            SystemClock.Instance,
            TimeSpan.FromSeconds(30),
            keys.ClientSecurity()
        );
        ClientResult? result = null;
        var client = new Thread(() => result = session.Run(CancellationToken.None)) { IsBackground = true };
        client.Start();
        var buffer = new byte[MediaLimits.MaxPlaintext];
        Assert.True(Request(raw, buffer), "the client sent no StreamRequest");

        // Magic, version 0, type 2 (Accept), session 1, then frames 30, 60 fps, 64 x 64: what a version-0 host
        // answered a Hello with.
        raw.Sealed([0x44, 0x4D, 0, 2, 0, 0, 0, 1, 0, 0, 0, 30, 0, 60, 0, 64, 0, 64]);

        // The busy answer that follows it ends the client, so its result holds what it counted before.
        int n = MediaWriter.WriteRecord(buffer, RecordKind.StreamBusy, BusyReason.Busy);
        raw.SendRecord(RecordKind.StreamBusy, buffer.AsSpan(RecordHeaderBytes, n - RecordHeaderBytes));
        var watch = Stopwatch.StartNew();
        while (client.IsAlive && watch.Elapsed < Generous)
        {
            raw.TryReceiveMedia(TimeSpan.FromMilliseconds(20), out _);
        }

        Assert.True(client.Join(Generous), "the client did not end");
        Assert.NotNull(result);
        Assert.False(result.Accepted);
        Assert.Equal(BusyReason.Busy, result.Busy);
        Assert.Equal([new KeyValuePair<string, long>("version", 1)], result.Rejected);
    }

    private static bool Request(SecureRawHost raw, byte[] buffer)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < Generous)
        {
            if (
                raw.TryReceiveMedia(TimeSpan.FromMilliseconds(20), out MediaMessage message)
                && message.Type == MediaType.Control
                && raw.Control.TryTakeRecord(buffer, out RecordKind kind, out _)
            )
            {
                return kind == RecordKind.StreamRequest;
            }
        }

        return false;
    }
}
