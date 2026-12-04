using System.Security.Cryptography;
using Doment.Core.Seams;
using Doment.Protocol.Secure;

namespace Doment.Core.Security;

public enum HostHelloResult
{
    Accepted,
    NotOpened,
    Untrusted,
    BadSignature,
    Duplicate,
    SignFailed,
}

public sealed class ClientHandshake : IDisposable
{
    private const int ClientFinishBytes =
        SecureLimits.HeaderBytes + SecureLimits.ConnectionIdBytes + HandshakeSecrets.SealedIdentityBytes + SecureLimits.TagBytes;

    private readonly IDeviceKey key;
    private readonly byte[] pinnedHostKey;
    private readonly ECDiffieHellman ephemeral;
    private readonly byte[] ephemeralPoint;
    private readonly byte[] random = new byte[SecureLimits.RandomBytes];
    private byte[]? plainHello;
    private byte[]? tokenHello;
    private HandshakeSecrets? accepted;
    private SessionKeys? keys;

    public ClientHandshake(IDeviceKey key, ReadOnlyMemory<byte> pinnedHostKey)
    {
        ArgumentNullException.ThrowIfNull(key);
        this.key = key;
        this.pinnedHostKey = pinnedHostKey.ToArray();
        RandomNumberGenerator.Fill(random);
        ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        ephemeralPoint = HandshakeSecrets.PublicPoint(ephemeral);
    }

    private static ReadOnlySpan<byte> Suites => [HostHandshake.SuiteP256];

    // Once a HostHello is accepted the caller owns these keys and disposes them.
    public SessionKeys Keys => keys ?? throw new InvalidOperationException("no HostHello has been accepted");

    public int WriteClientHello(Span<byte> datagram, ReadOnlySpan<byte> token)
    {
        int length = SecureWriter.WriteClientHello(datagram, Suites, random, ephemeralPoint, token);
        byte[] written = datagram[..length].ToArray();
        if (token.IsEmpty)
        {
            plainHello = written;
        }
        else
        {
            tokenHello = written;
        }

        return length;
    }

    public HostHelloResult OnHostHello(
        ReadOnlySpan<byte> datagram,
        Span<byte> clientFinish,
        out int finishLength,
        out DeviceId received
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(clientFinish.Length, ClientFinishBytes, nameof(clientFinish));
        finishLength = 0;
        received = default;
        if (
            SecureParser.Parse(datagram, out SecureMessage hostHello) != SecureRejection.None
            || hostHello.Type != SecureType.HostHello
        )
        {
            return HostHelloResult.NotOpened;
        }

        if (keys is not null)
        {
            return HostHelloResult.Duplicate;
        }

        if (hostHello.Suite != HostHandshake.SuiteP256)
        {
            return HostHelloResult.NotOpened;
        }

        Span<byte> identityAndSignature = stackalloc byte[HandshakeSecrets.SealedIdentityBytes];
        HandshakeSecrets? secrets = Open(hostHello, identityAndSignature, out byte[]? clientHello);
        if (secrets is null || clientHello is null)
        {
            return HostHelloResult.NotOpened;
        }

        HostHelloResult result = Answer(
            secrets,
            clientHello,
            datagram,
            hostHello.ConnectionId,
            identityAndSignature,
            clientFinish,
            out finishLength,
            out received
        );
        if (result == HostHelloResult.Accepted)
        {
            accepted = secrets;
            ephemeral.Dispose();
        }
        else
        {
            secrets.Dispose();
        }

        return result;
    }

    public bool OpenRefused(ReadOnlySpan<byte> datagram, out byte reason)
    {
        reason = 0;
        Span<byte> plaintext = stackalloc byte[1];
        if (
            accepted is null
            || keys is null
            || SecureParser.Parse(datagram, out SecureMessage refused) != SecureRejection.None
            || refused.Type != SecureType.HandshakeRefused
            || refused.ConnectionId != keys.ConnectionId
            || !accepted.TryOpen(true, 1, refused.Sealed, refused.Head, plaintext)
        )
        {
            return false;
        }

        reason = plaintext[0];
        return true;
    }

