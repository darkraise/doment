using Doment.Core;
using Doment.Core.Seams;
using Doment.Protocol.Media;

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
    private string? _failure;

    public int Recreations => Volatile.Read(ref _recreations);

    public long EncodeFailures => Interlocked.Read(ref _encodeFailures);

    public string? Failure => Volatile.Read(ref _failure);

    public long? SteadyAllocatedBytes => Volatile.Read(ref _steadyAllocatedBytes) is >= 0 and var bytes ? bytes : null;

    public MediaStartStatus Start()
    {
        if (_capture is not null || _thread is not null)
        {
            throw new InvalidOperationException("the worker was already started");
        }

        MediaStartStatus status;
        try
        {
            status = Open();
        }
#pragma warning disable CA1031 // A capture or an encoder that throws costs its stream, never the agent.
        catch (Exception e)
#pragma warning restore CA1031
        {
            Fail(e);
            status = MediaStartStatus.Unavailable;
        }

        if (status != MediaStartStatus.Ok)
        {
            Close();
        }

        return status;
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

    private MediaStartStatus Open()
    {
        CaptureStatus captureStatus = OpenCapture();
        if (captureStatus != CaptureStatus.Ok)
        {
            return captureStatus == CaptureStatus.Unsupported ? MediaStartStatus.Unsupported : MediaStartStatus.Unavailable;
        }

        CodecStatus encoderStatus = OpenEncoder();
        if (encoderStatus != CodecStatus.Ok)
        {
            return encoderStatus is CodecStatus.Unsupported or CodecStatus.InvalidData
                ? MediaStartStatus.Unsupported
                : MediaStartStatus.Unavailable;
        }

        var thread = new Thread(Run) { IsBackground = true, Name = "doment-media-worker" };
        thread.Start();
        _thread = thread;
        return MediaStartStatus.Ok;
    }

    // The field holds the instance before its Start, so that Close disposes one that refused or threw.
    private CaptureStatus OpenCapture()
    {
        _capture = captures();
        return _capture.Start(format);
    }

    private CodecStatus OpenEncoder()
    {
        _encoder = encoders();
        return _encoder.Start(new VideoFormat(format.Width, format.Height, format.FramesPerSecond));
    }

    // False when either threw; both are disposed all the same.
    private bool Close()
    {
        bool encoderClosed = Close(_encoder);
        _encoder = null;
        bool captureClosed = Close(_capture);
        _capture = null;
        return encoderClosed && captureClosed;
    }

#pragma warning disable CA1031 // A capture or an encoder that throws costs its stream, never the agent.
    private bool Close(IDisposable? seam)
    {
        try
        {
            seam?.Dispose();
            return true;
        }
        catch (Exception e)
        {
            Fail(e);
            return false;
        }
    }

    private void Run()
    {
        EndReason reason;
        try
        {
            reason = Stream();
        }
        catch (Exception e)
        {
            Fail(e);
            reason = EndReason.Failed;
        }

        ring.Complete(Close() ? reason : EndReason.Failed);
    }
#pragma warning restore CA1031

    private void Fail(Exception e) => Interlocked.CompareExchange(ref _failure, e.ToString(), null);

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
                    if (OpenCapture() != CaptureStatus.Ok)
                    {
                        return EndReason.DeviceLost;
                    }

                    break;
            }
        }
    }

    private bool RecreateEncoder()
    {
        _encoder!.Dispose();
        _encoder = null;
        Interlocked.Increment(ref _recreations);
        return OpenEncoder() == CodecStatus.Ok;
    }
}
