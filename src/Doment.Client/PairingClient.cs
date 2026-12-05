using System.Net;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Secure;

namespace Doment.Client;

public enum PairingClientOutcome
{
    Paired,
    NoAnswer,
    NotAccepting,
    Busy,
    DeclinedHere,
    Failed,
}

public sealed record PairingClientResult(PairingClientOutcome Outcome, PairedPeer? Host);

// Runs one pairing (spec section 5) on the calling thread. Every interval is measured on the injected clock.
public sealed class PairingClient(IDatagramSocket socket, IPEndPoint host, IDeviceKey key, byte[] name, IMonotonicClock clock)
{
    private const int NoAnswerSeconds = 5;
    private const int AnswerSeconds = 60;
    private const byte NotAccepting = 1;
    private const byte Busy = 2;
    private const byte Declined = 3;
    private const byte Failed = 4;
    private static readonly TimeSpan ReceiveSlice = TimeSpan.FromMilliseconds(20);

    private readonly IDatagramSocket _socket = socket;
    private readonly IMonotonicClock _clock = clock;
    private readonly SocketAddress _host = host.Serialize();
    private readonly byte[] _receive = new byte[SecureLimits.MaxDatagram * 2];
    private readonly byte[] _send = new byte[SecureLimits.MaxDatagram];

    public PairingClientResult Run(Func<PairedPeer, int, bool> confirm, CancellationToken interrupt)
    {
        ArgumentNullException.ThrowIfNull(confirm);
        using var initiator = new PairingInitiator(key, name);
        var pairing = new Pairing(this, initiator);
        return pairing.Run(confirm, interrupt);
    }

    private enum Stage
    {
        Hello,
        Nonce,
        Decide,
        Confirm,
    }

    // One pairing's state; a new one per Run.
    private sealed class Pairing(PairingClient client, PairingInitiator initiator)
    {
        private readonly long _interval = client._clock.Frequency / 5;
        private readonly byte[] _pairingId = new byte[SecureLimits.PairingIdBytes];
        private byte[] _message = [];
        private Stage _stage;
        private long _deadline;
        private long _nextSend;
        private int _code;

        public PairingClientResult Run(Func<PairedPeer, int, bool> confirm, CancellationToken interrupt)
        {
            IMonotonicClock clock = client._clock;
            int helloLength = initiator.WriteHello(client._send);
            _message = client._send.AsSpan(0, helloLength).ToArray();
            SecureParser.Parse(_message, out SecureMessage hello);
            hello.PairingId.CopyTo(_pairingId);
            _stage = Stage.Hello;
            _deadline = clock.Now + (NoAnswerSeconds * clock.Frequency);
            _nextSend = clock.Now;
            var from = new SocketAddress(client._host.Family);
            while (true)
            {
                long now = clock.Now;
                if (interrupt.IsCancellationRequested)
                {
                    return Fail();
                }

                if (now >= _deadline)
                {
                    return _stage == Stage.Hello ? End(PairingClientOutcome.NoAnswer, Failed) : Fail();
                }

                if (now >= _nextSend)
                {
                    client._socket.Send(_message, client._host);
                    _nextSend = now + _interval;
                    continue;
                }

                TimeSpan wait = TimeSpan.FromSeconds((double)(Math.Min(_nextSend, _deadline) - now) / clock.Frequency);
                if (
                    !client._socket.TryReceive(client._receive, from, wait < ReceiveSlice ? wait : ReceiveSlice, out int length)
                    || !from.Equals(client._host)
                )
                {
                    continue;
                }

                PairingClientResult? result = Receive(client._receive.AsSpan(0, length));
                if (result is null && _stage == Stage.Decide)
                {
                    result = Decide(confirm, interrupt);
                }

                if (result is not null)
                {
                    return result;
                }
            }
        }

        // Acts on one datagram from the host; a result ends the pairing.
        private PairingClientResult? Receive(ReadOnlySpan<byte> datagram)
        {
            if (
                SecureParser.Parse(datagram, out SecureMessage message) != SecureRejection.None
                || !message.PairingId.SequenceEqual(_pairingId)
            )
            {
                return null;
            }

            switch (message.Type)
            {
                case SecureType.PairRefused:
                    return message.Reason switch
                    {
                        NotAccepting => new(PairingClientOutcome.NotAccepting, null),
                        Busy => new(PairingClientOutcome.Busy, null),
                        _ => new(PairingClientOutcome.Failed, null),
                    };

                case SecureType.PairCommit:
                    PairStep committed = initiator.OnCommit(datagram, client._send, out int nonceLength);
                    if (committed == PairStep.Failed)
                    {
                        return Fail();
                    }

                    if (committed == PairStep.Continue && _stage == Stage.Hello)
                    {
                        // The host answered: from here a silent host fails the pairing under the host's own
                        // 60-second rule for a bound pairing, not the 5-second no-answer rule.
                        Send(Stage.Nonce, client._send.AsSpan(0, nonceLength), AnswerSeconds);
                    }

                    return null;

                case SecureType.PairReveal:
                    PairStep revealed = initiator.OnReveal(datagram, out int code);
                    if (revealed == PairStep.Failed)
                    {
                        return Fail();
                    }

                    if (revealed == PairStep.Continue && _stage == Stage.Nonce)
                    {
                        _stage = Stage.Decide;
                        _code = code;
                    }

                    return null;

                case SecureType.PairDone:
                    PairStep done = initiator.OnDone(datagram, out PairedPeer? paired);
                    if (done == PairStep.Failed)
                    {
                        return Fail();
                    }

                    return done == PairStep.Done ? new(PairingClientOutcome.Paired, paired) : null;

                default:
                    return null;
            }
        }

        // Asks the user, who has 60 s from the code being shown, then sends the one PairConfirm or PairRefused 3.
        private PairingClientResult? Decide(Func<PairedPeer, int, bool> confirm, CancellationToken interrupt)
        {
            IMonotonicClock clock = client._clock;
            long shownAt = clock.Now;
            bool accepted = confirm(initiator.Host!, _code);
            if (interrupt.IsCancellationRequested)
            {
                return Fail();
            }

            if (!accepted)
            {
                return End(PairingClientOutcome.DeclinedHere, Declined);
            }

            if (clock.Now - shownAt >= AnswerSeconds * clock.Frequency)
            {
                return Fail();
            }

            if (initiator.Confirm(client._send, out int length) == PairStep.Failed)
            {
                return Fail();
            }

            Send(Stage.Confirm, client._send.AsSpan(0, length), 0);
            _deadline = shownAt + (AnswerSeconds * clock.Frequency);
            return null;
        }

        // Moves to a stage whose message is resent every 200 ms from now; seconds > 0 sets its deadline from now.
        private void Send(Stage stage, ReadOnlySpan<byte> message, int seconds)
        {
            IMonotonicClock clock = client._clock;
            _stage = stage;
            _message = message.ToArray();
            client._socket.Send(_message, client._host);
            _nextSend = clock.Now + _interval;
            if (seconds > 0)
            {
                _deadline = clock.Now + (seconds * clock.Frequency);
            }
        }

        private PairingClientResult Fail() => End(PairingClientOutcome.Failed, Failed);

        // Ends the pairing on this side: the host learns of it through PairRefused with the reason.
        private PairingClientResult End(PairingClientOutcome outcome, byte reason)
        {
            int length = SecureWriter.WritePairRefused(client._send, _pairingId, reason);
            client._socket.Send(client._send.AsSpan(0, length), client._host);
            return new(outcome, null);
        }
    }
}
