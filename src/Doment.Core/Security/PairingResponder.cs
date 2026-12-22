using System.Security.Cryptography;
using System.Text;
using Doment.Core.Seams;
using Doment.Protocol.Secure;

namespace Doment.Core.Security;

public sealed class PairingResponder : IDisposable
{
    private const int PairHeadBytes = SecureLimits.HeaderBytes + SecureLimits.PairingIdBytes;
    private const int MaxPairCommitBytes =
        PairHeadBytes
        + SecureLimits.IdentityKeyBytes
        + SecureLimits.EphemeralKeyBytes
        + 1
        + SecureLimits.MaxNameBytes
        + SecureLimits.CommitmentBytes;
    private const int PairRevealBytes = PairHeadBytes + SecureLimits.NonceBytes;

    private readonly IDeviceKey key;
    private readonly byte[] name;
    private readonly byte[] hostNonce = new byte[SecureLimits.NonceBytes];
    private readonly byte[] ephemeralPoint;
    private readonly byte[] transcript = new byte[PairingSecrets.TranscriptBytes];
    private readonly ECDiffieHellman ephemeral;
    private byte[]? hello;
    private byte[]? clientEphemeral;
    private byte[]? commit;
    private byte[]? nonceMessage;
    private byte[]? reveal;
    private byte[]? confirm;
    private byte[]? done;
    private PairingSecrets? secrets;
    private int code;
    private bool failed;

    public PairingResponder(IDeviceKey key, byte[] name)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(name);
        if (!DeviceName.IsValid(name))
        {
            throw new ArgumentException("name breaks the device name rules", nameof(name));
        }

        this.key = key;
        this.name = [.. name];
        RandomNumberGenerator.Fill(hostNonce);
        ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        ephemeralPoint = HandshakeSecrets.PublicPoint(ephemeral);
    }

    // Empty until a PairHello binds this pairing.
    public ReadOnlySpan<byte> PairingId =>
        hello is null ? default : hello.AsSpan(SecureLimits.HeaderBytes, SecureLimits.PairingIdBytes);

    public PairedPeer? Client { get; private set; }

    // Whether the keys of a parsed PairHello are valid, before a pairing is made for it.
    public static bool Accepts(in SecureMessage hello, IDeviceKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return P256.IsIdentityKey(hello.IdentityKey)
            && !hello.IdentityKey.SequenceEqual(key.PublicKey.Span)
            && P256.IsPoint(hello.EphemeralKey);
    }

    // The first valid PairHello binds the pairing; any other PairHello leaves it as it is (the caller refuses it).
    public PairStep OnHello(ReadOnlySpan<byte> datagram, Span<byte> commit, out int length)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(commit.Length, MaxPairCommitBytes, nameof(commit));
        length = 0;
        if (failed)
        {
            return PairStep.Failed;
        }

        if (
            SecureParser.Parse(datagram, out SecureMessage message) != SecureRejection.None
            || message.Type != SecureType.PairHello
        )
        {
            return PairStep.Continue;
        }

        if (hello is not null)
        {
            if (!datagram.SequenceEqual(hello))
            {
                return PairStep.Continue;
            }

            this.commit!.CopyTo(commit);
            length = this.commit!.Length;
            return PairStep.Repeat;
        }

        if (!Accepts(message, key))
        {
            return Fail();
        }

        hello = datagram.ToArray();
        clientEphemeral = message.EphemeralKey.ToArray();
        Client = new PairedPeer(
            DeviceId.FromPublicKey(message.IdentityKey),
            message.IdentityKey.ToArray(),
            Encoding.UTF8.GetString(message.Name)
        );

        ReadOnlySpan<byte> identity = key.PublicKey.Span;
        Span<byte> commitment = stackalloc byte[SecureLimits.CommitmentBytes];
        PairingCode.Commitment(hello, identity, ephemeralPoint, hostNonce, commitment);
        var written = new byte[MaxPairCommitBytes];
        int writtenLength = SecureWriter.WritePairCommit(written, message.PairingId, identity, ephemeralPoint, name, commitment);
        this.commit = written[..writtenLength];
        this.commit.CopyTo(commit);
        length = writtenLength;
        return PairStep.Continue;
    }

    // The host draws its nonce once; a PairNonce with a different nonce fails the pairing.
    public PairStep OnNonce(ReadOnlySpan<byte> datagram, Span<byte> reveal, out int length, out int code)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(reveal.Length, PairRevealBytes, nameof(reveal));
        length = 0;
        code = 0;
        if (failed)
        {
            return PairStep.Failed;
        }

        if (hello is null || !Parse(datagram, SecureType.PairNonce, out _))
        {
            return PairStep.Continue;
        }

        if (nonceMessage is not null)
        {
            if (!datagram.SequenceEqual(nonceMessage))
            {
                return Fail();
            }

            this.reveal!.CopyTo(reveal);
            length = PairRevealBytes;
            code = this.code;
            return PairStep.Repeat;
        }

        var written = new byte[PairRevealBytes];
        SecureWriter.WritePairReveal(written, PairingId, hostNonce);
        int computed = PairingCode.Transcript(hello, commit, datagram, written, transcript);
        secrets = PairingSecrets.Derive(ephemeral, clientEphemeral, transcript);
        ephemeral.Dispose();
        if (secrets is null)
        {
            return Fail();
        }

        nonceMessage = datagram.ToArray();
        this.reveal = written;
        this.code = computed;
        written.CopyTo(reveal);
        length = written.Length;
        code = computed;
        return PairStep.Continue;
    }

    public PairStep OnConfirm(ReadOnlySpan<byte> datagram, out PairedPeer? client)
    {
        client = null;
        if (failed)
        {
            return PairStep.Failed;
        }

        if (reveal is null || !Parse(datagram, SecureType.PairConfirm, out SecureMessage message))
        {
            return PairStep.Continue;
        }

        if (confirm is not null)
        {
            if (!datagram.SequenceEqual(confirm))
            {
                return PairStep.Continue;
            }

            client = Client;
            return PairStep.Repeat;
        }

        if (!PairingSecrets.OpenAndVerify(message, secrets!, false, Client!.PublicKey, PairingCode.ClientContext, transcript))
        {
            return Fail();
        }

        var written = new byte[PairingSecrets.MessageBytes];
        SecureWriter.WritePairHead(written, SecureType.PairDone, PairingId);
        if (!PairingSecrets.SignAndSeal(key, PairingCode.HostContext, transcript, secrets!, true, written))
        {
            return Fail();
        }

        confirm = datagram.ToArray();
        done = written;
        secrets!.Dispose();
        client = Client;
        return PairStep.Done;
    }

    // PairDone is signed and sealed once, in OnConfirm, and resent as the same bytes.
    public int WriteDone(Span<byte> d)
    {
        if (done is null)
        {
            throw new InvalidOperationException("no PairConfirm has been accepted");
        }

        done.CopyTo(d);
        return done.Length;
    }

    public void Dispose()
    {
        ephemeral.Dispose();
        secrets?.Dispose();
    }

    private bool Parse(ReadOnlySpan<byte> datagram, SecureType type, out SecureMessage message) =>
        SecureParser.Parse(datagram, out message) == SecureRejection.None
        && message.Type == type
        && message.PairingId.SequenceEqual(PairingId);

    private PairStep Fail()
    {
        failed = true;
        secrets?.Dispose();
        return PairStep.Failed;
    }
}
