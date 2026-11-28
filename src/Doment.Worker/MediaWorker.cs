using Doment.Core;
using Doment.Core.Seams;
using Doment.Protocol.Skeleton;

namespace Doment.Worker;

public sealed class MediaWorker(Func<IFrameCapture> captures, MediaRing ring, CaptureFormat format, uint frames) : IDisposable
{
    private const int LostInARow = 3;
    private const int SteadyFrom = 100;
    private const int SteadyTo = 1100;
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _stop = new();
    private IFrameCapture? _capture;
    private Thread? _thread;
    private bool _disposed;
    private int _recreations;
    private long _steadyAllocatedBytes = -1;

    public int Recreations => Volatile.Read(ref _recreations);

    public long? SteadyAllocatedBytes => Volatile.Read(ref _steadyAllocatedBytes) is >= 0 and var bytes ? bytes : null;

    public CaptureStatus Start()
    {
        if (_capture is not null || _thread is not null)
        {
            throw new InvalidOperationException("the worker was already started");
        }

        CaptureStatus status = Open(out IFrameCapture? capture);
        if (status != CaptureStatus.Ok)
        {
            return status;
        }

        _capture = capture;
        _thread = new Thread(Run) { IsBackground = true, Name = "doment-media-worker" };
        _thread.Start();
        return CaptureStatus.Ok;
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

    private CaptureStatus Open(out IFrameCapture? capture)
    {
        capture = captures();
        if (capture is not IPixelReadback)
        {
            capture.Dispose();
            capture = null;
            return CaptureStatus.Unsupported;
        }

        CaptureStatus status = capture.Start(format);
        if (status != CaptureStatus.Ok)
        {
            capture.Dispose();
            capture = null;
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
            _capture?.Dispose();
            _capture = null;
            ring.Complete(reason);
        }
    }

    private EndReason Stream()
    {
        CancellationToken stop = _stop.Token;
        int lost = 0;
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

                    if (ring.TryAcquire(out RingSlot slot))
                    {
                        int length = ((IPixelReadback)capture).ReadPixels(frame, slot.Bytes);
                        ring.Publish(
                            slot,
                            (uint)frame.Sequence,
                            length,
                            first: true,
                            last: true,
                            frame.Timestamp,
                            SystemClock.Instance.Now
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

                    capture.Release(frame);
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
                    if (Open(out IFrameCapture? recreated) != CaptureStatus.Ok)
                    {
                        return EndReason.DeviceLost;
                    }

                    _capture = recreated;
                    break;
            }
        }
    }
}
