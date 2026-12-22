using System.Buffers.Binary;
using System.Security.Cryptography;
using Doment.Protocol.Secure;

namespace Doment.Core.Security;

public sealed class RecordDirection
{
    internal const int EpochShift = 22;
    internal const int MaxPlaintext = SecureLimits.MaxDatagram - SecureLimits.SealedHeaderBytes - SecureLimits.TagBytes;

    private readonly byte[] epochZeroSecret;
    private ulong lastTaken;

    private RecordDirection(byte[] epochZeroSecret, ulong firstPacketNumber)
    {
        this.epochZeroSecret = epochZeroSecret;
        lastTaken = unchecked(firstPacketNumber - 1);
    }

    public static RecordDirection Create(ReadOnlySpan<byte> epochZeroSecret, ulong firstPacketNumber = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(epochZeroSecret.Length, KeySchedule.SecretBytes, nameof(epochZeroSecret));
        return new RecordDirection(epochZeroSecret.ToArray(), firstPacketNumber);
    }

    private bool discarded;

    public RecordSealer NewSealer()
    {
        ObjectDisposedException.ThrowIf(discarded, this);
        return new(this, epochZeroSecret);
    }

    public void Discard()
    {
        discarded = true;
        CryptographicOperations.ZeroMemory(epochZeroSecret);
    }

    internal ulong TakePacketNumber() => Interlocked.Increment(ref lastTaken);
}

public sealed class RecordSealer : IDisposable
{
    private readonly RecordDirection direction;
    private readonly byte[] secret;
    private EpochKey key;
    private ulong epoch;

    internal RecordSealer(RecordDirection direction, ReadOnlySpan<byte> epochZeroSecret)
    {
        this.direction = direction;
        secret = epochZeroSecret.ToArray();
        key = EpochKey.Derive(secret);
    }

    public int Seal(uint connectionId, ReadOnlySpan<byte> plaintext, Span<byte> datagram)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(plaintext.Length, RecordDirection.MaxPlaintext, nameof(plaintext));
        int cipherEnd = SecureLimits.SealedHeaderBytes + plaintext.Length;
        int total = cipherEnd + SecureLimits.TagBytes;
        ArgumentOutOfRangeException.ThrowIfLessThan(datagram.Length, total, nameof(datagram));

        ulong packetNumber = direction.TakePacketNumber();
        ulong packetEpoch = packetNumber >> RecordDirection.EpochShift;
        if (packetEpoch != epoch)
        {
            MoveTo(packetEpoch);
        }

        SecureWriter.WriteSealedHeader(datagram, connectionId, packetNumber);
        key.Seal(
            packetNumber,
            plaintext,
            datagram[SecureLimits.SealedHeaderBytes..cipherEnd],
            datagram[cipherEnd..total],
            datagram[..SecureLimits.SealedHeaderBytes]
        );
        return total;
    }

    public void Dispose()
    {
        key.Dispose();
        CryptographicOperations.ZeroMemory(secret);
    }

    // One sealer serves one thread, whose packet numbers only grow. An earlier epoch means that two threads share the
    // sealer, and the key of that epoch is gone.
    private void MoveTo(ulong packetEpoch)
    {
        if (packetEpoch < epoch)
        {
            throw new InvalidOperationException("the packet number is of an earlier epoch than the sealer's");
        }

        while (epoch < packetEpoch)
        {
            KeySchedule.NextEpoch(secret);
            epoch++;
        }

        key.Dispose();
        key = EpochKey.Derive(secret);
    }
}

internal sealed class EpochKey : IDisposable
{
    private readonly AesGcm aes;
    private readonly byte[] iv;

    private EpochKey(AesGcm aes, byte[] iv)
    {
        this.aes = aes;
        this.iv = iv;
    }

    public static EpochKey Derive(ReadOnlySpan<byte> epochSecret)
    {
        Span<byte> key = stackalloc byte[KeySchedule.KeyBytes];
        var iv = new byte[KeySchedule.IvBytes];
        try
        {
            KeySchedule.Expand(epochSecret, KeySchedule.KeyLabel, key);
            KeySchedule.Expand(epochSecret, KeySchedule.IvLabel, iv);
            return new EpochKey(new AesGcm(key, SecureLimits.TagBytes), iv);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public void Seal(
        ulong packetNumber,
        ReadOnlySpan<byte> plaintext,
        Span<byte> ciphertext,
        Span<byte> tag,
        ReadOnlySpan<byte> associatedData
    )
    {
        Span<byte> nonce = stackalloc byte[KeySchedule.IvBytes];
        WriteNonce(packetNumber, nonce);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
    }

    public bool TryOpen(
        ulong packetNumber,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> tag,
        ReadOnlySpan<byte> associatedData,
        Span<byte> plaintext
    )
    {
        Span<byte> nonce = stackalloc byte[KeySchedule.IvBytes];
        WriteNonce(packetNumber, nonce);
        try
        {
            aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        aes.Dispose();
        CryptographicOperations.ZeroMemory(iv);
    }

    private void WriteNonce(ulong packetNumber, Span<byte> nonce)
    {
        iv.CopyTo(nonce);
        Span<byte> tail = nonce[(KeySchedule.IvBytes - sizeof(ulong))..];
        BinaryPrimitives.WriteUInt64BigEndian(tail, BinaryPrimitives.ReadUInt64BigEndian(tail) ^ packetNumber);
    }
}
