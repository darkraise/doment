using System.Globalization;
using System.Net;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Control;
using Doment.Protocol.Secure;

namespace Doment.Host;

// The pairing window, on the receive thread: one window at a time, bound by the first valid PairHello to its pairing
// id and source address.
internal sealed class HostPairing(
    IDatagramSocket socket,
    IMonotonicClock clock,
    TextWriter log,
    HostSecurity security,
    PolicyDecisionPoint policy
)
{
    private const int AnswerSeconds = 60;
    private const int KeepSeconds = 60;
    private const byte NotAccepting = 1;
    private const byte Busy = 2;
    private const byte Declined = 3;
    private const byte Failed = 4;

    private readonly byte[] _buffer = new byte[SecureLimits.MaxDatagram];
    private readonly List<Finished> _finished = [];

    // An invalid PairHello leaves the window open, so without a limit a flood of them would hold the receive thread.
    private readonly HandshakeStartBucket _checks = new(clock.Frequency, clock.Now);
    private Window? _window;

    public void Open(TimeSpan duration, IPairingObserver observer)
    {
        if (_window is not null)
        {
            Callback.Run(log, () => observer.Result(PairingOutcome.WindowOpen, null, null));
            return;
        }

        _window = new Window(observer, clock.Now + (long)(duration.TotalSeconds * clock.Frequency));
        Callback.Run(log, () => observer.Waiting((int)duration.TotalSeconds));
    }

    // An answer counts only once the operator has been shown the code.
    public void Answer(IPairingObserver observer, bool accept)
    {
        if (_window is not { } window || !ReferenceEquals(window.Observer, observer) || window.CodeShownAt is null)
        {
            return;
        }

        if (!accept)
        {
            End(window, PairingOutcome.DeclinedHere, Declined);
            return;
        }

        window.Accepted = true;
        if (window.Confirmed)
        {
            Complete(window);
        }
    }

    // The operator went away: an unbound window just closes; a bound pairing fails.
    public void Close(IPairingObserver observer)
    {
        if (_window is not { } window || !ReferenceEquals(window.Observer, observer))
        {
            return;
        }

        if (window.Responder is null)
        {
            _window = null;
            return;
        }

        End(window, PairingOutcome.Failed, Failed);
    }

    // A client's PairHello, PairNonce, PairConfirm or PairRefused that parsed.
    public void Handle(ReadOnlySpan<byte> datagram, in SecureMessage message, SocketAddress from)
    {
        foreach (Finished finished in _finished)
        {
            if (finished.From.Equals(from) && message.PairingId.SequenceEqual(finished.PairingId))
            {
                // The host never acts on an unauthenticated PairRefused for a finished pairing.
                if (message.Type != SecureType.PairRefused)
                {
                    socket.Send(finished.Last, from);
                }

                return;
            }
        }

        if (message.Type == SecureType.PairHello)
        {
            Hello(datagram, message, from);
            return;
        }

        if (
            _window is not { Responder: { } responder } window
            || !from.Equals(window.From)
            || !message.PairingId.SequenceEqual(window.PairingId)
        )
        {
            return;
        }

        switch (message.Type)
        {
            case SecureType.PairNonce:
                Nonce(window, responder, datagram, from);
                break;

            case SecureType.PairConfirm:
                Confirm(window, responder, datagram);
                break;

            case SecureType.PairRefused:
                End(window, message.Reason == Declined ? PairingOutcome.DeclinedThere : PairingOutcome.Failed, null);
                break;

            default:
                break;
        }
    }

    public void Poll()
    {
        long now = clock.Now;
        if (_window is { } window)
        {
            if (window.Responder is null && now >= window.ExpiresAt)
            {
                _window = null;
                Expired(window.Observer);
            }
            else if (
                window.Responder is not null
                && now - (window.CodeShownAt ?? window.BoundAt) >= AnswerSeconds * clock.Frequency
            )
            {
                End(window, PairingOutcome.Failed, Failed);
            }
        }

        // A loop, not RemoveAll with a lambda: the lambda would allocate a closure on every tick.
        for (int i = _finished.Count - 1; i >= 0; i--)
        {
            if (now >= _finished[i].KeepUntil)
            {
                _finished.RemoveAt(i);
            }
        }
    }

    // Ends an open window with no outcome: the endpoint is stopping.
    public void Stop()
    {
        _window?.Responder?.Dispose();
        _window = null;
    }

    // Its own method: a lambda in Poll would allocate its closure on every tick, as Poll's locals would be captured.
    private void Expired(IPairingObserver observer) =>
        Callback.Run(log, () => observer.Result(PairingOutcome.Expired, null, null));

    private void Hello(ReadOnlySpan<byte> datagram, in SecureMessage message, SocketAddress from)
    {
        if (_window is not { } window)
        {
            Refuse(message.PairingId, NotAccepting, from);
            return;
        }

        if (window.Responder is { } bound)
        {
            if (
                from.Equals(window.From)
                && message.PairingId.SequenceEqual(window.PairingId)
                && bound.OnHello(datagram, _buffer, out int repeat) == PairStep.Repeat
            )
            {
                socket.Send(_buffer.AsSpan(0, repeat), from);
            }
            else
            {
                Refuse(message.PairingId, Busy, from);
            }

            return;
        }

        if (!_checks.Take(clock.Now))
        {
            return;
        }

        if (!PairingResponder.Accepts(message, security.Key))
        {
            Refuse(message.PairingId, Failed, from);
            return;
        }

        var responder = new PairingResponder(security.Key, security.Name);
        window.Responder = responder;
        window.PairingId = message.PairingId.ToArray();
        window.From = HostEndpoint.Copy(from);
        window.BoundAt = clock.Now;
        responder.OnHello(datagram, _buffer, out int length);
        socket.Send(_buffer.AsSpan(0, length), from);
    }

    private void Nonce(Window window, PairingResponder responder, ReadOnlySpan<byte> datagram, SocketAddress from)
    {
        switch (responder.OnNonce(datagram, _buffer, out int length, out int code))
        {
            case PairStep.Continue:
                socket.Send(_buffer.AsSpan(0, length), from);
                window.CodeShownAt = clock.Now;
                Callback.Run(log, () => window.Observer.Request(responder.Client!, code));
                break;

            case PairStep.Repeat:
                socket.Send(_buffer.AsSpan(0, length), from);
                break;

            case PairStep.Failed:
                End(window, PairingOutcome.Failed, Failed);
                break;

            default:
                break;
        }
    }

    // OnConfirm signs PairDone at once; it is sent only once the operator has accepted too, in either order.
    private void Confirm(Window window, PairingResponder responder, ReadOnlySpan<byte> datagram)
    {
        PairStep step = responder.OnConfirm(datagram, out _);
        if (step == PairStep.Failed)
        {
            End(window, PairingOutcome.Failed, Failed);
        }
        else if (step == PairStep.Done)
        {
            window.Confirmed = true;
            if (window.Accepted)
            {
                Complete(window);
            }
        }
    }

    private void Complete(Window window)
    {
        PairingResponder responder = window.Responder!;
        PairedPeer client = responder.Client!;
        KeyStoreResult written = security.Devices.Put(
            new PairedEntry(client.Id, client.Name, client.PublicKey, DateTimeOffset.UtcNow, null)
        );
        if (written.Status != KeyStoreStatus.Ok)
        {
            End(window, PairingOutcome.ListNotWritten, Failed, written.Path, written.Detail);
            return;
        }

        if (written.Detail is not null)
        {
            log.WriteLine($"{written.Path}: {written.Detail}");
        }

        policy.Add(client.Id);
        int length = responder.WriteDone(_buffer);
        byte[] done = _buffer.AsSpan(0, length).ToArray();
        socket.Send(done, window.From!);
        log.WriteLine(string.Create(CultureInfo.InvariantCulture, $"paired {client.Id.Display} {client.Name}"));
        Finish(window, done, PairingOutcome.Paired, null, null);
    }

    // Ends a bound or unbound window with an outcome, sending PairRefused with the reason when one is given and the
    // window is bound.
    private void End(Window window, PairingOutcome outcome, byte? reason, string? path = null, string? cause = null)
    {
        byte[]? refusal = null;
        if (reason is byte r && window.Responder is not null)
        {
            int length = SecureWriter.WritePairRefused(_buffer, window.PairingId, r);
            refusal = _buffer.AsSpan(0, length).ToArray();
            socket.Send(refusal, window.From!);
        }

        Finish(window, refusal, outcome, path, cause);
    }

    private void Finish(Window window, byte[]? last, PairingOutcome outcome, string? path, string? cause)
    {
        if (last is not null)
        {
            _finished.Add(new Finished(window.PairingId, window.From!, last, clock.Now + (KeepSeconds * clock.Frequency)));
        }

        window.Responder?.Dispose();
        _window = null;
        Callback.Run(log, () => window.Observer.Result(outcome, path, cause));
    }

    private void Refuse(ReadOnlySpan<byte> pairingId, byte reason, SocketAddress to)
    {
        int length = SecureWriter.WritePairRefused(_buffer, pairingId, reason);
        socket.Send(_buffer.AsSpan(0, length), to);
    }

    private sealed class Window(IPairingObserver observer, long expiresAt)
    {
        public IPairingObserver Observer { get; } = observer;

        public long ExpiresAt { get; } = expiresAt;

        public PairingResponder? Responder { get; set; }

        public byte[] PairingId { get; set; } = [];

        public SocketAddress? From { get; set; }

        public long BoundAt { get; set; }

        public long? CodeShownAt { get; set; }

        public bool Accepted { get; set; }

        public bool Confirmed { get; set; }
    }

    private sealed record Finished(byte[] PairingId, SocketAddress From, byte[] Last, long KeepUntil);
}
