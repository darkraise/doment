using Doment.Core.Seams;
using Doment.Core.Transport;

namespace Doment.Core.TestStream;

public enum SinkChecks
{
    All,
    Integrity,
}

public readonly record struct SinkRefusal(uint Frame, string Rule, long Expected, long Actual);

// Checks each frame in the order the client decodes it: integrity, then (with SinkChecks.All) order and timing. The
// first step that fails names the verdict and the rule. A refused frame changes no ordering or timing state.
public sealed class VerifyingSink(SinkChecks checks) : IFrameSink
{
    private const int Window = 64;
    private const long Tolerance = 1_000;
    private const long Second = 1_000_000_000;

    private readonly uint[] _frames = new uint[Window];
    private readonly long[] _captures = new long[Window];
    private int _count;
    private int _next;
    private int _framesPerSecond;
    private uint _firstFrame;
    private long _firstCapture;

    public SinkChecks Checks => checks;

    public long Verified { get; private set; }

    public long Corrupt { get; private set; }

    public long OrderBroken { get; private set; }

    public long TimingBroken { get; private set; }

    public SinkRefusal? FirstRefusal { get; private set; }

    public void Start(int framesPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(framesPerSecond, 1);
        _framesPerSecond = framesPerSecond;
        _count = 0;
        _next = 0;
    }

    public FrameVerdict Frame(uint frameNumber, ReadOnlySpan<byte> bytes)
    {
        if (!ReferenceFrames.TryReadHeader(bytes, out FrameHeader header))
        {
            return bytes.Length < ReferenceFrames.HeaderBytes
                ? Refuse(FrameVerdict.Corrupt, frameNumber, "size", ReferenceFrames.HeaderBytes, bytes.Length)
                : Refuse(FrameVerdict.Corrupt, frameNumber, "magic", 'D' << 8 | 'R', bytes[0] << 8 | bytes[1]);
        }
        if (header.Frame != frameNumber)
        {
            return Refuse(FrameVerdict.Corrupt, frameNumber, "frame", frameNumber, header.Frame);
        }
        if (header.Version != ReferenceFrames.Version)
        {
            return Refuse(FrameVerdict.Corrupt, frameNumber, "version", ReferenceFrames.Version, header.Version);
        }
        if (header.Kind > FrameKind.Recovery)
        {
            return Refuse(FrameVerdict.Corrupt, frameNumber, "kind", (long)FrameKind.Recovery, (long)header.Kind);
        }
        if (header.TotalSize != (uint)bytes.Length)
        {
            return Refuse(FrameVerdict.Corrupt, frameNumber, "size", bytes.Length, header.TotalSize);
        }
        if (!ReferenceFrames.ContentMatches(header, bytes, out byte expected, out byte actual))
        {
            return Refuse(FrameVerdict.Corrupt, frameNumber, "content", expected, actual);
        }

        if (checks == SinkChecks.All)
        {
            if (_framesPerSecond == 0)
            {
                throw new InvalidOperationException("the verifying sink checks order and timing only after Start");
            }
            FrameVerdict order = Order(header);
            if (order != FrameVerdict.Ok)
            {
                return order;
            }
            FrameVerdict timing = Timing(header);
            if (timing != FrameVerdict.Ok)
            {
                return timing;
            }
        }

        if (_count == 0)
        {
            _firstFrame = header.Frame;
            _firstCapture = header.CaptureNs;
        }
        _frames[_next] = header.Frame;
        _captures[_next] = header.CaptureNs;
        _next = (_next + 1) % Window;
        _count = Math.Min(_count + 1, Window);
        Verified++;
        return FrameVerdict.Ok;
    }

    public bool TryCaptureNs(uint frame, out long captureNs)
    {
        for (int i = 0; i < _count; i++)
        {
            if (_frames[i] == frame)
            {
                captureNs = _captures[i];
                return true;
            }
        }
        captureNs = 0;
        return false;
    }

    private FrameVerdict Order(in FrameHeader header)
    {
        if (_count == 0)
        {
            return header.Kind == FrameKind.Key
                ? FrameVerdict.Ok
                : Refuse(FrameVerdict.OrderBroken, header.Frame, "first-key", (long)FrameKind.Key, (long)header.Kind);
        }

        uint last = _frames[Last];
        if (header.Frame <= last)
        {
            return Refuse(FrameVerdict.OrderBroken, header.Frame, "number", last + 1L, header.Frame);
        }
        switch (header.Kind)
        {
            case FrameKind.Key when header.Reference != header.Frame:
                return Refuse(FrameVerdict.OrderBroken, header.Frame, "key-reference", header.Frame, header.Reference);
            case FrameKind.Delta when header.Reference != last:
                return Refuse(FrameVerdict.OrderBroken, header.Frame, "delta-reference", last, header.Reference);
            case FrameKind.Recovery when header.Reference >= header.Frame || !TryCaptureNs(header.Reference, out _):
                uint oldest = _frames[_count < Window ? 0 : _next];
                return Refuse(FrameVerdict.OrderBroken, header.Frame, "recovery-reference", oldest, header.Reference);
            default:
                return FrameVerdict.Ok;
        }
    }

    private FrameVerdict Timing(in FrameHeader header)
    {
        if (_count == 0)
        {
            return FrameVerdict.Ok;
        }

        long previous = _captures[Last];
        if (header.CaptureNs <= previous)
        {
            return Refuse(FrameVerdict.TimingBroken, header.Frame, "capture-order", previous + 1, header.CaptureNs);
        }
        // The host chooses capture instants, so the slot and the offset can leave the long range.
        Int128 grid = (Int128)_firstCapture + (Int128)(header.Frame - _firstFrame) * Second / _framesPerSecond;
        return Int128.Abs(header.CaptureNs - grid) <= Tolerance
            ? FrameVerdict.Ok
            : Refuse(
                FrameVerdict.TimingBroken,
                header.Frame,
                "capture-grid",
                (long)Int128.Clamp(grid, long.MinValue, long.MaxValue),
                header.CaptureNs
            );
    }

    private int Last => (_next + Window - 1) % Window;

    private FrameVerdict Refuse(FrameVerdict verdict, uint frame, string rule, long expected, long actual)
    {
        switch (verdict)
        {
            case FrameVerdict.Corrupt:
                Corrupt++;
                break;
            case FrameVerdict.OrderBroken:
                OrderBroken++;
                break;
            default:
                TimingBroken++;
                break;
        }
        FirstRefusal ??= new SinkRefusal(frame, rule, expected, actual);
        return verdict;
    }
}
