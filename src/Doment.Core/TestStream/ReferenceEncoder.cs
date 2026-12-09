using System.Buffers.Binary;
using System.Numerics;
using Doment.Core.Seams;
using Doment.Core.Timing;
using Doment.Core.Transport;

namespace Doment.Core.TestStream;

public sealed class ReferenceEncoder(IMonotonicClock clock, TimeSpan processing, IFrameSizes sizes) : IRequestEncoder
{
    internal const int KeyFrameFactor = 4;
    private const int DefaultTargetKbps = 20_000;
    private const int MinFramesPerSecond = 10;

    private readonly long _processingTicks = Timeouts.Ticks(processing, clock.Frequency);
    private bool _started;
    private int _framesPerSecond;
    private int _targetKbps = DefaultTargetKbps;
    private bool _anyEncoded;
    private uint _previous;

    public ReferenceEncoder(IMonotonicClock clock, TimeSpan processing)
        : this(clock, processing, new ConstantSizes()) { }

    public EncoderCapabilities Capabilities { get; } = new(7680, 7680, 120);

    public CodecStatus Start(VideoFormat format)
    {
        if (
            format.Width < 1
            || format.Height < 1
            || format.FramesPerSecond < MinFramesPerSecond
            || format.Width > Capabilities.MaxWidth
            || format.Height > Capabilities.MaxHeight
            || format.FramesPerSecond > Capabilities.MaxFramesPerSecond
        )
        {
            return CodecStatus.Unsupported;
        }

        _framesPerSecond = format.FramesPerSecond;
        _targetKbps = DefaultTargetKbps;
        _anyEncoded = false;
        _started = true;
        return CodecStatus.Ok;
    }

    public CodecStatus Encode(in CapturedFrame frame, Span<byte> destination, out int written)
    {
        CodecStatus status = Encode(frame, default, destination, out EncodedFrame encoded);
        written = encoded.Written;
        return status;
    }

    public CodecStatus Encode(
        in CapturedFrame frame,
        in FrameDirective directive,
        Span<byte> destination,
        out EncodedFrame encoded
    )
    {
        encoded = default;
        long began = clock.Now;
        if (!_started)
        {
            return CodecStatus.Unavailable;
        }

        if (directive.TargetKbps > 0)
        {
            _targetKbps = directive.TargetKbps;
        }
        uint number = (uint)frame.Sequence;
        FrameKind kind = FrameKind.Delta;
        uint reference = _previous;
        if (!_anyEncoded || directive.KeyFrame || directive.RecoverFrom >= number)
        {
            kind = FrameKind.Key;
            reference = number;
        }
        else if (directive.RecoverFrom is { } recoverFrom)
        {
            kind = FrameKind.Recovery;
            reference = recoverFrom;
        }

        // The upper bound is the key frame at the current target, which never exceeds the host's ring slot (sized at
        // the granted maximum), so a destination the host leased always fits.
        int budget = (int)(_targetKbps * 125L / _framesPerSecond);
        int bytes = Math.Clamp(
            sizes.Next(kind, budget),
            ReferenceFrames.HeaderBytes,
            KeyFrameFactor * Math.Max(ReferenceFrames.HeaderBytes, budget)
        );
        if (destination.Length < bytes)
        {
            return CodecStatus.Unsupported;
        }

        clock.WaitUntil(began + _processingTicks, CancellationToken.None);
        ReferenceFrames.Write(
            number,
            reference,
            kind,
            Nanoseconds.FromTicks(frame.Timestamp, clock.Frequency),
            destination[..bytes]
        );
        _anyEncoded = true;
        _previous = number;
        encoded = new EncodedFrame(bytes, kind, reference);
        return CodecStatus.Ok;
    }

    public void Stop() => _started = false;

    public void Dispose() => _started = false;
}

// A frame is a 24-byte header (magic D R, frame u32, reference u32, kind u8, total size u32, format version u8 = 1,
// capture instant i64 in nanoseconds) and then SplitMix64 output. The generator is seeded by the frame number and then
// by the reference, kind and capture instant, so a change to any of those header fields changes the content a reader
// expects.
public static class ReferenceFrames
{
    public const int HeaderBytes = 24;
    public const byte Version = 1;

    public static void Write(uint frame, uint reference, FrameKind kind, Span<byte> destination) =>
        Write(frame, reference, kind, 0, destination);

