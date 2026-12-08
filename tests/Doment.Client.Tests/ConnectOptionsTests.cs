using System.Net;
using Doment.Protocol.Media;

namespace Doment.Client.Tests;

[Collection(ClientGroup.Name)]
public sealed class ConnectOptionsTests
{
    private const string Host = "127.0.0.1:9000";

    [Theory]
    [InlineData("--frames 432000", true)]
    [InlineData("--frames 432001", false)]
    [InlineData("--frames 600 --bitrate 500", true)]
    [InlineData("--frames 600 --bitrate 499", false)]
    [InlineData("--frames 600 --max-bitrate 100000", true)]
    [InlineData("--frames 600 --max-bitrate 100001", false)]
    [InlineData("--frames 600 --bitrate 20000 --max-bitrate 20000", true)]
    [InlineData("--frames 600 --bitrate 30000 --max-bitrate 20000", false)]
    [InlineData("--frames 600 --fixed-bitrate 20000 --bitrate 8000", false)]
    [InlineData("--frames 600 --bitrate 8000 --fixed-bitrate 20000", false)]
    [InlineData("--frames 600 --fixed-bitrate 20000 --max-bitrate 50000", false)]
    [InlineData("--frames 600 --max-bitrate 50000 --fixed-bitrate 20000", false)]
    [InlineData("--frames 600 --fixed-bitrate 499", false)]
    [InlineData("--frames 600 --fixed-bitrate 100001", false)]
    [InlineData("--frames 600 --transport quic", false)]
    [InlineData("--frames 600 --transport", false)]
    [InlineData("--frames 600 --transport udp --transport tcp", false)]
    [InlineData("--frames 600 --bitrate 8000 --bitrate 8000", false)]
    [InlineData("--fps 60", false)]
    [InlineData("--frames 600 --duration 30", false)]
    [InlineData("--frames 600 --frames 600", false)]
    [InlineData("--frames 600 --size 0x72", false)]
    [InlineData("--frames 600 --report-frames", false)]
    public void a26_frames_432000_is_accepted_and_432001_is_a_usage_error(string arguments, bool parses)
    {
        Assert.Equal(parses, ConnectOptions.TryParse(Arguments(arguments), out ConnectOptions? options));
        Assert.Equal(parses, options is not null);
    }

    [Fact]
    public void The_largest_run_parses_with_its_frame_count()
    {
        Assert.Equal(432000u, Parse("--frames 432000").Frames);
    }

    [Theory]
    [InlineData("--frames 600 --transport auto", ClientTransportChoice.Auto)]
    [InlineData("--frames 600 --transport udp", ClientTransportChoice.Udp)]
    [InlineData("--frames 600 --transport tcp", ClientTransportChoice.Tcp)]
    public void Transport_names_parse_to_their_choice(string arguments, ClientTransportChoice transport)
    {
        Assert.Equal(transport, Parse(arguments).Transport);
    }

    [Fact]
    public void Without_the_new_options_the_defaults_hold()
    {
        ConnectOptions options = Parse("--frames 600");

        Assert.Equal(20000u, options.BitrateKbps);
        Assert.Equal(100000u, options.MaxBitrateKbps);
        Assert.False(options.Fixed);
        Assert.Equal(ClientTransportChoice.Auto, options.Transport);
        Assert.Equal(new StreamParameters(600, 60, 64, 64, 20000, 100000, false), options.Parameters);
    }

    [Fact]
    public void Bitrate_options_reach_the_stream_parameters()
    {
        ConnectOptions options = Parse("--frames 600 --bitrate 8000 --max-bitrate 9000");

        Assert.Equal(8000u, options.BitrateKbps);
        Assert.Equal(9000u, options.MaxBitrateKbps);
        Assert.False(options.Fixed);
        Assert.Equal(new StreamParameters(600, 60, 64, 64, 8000, 9000, false), options.Parameters);
    }

    [Fact]
    public void A_fixed_bitrate_sets_the_bitrate_and_the_mode()
    {
        ConnectOptions options = Parse("--frames 600 --fixed-bitrate 20000");

        Assert.Equal(20000u, options.BitrateKbps);
        Assert.Equal(20000u, options.MaxBitrateKbps);
        Assert.True(options.Fixed);
        Assert.True(options.Parameters.Fixed);
        Assert.True(options.Parameters.InBounds);
    }

    [Fact]
    public void Frames_give_a_frame_count_and_no_duration()
    {
        ConnectOptions options = Parse("--frames 600");

        Assert.Equal(600u, options.Frames);
        Assert.Null(options.Duration);
        Assert.Equal(TimeSpan.FromSeconds(20), options.Timeout);
    }

    [Fact]
    public void A_duration_gives_its_seconds_and_the_frames_they_hold()
    {
        ConnectOptions options = Parse("--duration 30");

        Assert.Equal(30u, options.Duration);
        Assert.Equal(1800u, options.Frames);
    }

    [Fact]
    public void Every_earlier_option_keeps_its_value()
    {
        ConnectOptions options = Parse(
            "--frames 600 --fps 60 --size 128x72 --timeout 5 --refresh 144 --deadline-ms 20 --decode-ms 2 --report r.json --report-frames --state-dir d --host ABCD-EFGH-IJKL-MNOP"
        );

        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 9000), options.Host);
        Assert.Equal(new StreamParameters(600, 60, 128, 72), options.Parameters);
        Assert.Equal(TimeSpan.FromSeconds(5), options.Timeout);
        Assert.Equal(144, options.RefreshHz);
        Assert.Equal(20, options.DeadlineMs);
        Assert.Equal(2, options.DecodeMs);
        Assert.Equal("r.json", options.Report);
        Assert.True(options.ReportFrames);
        Assert.Equal("d", options.StateDir);
        Assert.Equal("ABCD-EFGH-IJKL-MNOP", options.HostId);
    }

    [Theory]
    [InlineData("127.0.0.1:9000", true)]
    [InlineData("127.0.0.1:0", false)]
    [InlineData("127.0.1:9000", false)]
    [InlineData("localhost:9000", false)]
    [InlineData("127.0.0.1", false)]
    public void A_host_is_a_dotted_quad_and_a_port(string text, bool parses)
    {
        Assert.Equal(parses, ConnectOptions.TryParseHost(text, out IPEndPoint? host));
        Assert.Equal(parses ? new IPEndPoint(IPAddress.Loopback, 9000) : null, host);
    }

    [Fact]
    public void Arguments_without_a_host_are_rejected()
    {
        Assert.False(ConnectOptions.TryParse([], out _));
        Assert.False(ConnectOptions.TryParse(["--frames", "600"], out _));
    }

    private static string[] Arguments(string options) => [Host, .. options.Split(' ')];

    private static ConnectOptions Parse(string options)
    {
        Assert.True(ConnectOptions.TryParse(Arguments(options), out ConnectOptions? parsed), options);
        return parsed;
    }
}