    public void Dispose()
    {
        ephemeral.Dispose();
        accepted?.Dispose();
    }

    private HandshakeSecrets? Open(SecureMessage hostHello, Span<byte> identityAndSignature, out byte[]? clientHello)
    {
        clientHello = plainHello;
        HandshakeSecrets? secrets = OpenUnder(plainHello, hostHello, identityAndSignature);
        if (secrets is null)
        {
            clientHello = tokenHello;
            secrets = OpenUnder(tokenHello, hostHello, identityAndSignature);
        }

        return secrets;
    }

    private HandshakeSecrets? OpenUnder(byte[]? clientHello, SecureMessage hostHello, Span<byte> identityAndSignature)
    {
        if (clientHello is null)
        {
            return null;
        }

        HandshakeSecrets? secrets = HandshakeSecrets.Derive(ephemeral, hostHello.EphemeralKey, clientHello, hostHello.Head);
        if (secrets is null || secrets.TryOpen(true, 0, hostHello.Sealed, hostHello.Head, identityAndSignature))
        {
            return secrets;
        }

        secrets.Dispose();
        return null;
    }

    private HostHelloResult Answer(
        HandshakeSecrets secrets,
        byte[] clientHello,
        ReadOnlySpan<byte> hostHello,
        uint connectionId,
        ReadOnlySpan<byte> identityAndSignature,
        Span<byte> clientFinish,
        out int finishLength,
        out DeviceId received
    )
    {
        finishLength = 0;
        received = default;
        ReadOnlySpan<byte> hostKey = identityAndSignature[..SecureLimits.IdentityKeyBytes];
        if (!P256.IsIdentityKey(hostKey))
        {
            return HostHelloResult.BadSignature;
        }

        received = DeviceId.FromPublicKey(hostKey);
        int head = HostHandshake.HostHelloHeadBytes;
        byte[] hostContent = HandshakeSecrets.Content(HostHandshake.HostContext, clientHello, hostHello[..head], hostKey);
        if (!P256.Verify(hostKey, hostContent, identityAndSignature[SecureLimits.IdentityKeyBytes..]))
        {
            return HostHelloResult.BadSignature;
        }

        if (pinnedHostKey.Length == 0 || !hostKey.SequenceEqual(pinnedHostKey))
        {
            return HostHelloResult.Untrusted;
        }

        ReadOnlySpan<byte> identity = key.PublicKey.Span;
        Span<byte> plaintext = stackalloc byte[HandshakeSecrets.SealedIdentityBytes];
        identity.CopyTo(plaintext);
        byte[] content = HandshakeSecrets.Content(HostHandshake.ClientContext, clientHello, hostHello, identity);
        if (key.Sign(content, plaintext[identity.Length..]) != KeyStoreStatus.Ok)
        {
            return HostHelloResult.SignFailed;
        }

        int finishHead = SecureWriter.WriteConnectionHead(clientFinish, SecureType.ClientFinish, connectionId);
        secrets.Seal(false, 0, plaintext, clientFinish[..finishHead], clientFinish[finishHead..ClientFinishBytes]);
        finishLength = ClientFinishBytes;

        Span<byte> clientToHost = stackalloc byte[KeySchedule.SecretBytes];
        Span<byte> hostToClient = stackalloc byte[KeySchedule.SecretBytes];
        secrets.TrafficSecrets(clientHello, hostHello, clientFinish[..finishLength], clientToHost, hostToClient);
        keys = new SessionKeys(
            connectionId,
            received,
            hostKey.ToArray(),
            RecordDirection.Create(clientToHost),
            new RecordOpener(hostToClient)
        );
        CryptographicOperations.ZeroMemory(clientToHost);
        CryptographicOperations.ZeroMemory(hostToClient);
        secrets.KeepRefusalKeyOnly();
        return HostHelloResult.Accepted;
    }
}