    public static void Write(uint frame, uint reference, FrameKind kind, long captureNs, Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(destination.Length, HeaderBytes);
        destination[0] = (byte)'D';
        destination[1] = (byte)'R';
        BinaryPrimitives.WriteUInt32BigEndian(destination[2..], frame);
        BinaryPrimitives.WriteUInt32BigEndian(destination[6..], reference);
        destination[10] = (byte)kind;
        BinaryPrimitives.WriteUInt32BigEndian(destination[11..], (uint)destination.Length);
        destination[15] = Version;
        BinaryPrimitives.WriteInt64BigEndian(destination[16..], captureNs);

        ulong state = Seed(frame, reference, kind, captureNs);
        Span<byte> content = destination[HeaderBytes..];
        while (content.Length >= sizeof(ulong))
        {
            BinaryPrimitives.WriteUInt64BigEndian(content, Next(ref state));
            content = content[sizeof(ulong)..];
        }
        ulong last = Next(ref state);
        for (int i = 0; i < content.Length; i++)
        {
            content[i] = (byte)(last >> (56 - 8 * i));
        }
    }

    // False only when the bytes are shorter than a header or do not start with the magic; every other field is
    // returned as written, for the caller to check.
    public static bool TryReadHeader(ReadOnlySpan<byte> bytes, out FrameHeader header)
    {
        header = default;
        if (bytes.Length < HeaderBytes || bytes[0] != (byte)'D' || bytes[1] != (byte)'R')
        {
            return false;
        }

        header = new FrameHeader(
            BinaryPrimitives.ReadUInt32BigEndian(bytes[2..]),
            BinaryPrimitives.ReadUInt32BigEndian(bytes[6..]),
            (FrameKind)bytes[10],
            BinaryPrimitives.ReadUInt32BigEndian(bytes[11..]),
            bytes[15],
            BinaryPrimitives.ReadInt64BigEndian(bytes[16..])
        );
        return true;
    }

    public static bool ContentMatches(in FrameHeader header, ReadOnlySpan<byte> bytes) =>
        ContentMatches(header, bytes, out _, out _);

    // On a mismatch, expected and actual are the first content byte that differs and the byte the frame holds there.
    internal static bool ContentMatches(in FrameHeader header, ReadOnlySpan<byte> bytes, out byte expected, out byte actual)
    {
        expected = 0;
        actual = 0;
        if (bytes.Length < HeaderBytes)
        {
            return false;
        }

        ulong state = Seed(header.Frame, header.Reference, header.Kind, header.CaptureNs);
        ReadOnlySpan<byte> content = bytes[HeaderBytes..];
        while (content.Length >= sizeof(ulong))
        {
            ulong wanted = Next(ref state);
            ulong held = BinaryPrimitives.ReadUInt64BigEndian(content);
            if (held != wanted)
            {
                int shift = 56 - 8 * (BitOperations.LeadingZeroCount(held ^ wanted) / 8);
                expected = (byte)(wanted >> shift);
                actual = (byte)(held >> shift);
                return false;
            }
            content = content[sizeof(ulong)..];
        }
        ulong last = Next(ref state);
        for (int i = 0; i < content.Length; i++)
        {
            byte wanted = (byte)(last >> (56 - 8 * i));
            if (content[i] != wanted)
            {
                expected = wanted;
                actual = content[i];
                return false;
            }
        }
        return true;
    }

    public static bool Verify(uint frame, ReadOnlySpan<byte> bytes) =>
        TryReadHeader(bytes, out FrameHeader header)
        && header.Frame == frame
        && header.Kind <= FrameKind.Recovery
        && header.TotalSize == (uint)bytes.Length
        && header.Version == Version
        && ContentMatches(header, bytes);

    private static ulong Seed(uint frame, uint reference, FrameKind kind, long captureNs)
    {
        ulong state = frame;
        ulong capture = (ulong)captureNs;
        return Next(ref state) ^ ((ulong)reference << 8 | (byte)kind) ^ Next(ref capture);
    }

    private static ulong Next(ref ulong state)
    {
        ulong z = state += 0x9E3779B97F4A7C15;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
        return z ^ (z >> 31);
    }
}

public readonly record struct FrameHeader(
    uint Frame,
    uint Reference,
    FrameKind Kind,
    uint TotalSize,
    byte Version,
    long CaptureNs
);
