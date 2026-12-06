using Doment.Core.Seams;
using Doment.Protocol.Media;

namespace Doment.Core.Transport;

public sealed class RecoveryResponder
{
    private const int NewestFrames = 16;
    private const uint NoFrame = 0xFFFF_FFFF;

    private readonly uint[] _encoded = new uint[NewestFrames];
    private readonly long _keyWindow;

    private int _encodedCount;
    private int _encodedNext;
    private bool _anyEncoded;
    private bool _anyKey;
    private long _lastKeyAt;

    private bool _wanted;
    private uint _wantedLoss;
    private uint _wantedReference;

    private bool _requested;
    private uint _requestNumber;
    private bool _answered;
    private uint _lastAnswer;

    public RecoveryResponder(long frequency)
    {
        _keyWindow = frequency / 2;
    }

    public long KeyFrames { get; private set; }

    public long RecoveryFrames { get; private set; }

    public void Encoded(uint frame, FrameKind kind, uint reference, uint requestNumber, long now)
    {
        if (_anyEncoded)
        {
            if (kind == FrameKind.Key)
            {
                KeyFrames++;
            }
            else if (kind == FrameKind.Recovery)
            {
                RecoveryFrames++;
            }
        }
        _anyEncoded = true;
        _encoded[_encodedNext] = frame;
        _encodedNext = (_encodedNext + 1) % NewestFrames;
        _encodedCount = Math.Min(_encodedCount + 1, NewestFrames);
        if (kind == FrameKind.Key)
        {
            _anyKey = true;
            _lastKeyAt = now;
        }
        if (_requested && requestNumber >= _requestNumber)
        {
            _requested = false;
            // A delta frame from an encoder that read the request answers nothing: the next Recover asks again.
            if (kind != FrameKind.Delta)
            {
                _answered = true;
                _lastAnswer = frame;
            }
        }
    }

    public void OnRecover(in MediaMessage recover, long now)
    {
        uint loss = recover.FirstUndecodable;
        uint decoded = recover.NewestDecoded;
        uint declared = recover.NewestDeclared;
        if (decoded != NoFrame)
        {
            OnNewestDecoded(decoded, now);
            if (decoded >= loss)
            {
                return;
            }
        }
        if (_requested)
        {
            return;
        }
        if (_answered && loss <= _lastAnswer)
        {
            bool arriving = declared < _lastAnswer;
            bool arrived = decoded != NoFrame && decoded >= _lastAnswer;
            if (arriving || arrived)
            {
                return;
            }
        }
        _wanted = true;
        _wantedLoss = loss;
        _wantedReference = decoded;
    }

    public void OnNewestDecoded(uint? frame, long now)
    {
        if (_wanted && frame is { } decoded && decoded >= _wantedLoss)
        {
            _wanted = false;
        }
    }

    public bool TryTakeRequest(long now, uint number, out EncoderRequest request)
    {
        request = default;
        if (!_wanted)
        {
            return false;
        }
        bool key = !IsRecent(_wantedReference);
        if (key && _anyKey && now - _lastKeyAt < _keyWindow)
        {
            return false;
        }
        request = new EncoderRequest(number, null, null, key ? null : _wantedReference, key);
        _wanted = false;
        _requested = true;
        _requestNumber = number;
        return true;
    }

    private bool IsRecent(uint frame) => frame != NoFrame && _encoded.AsSpan(0, _encodedCount).Contains(frame);
}
