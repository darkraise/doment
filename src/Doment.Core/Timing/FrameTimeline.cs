using Doment.Core.Transport;
using Doment.Protocol.Media;

namespace Doment.Core.Timing;

/// <summary>
/// One preallocated record per frame number (spec sections 5 and 8). The receive thread calls the host-instant,
/// completion and decode methods, the present thread <see cref="Refreshed"/>; <see cref="Summarize"/> runs after both
/// stopped. Refreshes are not stored: a frame keeps only the instants of the refresh that showed it and of the one
/// before, and the running refresh and repeat counts at its showing.
/// </summary>
public sealed class FrameTimeline(uint frames, int deadlineMs)
{
    private readonly long _deadlineNs = deadlineMs * 1_000_000L;
    private readonly bool[] _hasHost = new bool[frames];
    private readonly long[] _capture = new long[frames];
    private readonly long[] _encoded = new long[frames];
    private readonly long[] _sent = new long[frames];
    private readonly bool[] _completed = new bool[frames];
    private readonly long[] _received = new long[frames];
    private readonly bool[] _hasEstimate = new bool[frames];
    private readonly OffsetEstimate[] _estimates = new OffsetEstimate[frames];
    private readonly bool[] _decoded = new bool[frames];
    private readonly long[] _decodedAt = new long[frames];
    private readonly bool[] _decodeFailed = new bool[frames];
    private readonly bool[] _verified = new bool[frames];
    private readonly bool[] _hasInBand = new bool[frames];
    private readonly long[] _inBandCapture = new long[frames];
    private readonly FrameVerdict[] _refusals = new FrameVerdict[frames];
    private readonly bool[] _shown = new bool[frames];
    private readonly long[] _presented = new long[frames];
    private readonly bool[] _hasPrevious = new bool[frames];
    private readonly long[] _previous = new long[frames];
    private readonly long[] _refreshesAtShow = new long[frames];
    private readonly long[] _repeatsAtShow = new long[frames];
    private bool _hasFirstEstimate;
    private OffsetEstimate _firstEstimate;
    private OffsetEstimate? _finalEstimate;
    private long _refreshes;
    private long _repeats;
    private bool _hasLastRefresh;
    private long _lastRefresh;
    private long _verifiedCount;
    private long _corrupt;
    private long _orderBroken;
    private long _timingBroken;

    public void HostInstants(uint frame, long captureNs, long encodedNs, long sentNs)
    {
        if (frame >= frames || _hasHost[frame])
        {
            return;
        }

        _capture[frame] = captureNs;
        _encoded[frame] = encodedNs;
        _sent[frame] = sentNs;
        _hasHost[frame] = true;
    }

    public void Completed(uint frame, long receivedNs, OffsetEstimate? estimate)
    {
        if (frame >= frames)
        {
            return;
        }

        _received[frame] = receivedNs;
        _completed[frame] = true;
        _finalEstimate = estimate ?? _finalEstimate;
        if (estimate is { } value)
        {
            _estimates[frame] = value;
            _hasEstimate[frame] = true;
            if (!_hasFirstEstimate)
            {
                _firstEstimate = value;
                _hasFirstEstimate = true;
            }
        }
    }

    public void Decoded(uint frame, long decodedNs)
    {
        if (frame < frames)
        {
            _decodedAt[frame] = decodedNs;
            _decoded[frame] = true;
        }
    }

    public void DecodeFailed(uint frame)
    {
        if (frame < frames)
        {
            _decodeFailed[frame] = true;
        }
    }

    // The sink passed the frame. The capture instant is the one its header carries, null when it has no header (a test
    // sink that passes any bytes).
    public void Verified(uint frame, long? captureNs)
    {
        _verifiedCount++;
        if (frame < frames)
        {
            _verified[frame] = true;
            _hasInBand[frame] = captureNs is not null;
            _inBandCapture[frame] = captureNs ?? 0;
        }
    }

    // The sink refused the frame: it counts decodeFailed like a frame the decoder failed, and in its verdict's counter.
    public void Refused(uint frame, FrameVerdict verdict)
    {
        switch (verdict)
        {
            case FrameVerdict.Corrupt:
                _corrupt++;
                break;
            case FrameVerdict.OrderBroken:
                _orderBroken++;
                break;
            case FrameVerdict.TimingBroken:
                _timingBroken++;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(verdict), verdict, "not a refusal");
        }

