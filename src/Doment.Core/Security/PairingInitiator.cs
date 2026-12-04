using System.Security.Cryptography;
using System.Text;
using Doment.Core.Seams;
using Doment.Protocol.Secure;

namespace Doment.Core.Security;

// Continue with nothing written also answers a datagram that is not for this step of this pairing (another type,
// another pairing id, or one that arrives before the step it answers): it changes nothing. Once a step has
// returned Failed, every later step returns Failed.
public enum PairStep
{
    Continue,
    Repeat,
    Failed,
    Done,
}

public sealed record PairedPeer(DeviceId Id, byte[] PublicKey, string Name);

public sealed class PairingInitiator : IDisposable
{
    private const int PairNonceBytes = SecureLimits.HeaderBytes + SecureLimits.PairingIdBytes + SecureLimits.NonceBytes;

    private readonly IDeviceKey key;
    private readonly byte[] pairingId = new byte[SecureLimits.PairingIdBytes];
    private readonly byte[] clientNonce = new byte[SecureLimits.NonceBytes];
    private readonly byte[] hello = new byte[SecureLimits.PaddedBytes];
    private readonly byte[] transcript = new byte[PairingSecrets.TranscriptBytes];
    private readonly ECDiffieHellman ephemeral;
    private byte[]? commit;
    private byte[]? hostEphemeral;
    private byte[]? commitment;
    private byte[]? nonceMessage;
    private byte[]? reveal;
    private byte[]? confirm;
    private byte[]? done;
    private PairingSecrets? secrets;
    private int code;
    private bool failed;

    public PairingInitiator(IDeviceKey key, byte[] name)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(name);
        if (!DeviceName.IsValid(name))
        {
            throw new ArgumentException("name breaks the device name rules", nameof(name));
        }

        this.key = key;
        RandomNumberGenerator.Fill(pairingId);
        RandomNumberGenerator.Fill(clientNonce);
        ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        SecureWriter.WritePairHello(hello, pairingId, key.PublicKey.Span, HandshakeSecrets.PublicPoint(ephemeral), name);
    }

    public PairedPeer? Host { get; private set; }

    public int WriteHello(Span<byte> d)
    {
        hello.CopyTo(d);
        return hello.Length;
    }

    // Binds to the first PairCommit that parses for this pairing id; a later one must repeat it byte for byte.
    public PairStep OnCommit(ReadOnlySpan<byte> datagram, Span<byte> nonce, out int length)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(nonce.Length, PairNonceBytes, nameof(nonce));
        length = 0;
        if (failed)
        {
            return PairStep.Failed;
        }

        if (!Parse(datagram, SecureType.PairCommit, out SecureMessage message))
        {
            return PairStep.Continue;
        }

        if (commit is not null)
        {
            if (!datagram.SequenceEqual(commit))
            {
                return Fail();
            }

            nonceMessage!.CopyTo(nonce);
            length = PairNonceBytes;
            return PairStep.Repeat;
        }

        if (!P256.IsIdentityKey(message.IdentityKey) || !P256.IsPoint(message.EphemeralKey))
        {
            return Fail();
        }

        commit = datagram.ToArray();
        hostEphemeral = message.EphemeralKey.ToArray();
        commitment = message.Commitment.ToArray();
        Host = new PairedPeer(
            DeviceId.FromPublicKey(message.IdentityKey),
            message.IdentityKey.ToArray(),
            Encoding.UTF8.GetString(message.Name)
        );
        nonceMessage = new byte[PairNonceBytes];
        SecureWriter.WritePairNonce(nonceMessage, pairingId, clientNonce);
        nonceMessage.CopyTo(nonce);
        length = PairNonceBytes;
        return PairStep.Continue;
    }

    public PairStep OnReveal(ReadOnlySpan<byte> datagram, out int code)
    {
        code = 0;
        if (failed)
        {
            return PairStep.Failed;
        }

        if (nonceMessage is null || !Parse(datagram, SecureType.PairReveal, out SecureMessage message))
        {
            return PairStep.Continue;
        }

        if (reveal is not null)
        {
            if (!datagram.SequenceEqual(reveal))
            {
                return Fail();
            }

            code = this.code;
            return PairStep.Repeat;
        }

        Span<byte> expected = stackalloc byte[SecureLimits.CommitmentBytes];
        PairingCode.Commitment(hello, Host!.PublicKey, hostEphemeral, message.Nonce, expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, commitment))
        {
            return Fail();
        }

        int computed = PairingCode.Transcript(hello, commit, nonceMessage, datagram, transcript);
        secrets = PairingSecrets.Derive(ephemeral, hostEphemeral, transcript);
        ephemeral.Dispose();
        if (secrets is null)
        {
            return Fail();
        }

        reveal = datagram.ToArray();
        this.code = computed;
        code = computed;
        return PairStep.Continue;
    }

    // Signs and seals PairConfirm once; a later call writes the same bytes, since a new signature under the same
    // key and nonce would reuse the nonce.
    public PairStep Confirm(Span<byte> d, out int length)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(d.Length, PairingSecrets.MessageBytes, nameof(d));
        length = 0;
        if (failed)
        {
            return PairStep.Failed;
        }

        if (confirm is not null)
        {
            confirm.CopyTo(d);
            length = confirm.Length;
            return PairStep.Repeat;
        }

        if (secrets is null)
        {
            throw new InvalidOperationException("no PairReveal has been accepted");
        }

        var message = new byte[PairingSecrets.MessageBytes];
        SecureWriter.WritePairHead(message, SecureType.PairConfirm, pairingId);
        if (!PairingSecrets.SignAndSeal(key, PairingCode.ClientContext, transcript, secrets, false, message))
        {
            return Fail();
        }

        confirm = message;
        confirm.CopyTo(d);
        length = confirm.Length;
        return PairStep.Continue;
    }

    public PairStep OnDone(ReadOnlySpan<byte> datagram, out PairedPeer? host)
    {
        host = null;
        if (failed)
        {
            return PairStep.Failed;
        }

        if (confirm is null || !Parse(datagram, SecureType.PairDone, out SecureMessage message))
        {
            return PairStep.Continue;
        }

        if (done is not null)
        {
            if (!datagram.SequenceEqual(done))
            {
                return PairStep.Continue;
            }

            host = Host;
            return PairStep.Repeat;
        }

        if (!PairingSecrets.OpenAndVerify(message, secrets!, true, Host!.PublicKey, PairingCode.HostContext, transcript))
        {
            return Fail();
        }

        done = datagram.ToArray();
        secrets!.Dispose();
        host = Host;
        return PairStep.Done;
    }

    public void Dispose()
    {
        ephemeral.Dispose();
        secrets?.Dispose();
    }

    private bool Parse(ReadOnlySpan<byte> datagram, SecureType type, out SecureMessage message) =>
        SecureParser.Parse(datagram, out message) == SecureRejection.None
        && message.Type == type
        && message.PairingId.SequenceEqual(pairingId);

    private PairStep Fail()
    {
        failed = true;
        secrets?.Dispose();
        return PairStep.Failed;
    }
}
