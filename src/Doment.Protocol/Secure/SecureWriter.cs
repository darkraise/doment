using System.Buffers.Binary;

namespace Doment.Protocol.Secure;

public static class SecureWriter
{
    public static int WriteClientHello(
        Span<byte> destination,
        ReadOnlySpan<byte> suites,
        ReadOnlySpan<byte> random,
        ReadOnlySpan<byte> ephemeralKey,
        ReadOnlySpan<byte> token
    )
    {
        if (suites.Length is < 1 or > SecureLimits.MaxSuites)
        {
            throw new ArgumentException("suite count outside 1 to 8", nameof(suites));
        }

        if (token.Length is not 0 and not SecureLimits.TokenBytes)
        {
            throw new ArgumentException("token length other than 0 or 32", nameof(token));
        }

        Span<byte> message = destination[..SecureLimits.PaddedBytes];
        message.Clear();
        WriteHeader(message, SecureType.ClientHello);
        int at = SecureLimits.HeaderBytes;
        message[at++] = (byte)suites.Length;
        suites.CopyTo(message[at..]);
        at += suites.Length;
        at += Copy(random, SecureLimits.RandomBytes, message[at..], nameof(random));
        at += Copy(ephemeralKey, SecureLimits.EphemeralKeyBytes, message[at..], nameof(ephemeralKey));
        message[at++] = (byte)token.Length;
        token.CopyTo(message[at..]);
        return SecureLimits.PaddedBytes;
    }

    public static int WriteHostHelloHead(
        Span<byte> destination,
        uint connectionId,
        byte suite,
        ReadOnlySpan<byte> random,
        ReadOnlySpan<byte> ephemeralKey
    )
    {
        int at = WriteConnectionHead(destination, SecureType.HostHello, connectionId);
        destination[at++] = suite;
        at += Copy(random, SecureLimits.RandomBytes, destination[at..], nameof(random));
        at += Copy(ephemeralKey, SecureLimits.EphemeralKeyBytes, destination[at..], nameof(ephemeralKey));
        return at;
    }

    public static int WriteConnectionHead(Span<byte> destination, SecureType type, uint connectionId)
    {
        WriteHeader(destination, type);
        BinaryPrimitives.WriteUInt32BigEndian(destination[SecureLimits.HeaderBytes..], connectionId);
        return SecureParser.ConnectionHeadBytes;
    }

    public static int WriteHelloRefused(Span<byte> destination, byte reason) =>
        WriteByteMessage(destination, SecureType.HelloRefused, reason);

    public static int WriteRetry(Span<byte> destination, ReadOnlySpan<byte> token)
    {
        WriteHeader(destination, SecureType.Retry);
        return SecureLimits.HeaderBytes
            + Copy(token, SecureLimits.TokenBytes, destination[SecureLimits.HeaderBytes..], nameof(token));
    }

    public static int WriteSealedHeader(Span<byte> destination, uint connectionId, ulong packetNumber)
    {
        int at = WriteConnectionHead(destination, SecureType.Sealed, connectionId);
        BinaryPrimitives.WriteUInt64BigEndian(destination[at..], packetNumber);
        return SecureLimits.SealedHeaderBytes;
    }

    public static int WriteClosed(Span<byte> destination, byte reason) =>
        WriteByteMessage(destination, SecureType.Closed, reason);

    public static int WriteDenied(Span<byte> destination, byte channel) =>
        WriteByteMessage(destination, SecureType.Denied, channel);

    public static int WritePairHello(
        Span<byte> destination,
        ReadOnlySpan<byte> pairingId,
        ReadOnlySpan<byte> identityKey,
        ReadOnlySpan<byte> ephemeralKey,
        ReadOnlySpan<byte> name
    )
    {
        Span<byte> message = destination[..SecureLimits.PaddedBytes];
        message.Clear();
        WritePairKeys(message, SecureType.PairHello, pairingId, identityKey, ephemeralKey, name);
        return SecureLimits.PaddedBytes;
    }

    public static int WritePairCommit(
        Span<byte> destination,
        ReadOnlySpan<byte> pairingId,
        ReadOnlySpan<byte> identityKey,
        ReadOnlySpan<byte> ephemeralKey,
        ReadOnlySpan<byte> name,
        ReadOnlySpan<byte> commitment
    )
    {
        int at = WritePairKeys(destination, SecureType.PairCommit, pairingId, identityKey, ephemeralKey, name);
        return at + Copy(commitment, SecureLimits.CommitmentBytes, destination[at..], nameof(commitment));
    }

    public static int WritePairNonce(Span<byte> destination, ReadOnlySpan<byte> pairingId, ReadOnlySpan<byte> nonce)
    {
        int at = WritePairHead(destination, SecureType.PairNonce, pairingId);
        return at + Copy(nonce, SecureLimits.NonceBytes, destination[at..], nameof(nonce));
    }

    public static int WritePairReveal(Span<byte> destination, ReadOnlySpan<byte> pairingId, ReadOnlySpan<byte> nonce)
    {
        int at = WritePairHead(destination, SecureType.PairReveal, pairingId);
        return at + Copy(nonce, SecureLimits.NonceBytes, destination[at..], nameof(nonce));
    }

    public static int WritePairHead(Span<byte> destination, SecureType type, ReadOnlySpan<byte> pairingId)
    {
        WriteHeader(destination, type);
        return SecureLimits.HeaderBytes
            + Copy(pairingId, SecureLimits.PairingIdBytes, destination[SecureLimits.HeaderBytes..], nameof(pairingId));
    }

    public static int WritePairRefused(Span<byte> destination, ReadOnlySpan<byte> pairingId, byte reason)
    {
        int at = WritePairHead(destination, SecureType.PairRefused, pairingId);
        destination[at] = reason;
        return at + 1;
    }

    private static int WritePairKeys(
        Span<byte> destination,
        SecureType type,
        ReadOnlySpan<byte> pairingId,
        ReadOnlySpan<byte> identityKey,
        ReadOnlySpan<byte> ephemeralKey,
        ReadOnlySpan<byte> name
    )
    {
        if (!DeviceName.IsValid(name))
        {
            throw new ArgumentException("name breaks the device name rules", nameof(name));
        }

        int at = WritePairHead(destination, type, pairingId);
        at += Copy(identityKey, SecureLimits.IdentityKeyBytes, destination[at..], nameof(identityKey));
        at += Copy(ephemeralKey, SecureLimits.EphemeralKeyBytes, destination[at..], nameof(ephemeralKey));
        destination[at++] = (byte)name.Length;
        name.CopyTo(destination[at..]);
        return at + name.Length;
    }

    private static int WriteByteMessage(Span<byte> destination, SecureType type, byte value)
    {
        WriteHeader(destination, type);
        destination[SecureLimits.HeaderBytes] = value;
        return SecureParser.ReasonMessageBytes;
    }

    private static void WriteHeader(Span<byte> destination, SecureType type)
    {
        destination[0] = SecureParser.Magic0;
        destination[1] = SecureParser.Magic1;
        destination[2] = SecureParser.Version;
        destination[3] = (byte)type;
    }

    private static int Copy(ReadOnlySpan<byte> field, int length, Span<byte> destination, string name)
    {
        if (field.Length != length)
        {
            throw new ArgumentException($"field of {field.Length} bytes, expected {length}", name);
        }

        field.CopyTo(destination);
        return length;
    }
}
