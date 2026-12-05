using System.Collections.Concurrent;
using Doment.Core.Security;
using Doment.Protocol.Control;

namespace Doment.Host;

// The receive thread calls an observer, so its methods must return at once.
public interface IPairingObserver
{
    void Waiting(int seconds);

    void Request(PairedPeer peer, int code);

    void Result(PairingOutcome outcome, string? path, string? cause);
}

public sealed record RevokeReply(RevokeOutcome Outcome, int Sessions, PairedEntry? Device, string? Path, string? Cause);

// Requests from other threads, handled in order on the endpoint's receive thread at its next tick; replies and observer
// calls are made on that thread.
public sealed class HostRequests
{
    private readonly ConcurrentQueue<HostRequest> _queue = new();

    public void OpenPairing(TimeSpan duration, IPairingObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        _queue.Enqueue(new OpenPairingRequest(duration, observer));
    }

    public void AnswerPairing(IPairingObserver observer, bool accept)
    {
        ArgumentNullException.ThrowIfNull(observer);
        _queue.Enqueue(new AnswerPairingRequest(observer, accept));
    }

    public void ClosePairing(IPairingObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        _queue.Enqueue(new ClosePairingRequest(observer));
    }

    public void ListDevices(Action<IReadOnlyList<PairedEntry>> reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        _queue.Enqueue(new ListDevicesRequest(reply));
    }

    public void Revoke(string typedId, Action<RevokeReply> reply)
    {
        ArgumentNullException.ThrowIfNull(typedId);
        ArgumentNullException.ThrowIfNull(reply);
        _queue.Enqueue(new RevokeRequest(typedId, reply));
    }

    internal bool TryTake(out HostRequest? request) => _queue.TryDequeue(out request);
}

internal abstract record HostRequest;

internal sealed record OpenPairingRequest(TimeSpan Duration, IPairingObserver Observer) : HostRequest;

internal sealed record AnswerPairingRequest(IPairingObserver Observer, bool Accept) : HostRequest;

internal sealed record ClosePairingRequest(IPairingObserver Observer) : HostRequest;

internal sealed record ListDevicesRequest(Action<IReadOnlyList<PairedEntry>> Reply) : HostRequest;

internal sealed record RevokeRequest(string TypedId, Action<RevokeReply> Reply) : HostRequest;

// Runs an observer or reply callback on the receive thread. A callback that throws, such as a control connection that
// closed while its reply was written, loses only its own reply: the endpoint and its sessions keep running.
internal static class Callback
{
#pragma warning disable CA1031 // Any failure belongs to the callback's caller, never to the endpoint.
    public static void Run(TextWriter log, Action callback)
    {
        try
        {
            callback();
        }
        catch (Exception e)
        {
            log.WriteLine($"request callback failed {e.GetType().Name}");
        }
    }
#pragma warning restore CA1031
}
