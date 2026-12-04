using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Doment.Core.Seams;
using Doment.Protocol.Secure;

namespace Doment.Core.Security;

public static class PairingCode
{
    private const int Modulus = 1_000_000;

    internal static ReadOnlySpan<byte> ClientContext => "doment v1 pair client"u8;

    internal static ReadOnlySpan<byte> HostContext => "doment v1 pair host"u8;

    private static ReadOnlySpan<byte> CommitContext => "doment v1 pair commit"u8;

    private static ReadOnlySpan<byte> CodeContext => "doment v1 pair code"u8;

    public static string Format(int code)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(code);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(code, Modulus);
        return string.Create(CultureInfo.InvariantCulture, $"{code / 1000:D3} {code % 1000:D3}");
    }

    internal static void Commitment(
        ReadOnlySpan<byte> pairHello,
        ReadOnlySpan<byte> hostIdentityKey,
        ReadOnlySpan<byte> hostEphemeralKey,
        ReadOnlySpan<byte> hostNonce,
        Span<byte> commitment
    )
    {
        Span<byte> helloHash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(pairHello, helloHash);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(CommitContext);
        sha.AppendData(helloHash);
        sha.AppendData(hostIdentityKey);
        sha.AppendData(hostEphemeralKey);
        sha.AppendData(hostNonce);
        sha.GetHashAndReset(commitment);
    }

    // T: the hash of the four messages as sent, and the code both users compare.
    internal static int Transcript(
        ReadOnlySpan<byte> pairHello,
        ReadOnlySpan<byte> pairCommit,
        ReadOnlySpan<byte> pairNonce,
        ReadOnlySpan<byte> pairReveal,
        Span<byte> transcript
    )
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(pairHello);
        sha.AppendData(pairCommit);
        sha.AppendData(pairNonce);
        sha.AppendData(pairReveal);
        sha.GetHashAndReset(transcript);

        Span<byte> codeHash = stackalloc byte[SHA256.HashSizeInBytes];
        sha.AppendData(CodeContext);
        sha.AppendData(transcript);
        sha.GetHashAndReset(codeHash);
        return (int)(BinaryPrimitives.ReadUInt32BigEndian(codeHash) % Modulus);
    }
}

internal sealed class PairingSecrets : IDisposable
{
    public const int TranscriptBytes = SHA256.HashSizeInBytes;
    public const int SealedBytes = SecureLimits.SignatureBytes + SecureLimits.TagBytes;
    public const int MessageBytes = SecureLimits.HeaderBytes + SecureLimits.PairingIdBytes + SealedBytes;

    private readonly byte[] clientToHostKey = new byte[KeySchedule.KeyBytes];
    private readonly byte[] clientToHostIv = new byte[KeySchedule.IvBytes];
    private readonly byte[] hostToClientKey = new byte[KeySchedule.KeyBytes];
    private readonly byte[] hostToClientIv = new byte[KeySchedule.IvBytes];

    private PairingSecrets() { }

    // Null when the key agreement fails; the caller has already checked the peer's point.
    public static PairingSecrets? Derive(ECDiffieHellman ephemeral, ReadOnlySpan<byte> peerPoint, ReadOnlySpan<byte> transcript)
    {
        byte[]? shared = null;
        Span<byte> pairSecret = stackalloc byte[KeySchedule.SecretBytes];
        try
        {
            using (var peer = ECDiffieHellman.Create(P256.Parameters(peerPoint)))
            {
                shared = ephemeral.DeriveRawSecretAgreement(peer.PublicKey);
            }

            KeySchedule.Extract(transcript, shared, pairSecret);
            var secrets = new PairingSecrets();
            KeySchedule.Expand(pairSecret, KeySchedule.PairClientToHostKeyLabel, secrets.clientToHostKey);
            KeySchedule.Expand(pairSecret, KeySchedule.PairClientToHostIvLabel, secrets.clientToHostIv);
            KeySchedule.Expand(pairSecret, KeySchedule.PairHostToClientKeyLabel, secrets.hostToClientKey);
            KeySchedule.Expand(pairSecret, KeySchedule.PairHostToClientIvLabel, secrets.hostToClientIv);
            return secrets;
        }
        catch (CryptographicException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pairSecret);
            if (shared is not null)
            {
                CryptographicOperations.ZeroMemory(shared);
            }
        }
    }

    // Signs context ‖ T and seals the signature after the 20-byte head already written in message.
    public static bool SignAndSeal(
        IDeviceKey key,
        ReadOnlySpan<byte> context,
        ReadOnlySpan<byte> transcript,
        PairingSecrets secrets,
        bool hostToClient,
        Span<byte> message
    )
    {
        Span<byte> content = stackalloc byte[context.Length + TranscriptBytes];
        context.CopyTo(content);
        transcript.CopyTo(content[context.Length..]);
        Span<byte> signature = stackalloc byte[SecureLimits.SignatureBytes];
        if (key.Sign(content, signature) != KeyStoreStatus.Ok)
        {
            return false;
        }

        int head = SecureLimits.HeaderBytes + SecureLimits.PairingIdBytes;
        secrets.Seal(hostToClient, signature, message[..head], message[head..MessageBytes]);
        return true;
    }

    // Opens a PairConfirm or PairDone and checks the peer's signature over context ‖ T.
    public static bool OpenAndVerify(
        SecureMessage message,
        PairingSecrets secrets,
        bool hostToClient,
        ReadOnlySpan<byte> peerKey,
        ReadOnlySpan<byte> context,
        ReadOnlySpan<byte> transcript
    )
    {
        Span<byte> signature = stackalloc byte[SecureLimits.SignatureBytes];
        if (!secrets.TryOpen(hostToClient, message.Sealed, message.Head, signature))
        {
            return false;
        }

        Span<byte> content = stackalloc byte[context.Length + TranscriptBytes];
        context.CopyTo(content);
        transcript.CopyTo(content[context.Length..]);
        return P256.Verify(peerKey, content, signature);
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(clientToHostKey);
        CryptographicOperations.ZeroMemory(clientToHostIv);
        CryptographicOperations.ZeroMemory(hostToClientKey);
        CryptographicOperations.ZeroMemory(hostToClientIv);
    }

    // Each direction seals exactly one message, so its IV is its nonce.
    private void Seal(bool hostToClient, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData, Span<byte> sealedPart)
    {
        using var aes = new AesGcm(hostToClient ? hostToClientKey : clientToHostKey, SecureLimits.TagBytes);
        aes.Encrypt(
            hostToClient ? hostToClientIv : clientToHostIv,
            plaintext,
            sealedPart[..plaintext.Length],
            sealedPart.Slice(plaintext.Length, SecureLimits.TagBytes),
            associatedData
        );
    }

    private bool TryOpen(
        bool hostToClient,
        ReadOnlySpan<byte> sealedPart,
        ReadOnlySpan<byte> associatedData,
        Span<byte> plaintext
    )
    {
        if (sealedPart.Length != plaintext.Length + SecureLimits.TagBytes)
        {
            return false;
        }

        try
        {
            using var aes = new AesGcm(hostToClient ? hostToClientKey : clientToHostKey, SecureLimits.TagBytes);
            aes.Decrypt(
                hostToClient ? hostToClientIv : clientToHostIv,
                sealedPart[..plaintext.Length],
                sealedPart[plaintext.Length..],
                plaintext,
                associatedData
            );
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
