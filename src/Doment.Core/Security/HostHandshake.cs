using System.Buffers.Binary;
using System.Security.Cryptography;
using Doment.Core.Seams;
using Doment.Protocol.Secure;

namespace Doment.Core.Security;

public enum HandshakeStatus
{
    Ok,
    NoCommonSuite,
    InvalidKey,
    OpenFailed,
    BadSignature,
    SignFailed,
}

public sealed class HostHandshake : IDisposable
{
    public const byte SuiteP256 = 1;

    internal const int HostHelloHeadBytes =
        SecureLimits.HeaderBytes + SecureLimits.ConnectionIdBytes + 1 + SecureLimits.RandomBytes + SecureLimits.EphemeralKeyBytes;

    private const int HostHelloBytes = HostHelloHeadBytes + HandshakeSecrets.SealedIdentityBytes + SecureLimits.TagBytes;

    private readonly uint connectionId;
    private readonly byte[] clientHello;
    private readonly byte[] hostHello;
    private readonly HandshakeSecrets secrets;
    private SessionKeys? keys;
    private bool finished;
    private bool refused;
    private bool disposed;

    private HostHandshake(uint connectionId, byte[] clientHello, byte[] hostHello, HandshakeSecrets secrets)
    {
        this.connectionId = connectionId;
        this.clientHello = clientHello;
        this.hostHello = hostHello;
        this.secrets = secrets;
    }

    // The device whose identity key a ClientFinish carried once it opened and the key is valid, whether or not its
    // signature verifies; Finish leaves its own result at default for a bad signature.
    public DeviceId Claimed { get; private set; }

    internal static ReadOnlySpan<byte> HostContext => "doment v1 session host"u8;

    internal static ReadOnlySpan<byte> ClientContext => "doment v1 session client"u8;

    // Random, so that a connection id is not predictable from the ids other handshakes received.
    public static uint NewConnectionId()
    {
        Span<byte> bytes = stackalloc byte[SecureLimits.ConnectionIdBytes];
        uint id;
        do
        {
            RandomNumberGenerator.Fill(bytes);
            id = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        } while (id == 0);

        return id;
    }

    public static HandshakeStatus Start(
        IDeviceKey hostKey,
        ReadOnlySpan<byte> clientHello,
        uint connectionId,
        Span<byte> hostHello,
        out int length,
        out HostHandshake? pending
    )
    {
        ArgumentNullException.ThrowIfNull(hostKey);
        ArgumentOutOfRangeException.ThrowIfZero(connectionId);
        ArgumentOutOfRangeException.ThrowIfLessThan(hostHello.Length, HostHelloBytes, nameof(hostHello));
        length = 0;
        pending = null;
        if (
            SecureParser.Parse(clientHello, out SecureMessage hello) != SecureRejection.None
            || hello.Type != SecureType.ClientHello
        )
        {
            return HandshakeStatus.InvalidKey;
        }

        if (!hello.Suites.Contains(SuiteP256))
        {
            return HandshakeStatus.NoCommonSuite;
        }

        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        Span<byte> random = stackalloc byte[SecureLimits.RandomBytes];
        RandomNumberGenerator.Fill(random);
        int head = SecureWriter.WriteHostHelloHead(
            hostHello,
            connectionId,
            SuiteP256,
            random,
            HandshakeSecrets.PublicPoint(ephemeral)
        );
        HandshakeSecrets? secrets = HandshakeSecrets.Derive(ephemeral, hello.EphemeralKey, clientHello, hostHello[..head]);
        if (secrets is null)
        {
            return HandshakeStatus.InvalidKey;
        }

        ReadOnlySpan<byte> identity = hostKey.PublicKey.Span;
        Span<byte> plaintext = stackalloc byte[HandshakeSecrets.SealedIdentityBytes];
        identity.CopyTo(plaintext);
        byte[] content = HandshakeSecrets.Content(HostContext, clientHello, hostHello[..head], identity);
        if (hostKey.Sign(content, plaintext[identity.Length..]) != KeyStoreStatus.Ok)
        {
            secrets.Dispose();
            return HandshakeStatus.SignFailed;
        }

        secrets.Seal(true, 0, plaintext, hostHello[..head], hostHello[head..HostHelloBytes]);
        length = HostHelloBytes;
        pending = new HostHandshake(connectionId, clientHello.ToArray(), hostHello[..HostHelloBytes].ToArray(), secrets);
        return HandshakeStatus.Ok;
    }

    public HandshakeStatus Finish(ReadOnlySpan<byte> clientFinish, out DeviceId client)
    {
        if (finished)
        {
            throw new InvalidOperationException("the handshake has already finished");
        }

        client = default;
        Span<byte> plaintext = stackalloc byte[HandshakeSecrets.SealedIdentityBytes];
        if (
            SecureParser.Parse(clientFinish, out SecureMessage finish) != SecureRejection.None
            || finish.Type != SecureType.ClientFinish
            || finish.ConnectionId != connectionId
            || !secrets.TryOpen(false, 0, finish.Sealed, finish.Head, plaintext)
        )
        {
            return HandshakeStatus.OpenFailed;
        }

        ReadOnlySpan<byte> identity = plaintext[..SecureLimits.IdentityKeyBytes];
        if (!P256.IsIdentityKey(identity))
        {
            return HandshakeStatus.InvalidKey;
        }

        Claimed = DeviceId.FromPublicKey(identity);
        byte[] content = HandshakeSecrets.Content(ClientContext, clientHello, hostHello, identity);
        if (!P256.Verify(identity, content, plaintext[SecureLimits.IdentityKeyBytes..]))
        {
            return HandshakeStatus.BadSignature;
        }

        client = DeviceId.FromPublicKey(identity);
        Span<byte> clientToHost = stackalloc byte[KeySchedule.SecretBytes];
        Span<byte> hostToClient = stackalloc byte[KeySchedule.SecretBytes];
        secrets.TrafficSecrets(clientHello, hostHello, clientFinish, clientToHost, hostToClient);
        keys = new SessionKeys(
            connectionId,
            client,
            identity.ToArray(),
            RecordDirection.Create(hostToClient),
            new RecordOpener(clientToHost)
        );
        CryptographicOperations.ZeroMemory(clientToHost);
        CryptographicOperations.ZeroMemory(hostToClient);
        secrets.KeepRefusalKeyOnly();
        finished = true;
        return HandshakeStatus.Ok;
    }

    // Once per handshake: every refusal has the same key and nonce.
    public int WriteRefused(byte reason, Span<byte> datagram)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (refused)
        {
            throw new InvalidOperationException("the refusal was already written");
        }

        refused = true;
        int head = SecureWriter.WriteConnectionHead(datagram, SecureType.HandshakeRefused, connectionId);
        Span<byte> plaintext = [reason];
        int length = head + 1 + SecureLimits.TagBytes;
        secrets.Seal(true, 1, plaintext, datagram[..head], datagram[head..length]);
        return length;
    }

    public SessionKeys TakeKeys()
    {
        SessionKeys taken = keys ?? throw new InvalidOperationException("no session keys to take");
        keys = null;
        return taken;
    }

    public void Dispose()
    {
        disposed = true;
        secrets.Dispose();
        keys?.Dispose();
    }
}
