namespace Doment.Core.Seams;

public enum FrameKind : byte
{
    Delta,
    Key,
    Recovery,
}

public readonly record struct EncoderRequest(uint Number, int? TargetKbps, int? Skip, uint? RecoverFrom, bool KeyFrame);

public readonly record struct FrameDirective(int TargetKbps, bool KeyFrame, uint? RecoverFrom);

public readonly record struct EncodedFrame(int Written, FrameKind Kind, uint Reference);

public interface IRequestEncoder : IVideoEncoder
{
    CodecStatus Encode(in CapturedFrame frame, in FrameDirective directive, Span<byte> destination, out EncodedFrame encoded);
}

// The requests the host has made and no frame has used yet (spec section 4). The host's thread merges and the
// encoder's thread reads, so every member takes the one lock.
public sealed class EncoderRequests
{
    // A monitor, not a Lock: a Lock's first contended entry allocates its wait event on the waiting thread, which may
    // be in its steady state by then.
    private readonly object _gate = new();

    private uint _number;
    private int _targetKbps;
    private int _skip;
    private bool _keyFrame;
    private uint? _recoverFrom;

    // A frame uses only what was pending when its directive was read: a request merged while the frame was being
    // encoded stays for the next one. A second key-frame request while one is pending is the exception: the key frame
    // in the encoder is newer than any frame the client can have lost, so it answers both.
    private long _merges;
    private long _keyFrameMerge;
    private long _recoverFromMerge;
    private long _directiveMerge;

    public void Merge(in EncoderRequest request)
    {
        lock (_gate)
        {
            _merges++;
            _number = request.Number;
            if (request.TargetKbps is { } targetKbps)
            {
                _targetKbps = targetKbps;
            }
            if (request.Skip is { } skip)
            {
                _skip = skip;
            }
            if (request.KeyFrame)
            {
                if (!_keyFrame)
                {
                    _keyFrame = true;
                    _keyFrameMerge = _merges;
                }
                _recoverFrom = null;
            }
            else if (request.RecoverFrom is { } recoverFrom && !_keyFrame)
            {
                _recoverFrom = recoverFrom;
                _recoverFromMerge = _merges;
            }
        }
    }

    public bool TrySkip(out uint requestNumber)
    {
        lock (_gate)
        {
            requestNumber = _number;
            if (_skip <= 0)
            {
                return false;
            }
            _skip--;
            return true;
        }
    }

    // A target of 0 means none was requested.
    public FrameDirective Directive(out uint requestNumber)
    {
        lock (_gate)
        {
            requestNumber = _number;
            _directiveMerge = _merges;
            return new FrameDirective(_targetKbps, _keyFrame, _recoverFrom);
        }
    }

    public void Used(FrameKind kind)
    {
        lock (_gate)
        {
            if (kind == FrameKind.Delta)
            {
                return;
            }
            if (kind == FrameKind.Key && _keyFrameMerge <= _directiveMerge)
            {
                _keyFrame = false;
            }
            if (_recoverFromMerge <= _directiveMerge)
            {
                _recoverFrom = null;
            }
        }
    }
}