        if (frame < frames)
        {
            _decodeFailed[frame] = true;
            _refusals[frame] = verdict;
        }
    }

    public void Refreshed(long refreshNs, uint frame, bool isNew)
    {
        _refreshes++;
        if (!isNew)
        {
            _repeats++;
        }
        else if (frame < frames && !_shown[frame])
        {
            _shown[frame] = true;
            _presented[frame] = refreshNs;
            _hasPrevious[frame] = _hasLastRefresh;
            _previous[frame] = _lastRefresh;
            _refreshesAtShow[frame] = _refreshes;
            _repeatsAtShow[frame] = _repeats;
        }

        _lastRefresh = refreshNs;
        _hasLastRefresh = true;
    }

    public TimelineSummary Summarize(EndCounts? end, uint requested, long referenceLost = 0)
    {
        var encode = new List<long>();
        var send = new List<long>();
        var receive = new List<long>();
        var decode = new List<long>();
        var present = new List<long>();
        var endToEnd = new List<long>();
        var encodedToReceived = new List<long>();
        var records = new List<FrameRecord>();
        long shown = 0,
            onTime = 0,
            late = 0,
            untimed = 0,
            decodeFailed = 0,
            replaced = 0,
            completed = 0,
            timings = 0,
            captureMismatch = 0;
        long? maxBound = null;
        long firstShowing = long.MaxValue,
            lastShowing = long.MinValue;
        uint first = 0,
            last = 0;

        for (uint f = 0; f < frames; f++)
        {
            if (_hasHost[f])
            {
                timings++;
            }

            if (_completed[f])
            {
                completed++;
            }

            if (_verified[f] && _hasInBand[f] && _hasHost[f] && _inBandCapture[f] != _capture[f])
            {
                captureMismatch++;
            }

            OffsetEstimate? estimate =
                _hasEstimate[f] ? _estimates[f]
                : _completed[f] && _hasFirstEstimate ? _firstEstimate
                : null;
            bool timed = _hasHost[f] && estimate is not null;
            long offset = estimate?.OffsetNs ?? 0;
            if (timed && _completed[f])
            {
                maxBound = Math.Max(maxBound ?? long.MinValue, estimate!.Value.BoundNs);
            }

            string cls;
            if (_shown[f])
            {
                shown++;
                if (_refreshesAtShow[f] < firstShowing)
                {
                    firstShowing = _refreshesAtShow[f];
                    first = f;
                }

                if (_refreshesAtShow[f] > lastShowing)
                {
                    lastShowing = _refreshesAtShow[f];
                    last = f;
                }

                if (!timed)
                {
                    untimed++;
                    cls = "untimed";
                }
                else if (!_hasPrevious[f] || _previous[f] < _capture[f] - offset + _deadlineNs)
                {
                    onTime++;
                    cls = "onTime";
                }
                else
                {
                    late++;
                    cls = "late";
                }

                if (timed && _completed[f] && _decoded[f])
                {
                    long capture = _capture[f] - offset;
                    long sent = _sent[f] - offset;
                    encode.Add(_encoded[f] - _capture[f]);
                    send.Add(_sent[f] - _encoded[f]);
                    receive.Add(_received[f] - sent);
                    decode.Add(_decodedAt[f] - _received[f]);
                    present.Add(_presented[f] - _decodedAt[f]);
                    endToEnd.Add(_presented[f] - capture);
                }
            }
            else if (_decodeFailed[f])
            {
                decodeFailed++;
                cls = _refusals[f] switch
                {
                    FrameVerdict.Corrupt => "corrupt",
                    FrameVerdict.OrderBroken => "orderBroken",
                    FrameVerdict.TimingBroken => "timingBroken",
                    _ => "decodeFailed",
                };
            }
            else if (_completed[f])
            {
                replaced++;
                cls = "replaced";
            }
            else
            {
                cls = "lostInNetwork";
            }

            if (_verified[f] && timed && _completed[f] && (_shown[f] || cls == "replaced"))
            {
                encodedToReceived.Add(_received[f] - (_encoded[f] - offset));
            }

            if (_hasHost[f] || _completed[f] || _decoded[f] || _decodeFailed[f] || _shown[f])
            {
                records.Add(
                    new FrameRecord(
                        f,
                        timed ? _capture[f] - offset : null,
                        timed ? _encoded[f] - offset : null,
                        timed ? _sent[f] - offset : null,
                        _completed[f] ? _received[f] : null,
                        _decoded[f] ? _decodedAt[f] : null,
                        _shown[f] ? _presented[f] : null,
                        estimate?.OffsetNs,
                        cls
                    )
                );
            }
        }

        long? captured = end is { } e ? (long)e.FramesSent + e.RingDrops + e.EncodeFailures + e.CongestionSkips : null;
        return new TimelineSummary
        {
            Encode = Percentiles.Of(encode.ToArray()),
            Send = Percentiles.Of(send.ToArray()),
            Receive = Percentiles.Of(receive.ToArray()),
            Decode = Percentiles.Of(decode.ToArray()),
            Present = Percentiles.Of(present.ToArray()),
            EndToEnd = Percentiles.Of(endToEnd.ToArray()),
            EncodedToReceived = Percentiles.Of(encodedToReceived.ToArray()),
            Captured = captured,
            Skipped = end is { Reason: EndReason.Done } ? requested - captured : null,
            Dropped = captured - shown,
            RingDrops = end?.RingDrops,
            EncodeFailed = end?.EncodeFailures,
            // A frame that arrived whole and was never handed to the decoder is the transport's referenceLost, not a
            // network loss (media transport spec, section 10). Not clamped at 0: a negative count is a counting defect.
            LostInNetwork = end is { } sentEnd ? sentEnd.FramesSent - completed - referenceLost : null,
            Shown = shown,
            OnTime = onTime,
            Late = late,
            Untimed = untimed,
            DecodeFailed = decodeFailed,
            Replaced = replaced,
            Verified = _verifiedCount,
            Corrupt = _corrupt,
            OrderBroken = _orderBroken,
            TimingBroken = _timingBroken,
            CaptureMismatch = captureMismatch,
            Refreshes = shown == 0 ? 0 : _refreshesAtShow[last] - _refreshesAtShow[first] + 1,
            Duplicated = shown == 0 ? 0 : _repeatsAtShow[last] - _repeatsAtShow[first],
            TimingsReceived = timings,
            FinalEstimate = _finalEstimate,
            MaxBoundNs = maxBound,
            Frames = records,
        };
    }
}
