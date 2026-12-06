using Doment.Core;
using Doment.Core.Seams;
using Doment.Protocol.Media;
using Doment.Protocol.Skeleton;

namespace Doment.Worker;

public sealed class MediaWorker(
    Func<IFrameCapture> captures,
    Func<IVideoEncoder> encoders,
    IMonotonicClock clock,
    MediaRing ring,
    CaptureFormat format,
    uint frames,
    EncoderRequests? requests = null
) : IDisposable
{
    private const int LostInARow = 3;
    private const int SteadyFrom = 100;
    private const int SteadyTo = 1100;
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _stop = new();
    private IFrameCapture? _capture;
    private IVideoEncoder? _encoder;
    private Thread? _thread;
    private bool _disposed;
    private int _recreations;
    private long _encodeFailures;
    private long _steadyAllocatedBytes = -1;

    public int Recreations => Volatile.Read(ref _recreations);

    public long EncodeFailures => Interlocked.Read(ref _encodeFailures);

    public long? SteadyAllocatedBytes => Volatile.Read(ref _steadyAllocatedBytes) is >= 0 and var bytes ? bytes : null;

    public MediaStartStatus Start()
    {
        if (_capture is not null || _thread is not null)
        {
            throw new InvalidOperationException("the worker was already started");
        }

        CaptureStatus captureStatus = OpenCapture(out IFrameCapture? capture);
        if (captureStatus != CaptureStatus.Ok)
        {
            return captureStatus == CaptureStatus.Unsupported ? MediaStartStatus.Unsupported : MediaStartStatus.Unavailable;
        }

        CodecStatus encoderStatus = OpenEncoder(out IVideoEncoder? encoder);
        if (encoderStatus != CodecStatus.Ok)
        {
            capture!.Dispose();
            return encoderStatus is CodecStatus.Unsupported or CodecStatus.InvalidData
                ? MediaStartStatus.Unsupported
                : MediaStartStatus.Unavailable;
        }

        _capture = capture;
        _encoder = encoder;
        _thread = new Thread(Run) { IsBackground = true, Name = "doment-media-worker" };
        _thread.Start();
        return MediaStartStatus.Ok;
    }

    // Returns once the worker thread has ended the stream; the ring then holds its end reason.
    public void Stop()
    {
        if (_disposed)
        {
            return;
        }

        _stop.Cancel();
        _thread?.Join();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Stop();
        _disposed = true;
        _stop.Dispose();
    }

    private CaptureStatus OpenCapture(out IFrameCapture? capture)
    {
        capture = captures();
        CaptureStatus status = capture.Start(format);
        if (status != CaptureStatus.Ok)
        {
            capture.Dispose();
            capture = null;
        }

        return status;
    }

    private CodecStatus OpenEncoder(out IVideoEncoder? encoder)
    {
        encoder = encoders();
        CodecStatus status = encoder.Start(new VideoFormat(format.Width, format.Height, format.FramesPerSecond));
        if (status != CodecStatus.Ok)
        {
            encoder.Dispose();
            encoder = null;
        }

        return status;
    }

    private void Run()
    {
        EndReason reason = EndReason.Stopped;
        try
        {
            reason = Stream();
        }
        finally
        {
            _encoder?.Dispose();
            _encoder = null;
            _capture?.Dispose();
            _capture = null;
            ring.Complete(reason);
        }
    }

    private EndReason Stream()
    {
        CancellationToken stop = _stop.Token;
        int lost = 0;
        int encoderLost = 0;
        int published = 0;
        long allocatedAtSteadyFrom = 0;
        while (true)
        {
            IFrameCapture capture = _capture!;
            CaptureStatus status = capture.WaitFrame(FrameTimeout, stop, out CapturedFrame frame);
            switch (status)
            {
                case CaptureStatus.Ok:
                    lost = 0;
                    if (frame.Sequence >= frames)
                    {
                        capture.Release(frame);
                        return EndReason.Done;
                    }

                    bool encoderGone = false;
                    uint number = (uint)frame.Sequence;
                    uint requestNumber = 0;
                    if (requests is not null && requests.TrySkip(out requestNumber))
                    {
                        ring.PublishOutcome(number, TimingOutcome.Skipped, frame.Timestamp, requestNumber);
                    }
                    else if (ring.TryAcquire(out RingSlot slot))
                    {
                        CodecStatus encoded;
                        int written;
                        FrameKind kind = FrameKind.Key;
                        uint reference = number;
                        if (requests is null)
                        {
                            encoded = _encoder!.Encode(frame, slot.Bytes, out written);
                        }
                        else
                        {
                            FrameDirective directive = requests.Directive(out requestNumber);
                            if (_encoder is IRequestEncoder requestEncoder)
                            {
                                encoded = requestEncoder.Encode(frame, directive, slot.Bytes, out EncodedFrame made);
                                written = made.Written;
                                kind = made.Kind;
                                reference = made.Reference;
                            }
                            else
                            {
                                encoded = _encoder!.Encode(frame, slot.Bytes, out written);
                            }

                            if (encoded == CodecStatus.Ok)
                            {
                                requests.Used(kind);
                            }
                        }

                        if (encoded == CodecStatus.Ok)
                        {
                            encoderLost = 0;
                            ring.Publish(
                                slot,
                                number,
                                written,
                                first: true,
                                last: true,
                                frame.Timestamp,
                                clock.Now,
                                kind,
                                reference,
                                requestNumber
                            );
                            published++;
                            if (published == SteadyFrom)
                            {
                                allocatedAtSteadyFrom = GC.GetAllocatedBytesForCurrentThread();
                            }
                            else if (published == SteadyTo)
                            {
                                Volatile.Write(
                                    ref _steadyAllocatedBytes,
                                    GC.GetAllocatedBytesForCurrentThread() - allocatedAtSteadyFrom
                                );
                            }
                        }
                        else
                        {
                            ring.Abandon(slot);
                            Interlocked.Increment(ref _encodeFailures);
                            if (requests is not null)
                            {
                                ring.PublishOutcome(number, TimingOutcome.EncodeFailed, frame.Timestamp, requestNumber);
                            }

                            if (encoded == CodecStatus.DeviceLost)
                            {
                                encoderGone = ++encoderLost == LostInARow || !RecreateEncoder();
                            }
                        }
                    }
                    else if (requests is not null)
                    {
                        ring.PublishOutcome(number, TimingOutcome.RingDrop, frame.Timestamp, requestNumber);
                    }

                    capture.Release(frame);
                    if (encoderGone)
                    {
                        return EndReason.DeviceLost;
                    }

                    if (frame.Sequence == frames - 1)
                    {
                        return EndReason.Done;
                    }

                    break;

                case CaptureStatus.Timeout:
                    return EndReason.CaptureStalled;

                case CaptureStatus.Stopped:
                    return EndReason.Stopped;

                default:
                    if (++lost == LostInARow)
                    {
                        return EndReason.DeviceLost;
                    }

                    capture.Dispose();
                    _capture = null;
                    Interlocked.Increment(ref _recreations);
                    if (OpenCapture(out IFrameCapture? recreated) != CaptureStatus.Ok)
                    {
                        return EndReason.DeviceLost;
                    }

                    _capture = recreated;
                    break;
            }
        }
    }

    private bool RecreateEncoder()
    {
        _encoder!.Dispose();
        _encoder = null;
        Interlocked.Increment(ref _recreations);
        if (OpenEncoder(out IVideoEncoder? recreated) != CodecStatus.Ok)
        {
            return false;
        }

        _encoder = recreated;
        return true;
    }
}
