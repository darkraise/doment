using System.Security.Cryptography;
using Doment.Protocol.Secure;

namespace Doment.Core.Security;

public sealed class SessionKeys : IDisposable
{
    internal SessionKeys(uint connectionId, DeviceId peer, byte[] peerKey, RecordDirection send, RecordOpener receive)
    {
        ConnectionId = connectionId;
        Peer = peer;
        PeerKey = peerKey;
        Send = send;
        Receive = receive;
    }

    public uint ConnectionId { get; }

    public DeviceId Peer { get; }

    public byte[] PeerKey { get; }

    public RecordDirection Send { get; }

    public RecordOpener Receive { get; }

    public void Dispose()
    {
        Send.Discard();
        Receive.Dispose();
    }
}

internal sealed class HandshakeSecrets : IDisposable
{
    public const int SealedIdentityBytes = SecureLimits.IdentityKeyBytes + SecureLimits.SignatureBytes;

    private readonly byte[] secret = new byte[KeySchedule.SecretBytes];
    private readonly byte[] hostToClientKey = new byte[KeySchedule.KeyBytes];
    private readonly byte[] hostToClientIv = new byte[KeySchedule.IvBytes];
    private readonly byte[] clientToHostKey = new byte[KeySchedule.KeyBytes];
    private readonly byte[] clientToHostIv = new byte[KeySchedule.IvBytes];

    private HandshakeSecrets() { }

    public static byte[] PublicPoint(ECDiffieHellman ephemeral)
    {
        ECParameters parameters = ephemeral.ExportParameters(false);
        var point = new byte[SecureLimits.EphemeralKeyBytes];
        point[0] = 0x04;
        byte[] x = parameters.Q.X!;
        x.CopyTo(point, 1);
        parameters.Q.Y!.CopyTo(point, 1 + x.Length);
        return point;
    }

    // Null when the peer's ephemeral key is not a point on P-256.
    public static HandshakeSecrets? Derive(
        ECDiffieHellman ephemeral,
        ReadOnlySpan<byte> peerPoint,
        ReadOnlySpan<byte> clientHello,
        ReadOnlySpan<byte> hostHelloHead
    )
    {
        if (!P256.IsPoint(peerPoint))
        {
            return null;
        }

        byte[]? shared = null;
        Span<byte> salt = stackalloc byte[SHA256.HashSizeInBytes];
        try
        {
            using (var peer = ECDiffieHellman.Create(P256.Parameters(peerPoint)))
            {
                shared = ephemeral.DeriveRawSecretAgreement(peer.PublicKey);
            }

            Hash(clientHello, hostHelloHead, default, salt);
            var secrets = new HandshakeSecrets();
            KeySchedule.Extract(salt, shared, secrets.secret);
            KeySchedule.Expand(secrets.secret, KeySchedule.HandshakeHostToClientKeyLabel, secrets.hostToClientKey);
            KeySchedule.Expand(secrets.secret, KeySchedule.HandshakeHostToClientIvLabel, secrets.hostToClientIv);
            KeySchedule.Expand(secrets.secret, KeySchedule.HandshakeClientToHostKeyLabel, secrets.clientToHostKey);
            KeySchedule.Expand(secrets.secret, KeySchedule.HandshakeClientToHostIvLabel, secrets.clientToHostIv);
            return secrets;
        }
        catch (CryptographicException)
        {
            return null;
        }
        finally
        {
            if (shared is not null)
            {
                CryptographicOperations.ZeroMemory(shared);
            }
        }
    }

    public static byte[] Content(
        ReadOnlySpan<byte> context,
        ReadOnlySpan<byte> clientHello,
        ReadOnlySpan<byte> hostHello,
        ReadOnlySpan<byte> identityKey
    )
    {
        var content = new byte[context.Length + clientHello.Length + hostHello.Length + identityKey.Length];
        Span<byte> rest = content;
        context.CopyTo(rest);
        rest = rest[context.Length..];
        clientHello.CopyTo(rest);
        rest = rest[clientHello.Length..];
        hostHello.CopyTo(rest);
        identityKey.CopyTo(rest[hostHello.Length..]);
        return content;
    }

    // nonceMask is XORed into the IV's last byte: 1 gives HandshakeRefused its own nonce under the h2c key.
    public void Seal(
        bool hostToClient,
        byte nonceMask,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> associatedData,
        Span<byte> sealedPart
    )
    {
        Span<byte> nonce = stackalloc byte[KeySchedule.IvBytes];
        using AesGcm aes = Cipher(hostToClient, nonceMask, nonce);
        aes.Encrypt(
            nonce,
            plaintext,
            sealedPart[..plaintext.Length],
            sealedPart.Slice(plaintext.Length, SecureLimits.TagBytes),
            associatedData
        );
    }

    public bool TryOpen(
        bool hostToClient,
        byte nonceMask,
        ReadOnlySpan<byte> sealedPart,
        ReadOnlySpan<byte> associatedData,
        Span<byte> plaintext
    )
    {
        int length = sealedPart.Length - SecureLimits.TagBytes;
        if (length != plaintext.Length)
        {
            return false;
        }

        Span<byte> nonce = stackalloc byte[KeySchedule.IvBytes];
        try
        {
            using AesGcm aes = Cipher(hostToClient, nonceMask, nonce);
            aes.Decrypt(nonce, sealedPart[..length], sealedPart[length..], plaintext, associatedData);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public void TrafficSecrets(
        ReadOnlySpan<byte> clientHello,
        ReadOnlySpan<byte> hostHello,
        ReadOnlySpan<byte> clientFinish,
        Span<byte> clientToHost,
        Span<byte> hostToClient
    )
    {
        Span<byte> salt = stackalloc byte[SHA256.HashSizeInBytes];
        Span<byte> master = stackalloc byte[KeySchedule.SecretBytes];
        Hash(clientHello, hostHello, clientFinish, salt);
        KeySchedule.Extract(salt, secret, master);
        KeySchedule.Expand(master, KeySchedule.ClientToHostLabel, clientToHost);
        KeySchedule.Expand(master, KeySchedule.HostToClientLabel, hostToClient);
        CryptographicOperations.ZeroMemory(master);
    }

    // After the traffic secrets exist only the h2c handshake key is still needed, to seal or open HandshakeRefused.
    public void KeepRefusalKeyOnly()
    {
        CryptographicOperations.ZeroMemory(secret);
        CryptographicOperations.ZeroMemory(clientToHostKey);
        CryptographicOperations.ZeroMemory(clientToHostIv);
    }

    public void Dispose()
    {
        KeepRefusalKeyOnly();
        CryptographicOperations.ZeroMemory(hostToClientKey);
        CryptographicOperations.ZeroMemory(hostToClientIv);
    }

    private static void Hash(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, ReadOnlySpan<byte> third, Span<byte> hash)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(first);
        sha.AppendData(second);
        sha.AppendData(third);
        sha.GetHashAndReset(hash);
    }

    private AesGcm Cipher(bool hostToClient, byte nonceMask, Span<byte> nonce)
    {
        (hostToClient ? hostToClientIv : clientToHostIv).CopyTo(nonce);
        nonce[^1] ^= nonceMask;
        return new AesGcm(hostToClient ? hostToClientKey : clientToHostKey, SecureLimits.TagBytes);
    }
}
