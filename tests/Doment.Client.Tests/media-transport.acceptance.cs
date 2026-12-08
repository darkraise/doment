using Doment.Protocol.Media;

namespace Doment.Client.Tests;

[Collection(ClientGroup.Name)]
public sealed class MediaTransportClientAcceptance
{
    [Theory]
    [InlineData("1", true)]
    [InlineData("216000", true)]
    [InlineData("432000", true)]
    [InlineData("432001", false)]
    [InlineData("500000", false)]
    [InlineData("0", false)]
    [InlineData("4294967295", false)]
    public void A26_connect_accepts_frames_up_to_432000_and_refuses_more(string frames, bool accepted)
    {
        bool parsed = ConnectOptions.TryParse(["127.0.0.1:9000", "--frames", frames], out ConnectOptions? options);

        Assert.Equal(accepted, parsed);
        if (accepted)
        {
            Assert.Equal(uint.Parse(frames, System.Globalization.CultureInfo.InvariantCulture), options!.Frames);
        }
    }

    [Fact]
    public void A26_a_216000_frame_request_is_in_bounds_and_432001_is_not()
    {
        Assert.True(new StreamParameters(216_000, 120, 256, 256).InBounds);
        Assert.True(new StreamParameters(432_000, 120, 256, 256).InBounds);
        Assert.False(new StreamParameters(432_001, 120, 256, 256).InBounds);
        Assert.False(new StreamParameters(0, 120, 256, 256).InBounds);
    }
}
