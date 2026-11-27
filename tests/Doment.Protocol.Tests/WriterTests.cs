using Doment.Protocol.Skeleton;

namespace Doment.Protocol.Tests;

public sealed class WriterTests
{
    private const uint Session = 0xA1B2C3D4;
    private static readonly StreamParameters Requested = new(1234, 60, 64, 48);

    [Fact]
    public void EachMessageRoundTrips()
    {
        var buffer = new byte[SkeletonLimits.MaxDatagram];

        int n = SkeletonWriter.WriteHello(buffer, Session, Requested);
        Assert.Equal(18, n);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(buffer.AsSpan(0, n), out var hello));
        Assert.Equal(MessageType.Hello, hello.Type);
        Assert.Equal(Session, hello.Session);
        Assert.Equal(Requested, hello.Parameters);

        n = SkeletonWriter.WriteAccept(buffer, Session, Requested);
        Assert.Equal(18, n);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(buffer.AsSpan(0, n), out var accept));
        Assert.Equal(MessageType.Accept, accept.Type);
        Assert.Equal(Session, accept.Session);
        Assert.Equal(Requested, accept.Parameters);

        n = SkeletonWriter.WriteBusy(buffer, Session, BusyReason.CaptureUnavailable);
        Assert.Equal(9, n);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(buffer.AsSpan(0, n), out var busy));
        Assert.Equal(MessageType.Busy, busy.Type);
        Assert.Equal(Session, busy.Session);
        Assert.Equal(BusyReason.CaptureUnavailable, busy.Busy);

        var payload = new byte[1181 - SkeletonLimits.MaxPayload];
        payload[0] = 0x5A;
        n = SkeletonWriter.WriteFragment(buffer, Session, 77, 1181, 1, 2, payload);
        Assert.Equal(20 + payload.Length, n);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(buffer.AsSpan(0, n), out var fragment));
        Assert.Equal(MessageType.Fragment, fragment.Type);
        Assert.Equal(Session, fragment.Session);
        Assert.Equal(77u, fragment.FrameNumber);
        Assert.Equal(1181u, fragment.FrameLength);
        Assert.Equal((ushort)1, fragment.FragmentIndex);
        Assert.Equal((ushort)2, fragment.FragmentCount);
        Assert.Equal(payload, fragment.Payload.ToArray());

        n = SkeletonWriter.WriteEnd(buffer, Session, 1200, 3, EndReason.CaptureStalled);
        Assert.Equal(17, n);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(buffer.AsSpan(0, n), out var end));
        Assert.Equal(MessageType.End, end.Type);
        Assert.Equal(Session, end.Session);
        Assert.Equal(1200u, end.FramesSent);
        Assert.Equal(3u, end.RingDrops);
        Assert.Equal(EndReason.CaptureStalled, end.End);

        n = SkeletonWriter.WriteBye(buffer, Session);
        Assert.Equal(8, n);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(buffer.AsSpan(0, n), out var bye));
        Assert.Equal(MessageType.Bye, bye.Type);
        Assert.Equal(Session, bye.Session);

        n = SkeletonWriter.WriteKeepalive(buffer, Session);
        Assert.Equal(8, n);
        Assert.Equal(Rejection.None, SkeletonParser.Parse(buffer.AsSpan(0, n), out var keepalive));
        Assert.Equal(MessageType.Keepalive, keepalive.Type);
        Assert.Equal(Session, keepalive.Session);
    }

    [Fact]
    public void FieldsAreBigEndian()
    {
        var buffer = new byte[18];

        int n = SkeletonWriter.WriteHello(buffer, 0x01020304, new(5, 60, 64, 64));

        Assert.Equal(18, n);
        Assert.Equal(Convert.FromHexString("444D0001010203040000000500" + "3C00400040"), buffer);
    }

    [Fact]
    public void ShortSpanIsTheCallersBug()
    {
        var buffer = new byte[17];

        Assert.Throws<ArgumentException>(() => SkeletonWriter.WriteHello(buffer, Session, Requested));
    }
}
