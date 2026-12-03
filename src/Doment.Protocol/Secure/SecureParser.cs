using System.Buffers.Binary;

namespace Doment.Protocol.Secure;

public static class SecureParser
{
    internal const byte Magic0 = 0x44;
    internal const byte Magic1 = 0x4D;
    internal const byte Version = 1;

    internal const int HostHelloHeadBytes =
        SecureLimits.HeaderBytes + SecureLimits.ConnectionIdBytes + 1 + SecureLimits.RandomBytes + SecureLimits.EphemeralKeyBytes;
    internal const int ConnectionHeadBytes = SecureLimits.HeaderBytes + SecureLimits.ConnectionIdBytes;
    internal const int SealedIdentityBytes = SecureLimits.IdentityKeyBytes + SecureLimits.SignatureBytes + SecureLimits.TagBytes;
    internal const int HostHelloBytes = HostHelloHeadBytes + SealedIdentityBytes;
    internal const int ClientFinishBytes = ConnectionHeadBytes + SealedIdentityBytes;
    internal const int HandshakeRefusedBytes = ConnectionHeadBytes + 1 + SecureLimits.TagBytes;
    internal const int ReasonMessageBytes = SecureLimits.HeaderBytes + 1;
    internal const int RetryBytes = SecureLimits.HeaderBytes + SecureLimits.TokenBytes;
    internal const int MinSealedBytes = SecureLimits.SealedHeaderBytes + SecureLimits.TagBytes;
    internal const byte MaxChannel = 8;
    internal const int PairHeadBytes = SecureLimits.HeaderBytes + SecureLimits.PairingIdBytes;
    internal const int PairNameOffset = PairHeadBytes + SecureLimits.IdentityKeyBytes + SecureLimits.EphemeralKeyBytes;
    internal const int PairCommitMinBytes = PairNameOffset + 1 + SecureLimits.CommitmentBytes;
    internal const int PairValueBytes = PairHeadBytes + SecureLimits.NonceBytes;
    internal const int PairSealedBytes = PairHeadBytes + SecureLimits.SignatureBytes + SecureLimits.TagBytes;
    internal const int PairRefusedBytes = PairHeadBytes + 1;
    internal const byte MaxPairRefusedReason = 4;

    public static SecureRejection Parse(ReadOnlySpan<byte> datagram, out SecureMessage message)
    {
        message = default;
        if (datagram.Length < SecureLimits.HeaderBytes)
        {
            return SecureRejection.Short;
        }

        if (datagram[0] != Magic0 || datagram[1] != Magic1)
        {
            return SecureRejection.Magic;
        }

        if (datagram[2] != Version)
        {
            return SecureRejection.Version;
        }

        if (datagram.Length > SecureLimits.MaxDatagram)
        {
            return IsKnown(datagram[3]) ? SecureRejection.Length : SecureRejection.Type;
        }

        return (SecureType)datagram[3] switch
        {
            SecureType.ClientHello => ParseClientHello(datagram, out message),
            SecureType.HostHello => ParseHostHello(datagram, out message),
            SecureType.ClientFinish => ParseConnectionMessage(SecureType.ClientFinish, ClientFinishBytes, datagram, out message),
            SecureType.HandshakeRefused => ParseConnectionMessage(
                SecureType.HandshakeRefused,
                HandshakeRefusedBytes,
                datagram,
                out message
            ),
            SecureType.Sealed => ParseSealed(datagram, out message),
            SecureType.HelloRefused => ParseReason(SecureType.HelloRefused, 1, datagram, out message),
            SecureType.Retry => ParseRetry(datagram, out message),
            SecureType.PairHello => ParsePairHello(datagram, out message),
            SecureType.PairCommit => ParsePairCommit(datagram, out message),
            SecureType.PairNonce or SecureType.PairReveal => ParsePairValue(datagram, out message),
            SecureType.PairConfirm or SecureType.PairDone => ParsePairSealed(datagram, out message),
            SecureType.PairRefused => ParsePairRefused(datagram, out message),
            SecureType.Closed => ParseReason(SecureType.Closed, 1, datagram, out message),
            SecureType.Denied => ParseReason(SecureType.Denied, MaxChannel, datagram, out message),
            _ => SecureRejection.Type,
        };
    }

    private static bool IsKnown(byte type) =>
        (SecureType)type
            is SecureType.ClientHello
                or SecureType.HostHello
                or SecureType.ClientFinish
                or SecureType.Sealed
                or SecureType.HandshakeRefused
                or SecureType.HelloRefused
                or SecureType.Retry
                or SecureType.PairHello
                or SecureType.PairCommit
                or SecureType.PairNonce
                or SecureType.PairReveal
                or SecureType.PairConfirm
                or SecureType.PairDone
                or SecureType.PairRefused
                or SecureType.Closed
                or SecureType.Denied;

    private static SecureRejection ParseClientHello(ReadOnlySpan<byte> datagram, out SecureMessage message)
    {
        message = default;
        if (datagram.Length != SecureLimits.PaddedBytes)
        {
            return SecureRejection.Length;
        }

        int at = SecureLimits.HeaderBytes;
        int suiteCount = datagram[at];
        if (suiteCount is < 1 or > SecureLimits.MaxSuites)
        {
            return SecureRejection.SuiteCount;
        }

        at++;
        ReadOnlySpan<byte> suites = datagram.Slice(at, suiteCount);
        at += suiteCount;
        ReadOnlySpan<byte> random = datagram.Slice(at, SecureLimits.RandomBytes);
        at += SecureLimits.RandomBytes;
        ReadOnlySpan<byte> ephemeralKey = datagram.Slice(at, SecureLimits.EphemeralKeyBytes);
        at += SecureLimits.EphemeralKeyBytes;
        int tokenLength = datagram[at];
        if (tokenLength is not 0 and not SecureLimits.TokenBytes)
        {
            return SecureRejection.TokenLength;
        }

        at++;
        ReadOnlySpan<byte> token = datagram.Slice(at, tokenLength);
        at += tokenLength;
        if (datagram[at..].ContainsAnyExcept((byte)0))
        {
            return SecureRejection.Padding;
        }

        message = new SecureMessage
        {
            Type = SecureType.ClientHello,
            Suites = suites,
            Random = random,
            EphemeralKey = ephemeralKey,
            Token = token,
        };
        return SecureRejection.None;
    }

    private static SecureRejection ParseHostHello(ReadOnlySpan<byte> datagram, out SecureMessage message)
    {
        message = default;
        if (datagram.Length != HostHelloBytes)
        {
            return SecureRejection.Length;
        }

        uint connectionId = BinaryPrimitives.ReadUInt32BigEndian(datagram[SecureLimits.HeaderBytes..]);
        if (connectionId == 0)
        {
            return SecureRejection.ConnectionId;
        }

        int at = ConnectionHeadBytes;
        byte suite = datagram[at];
        at++;
        ReadOnlySpan<byte> random = datagram.Slice(at, SecureLimits.RandomBytes);
        at += SecureLimits.RandomBytes;
        ReadOnlySpan<byte> ephemeralKey = datagram.Slice(at, SecureLimits.EphemeralKeyBytes);
        message = new SecureMessage
        {
            Type = SecureType.HostHello,
            ConnectionId = connectionId,
            Suite = suite,
            Random = random,
            EphemeralKey = ephemeralKey,
            Head = datagram[..HostHelloHeadBytes],
            Sealed = datagram[HostHelloHeadBytes..],
        };
        return SecureRejection.None;
    }

    private static SecureRejection ParseConnectionMessage(
        SecureType type,
        int length,
        ReadOnlySpan<byte> datagram,
        out SecureMessage message
    )
    {
        message = default;
        if (datagram.Length != length)
        {
            return SecureRejection.Length;
        }

        uint connectionId = BinaryPrimitives.ReadUInt32BigEndian(datagram[SecureLimits.HeaderBytes..]);
        if (connectionId == 0)
        {
            return SecureRejection.ConnectionId;
        }

        message = new SecureMessage
        {
            Type = type,
            ConnectionId = connectionId,
            Head = datagram[..ConnectionHeadBytes],
            Sealed = datagram[ConnectionHeadBytes..],
        };
        return SecureRejection.None;
    }

    private static SecureRejection ParseSealed(ReadOnlySpan<byte> datagram, out SecureMessage message)
    {
        message = default;
        if (datagram.Length < MinSealedBytes)
        {
            return SecureRejection.Length;
        }

        uint connectionId = BinaryPrimitives.ReadUInt32BigEndian(datagram[SecureLimits.HeaderBytes..]);
        if (connectionId == 0)
        {
            return SecureRejection.ConnectionId;
        }

        message = new SecureMessage
        {
            Type = SecureType.Sealed,
            ConnectionId = connectionId,
            PacketNumber = BinaryPrimitives.ReadUInt64BigEndian(datagram[ConnectionHeadBytes..]),
            Head = datagram[..SecureLimits.SealedHeaderBytes],
            Sealed = datagram[SecureLimits.SealedHeaderBytes..],
        };
        return SecureRejection.None;
    }

    private static SecureRejection ParseReason(SecureType type, byte max, ReadOnlySpan<byte> datagram, out SecureMessage message)
    {
        message = default;
        if (datagram.Length != ReasonMessageBytes)
        {
            return SecureRejection.Length;
        }

        byte value = datagram[SecureLimits.HeaderBytes];
        if (value < 1 || value > max)
        {
            return SecureRejection.Reason;
        }

        message =
            type == SecureType.Denied
                ? new SecureMessage { Type = type, Channel = value }
                : new SecureMessage { Type = type, Reason = value };
        return SecureRejection.None;
    }

    private static SecureRejection ParseRetry(ReadOnlySpan<byte> datagram, out SecureMessage message)
    {
        message = default;
        if (datagram.Length != RetryBytes)
        {
            return SecureRejection.Length;
        }

        message = new SecureMessage { Type = SecureType.Retry, Token = datagram[SecureLimits.HeaderBytes..] };
        return SecureRejection.None;
    }

    private static SecureRejection ParsePairHello(ReadOnlySpan<byte> datagram, out SecureMessage message)
    {
        message = default;
        if (datagram.Length != SecureLimits.PaddedBytes)
        {
            return SecureRejection.Length;
        }

        SecureRejection keys = ParsePairKeys(datagram, out int nameEnd);
        if (keys != SecureRejection.None)
        {
            return keys;
        }

        if (datagram[nameEnd..].ContainsAnyExcept((byte)0))
        {
            return SecureRejection.Padding;
        }

        message = PairKeysMessage(SecureType.PairHello, datagram, nameEnd, default);
        return SecureRejection.None;
    }

    private static SecureRejection ParsePairCommit(ReadOnlySpan<byte> datagram, out SecureMessage message)
    {
        message = default;
        if (datagram.Length < PairCommitMinBytes)
        {
            return SecureRejection.Length;
        }

        int nameLength = datagram[PairNameOffset];
        if (nameLength is < 1 or > SecureLimits.MaxNameBytes)
        {
            return SecureRejection.Name;
        }

        if (datagram.Length != PairCommitMinBytes + nameLength)
        {
            return SecureRejection.Length;
        }

        SecureRejection keys = ParsePairKeys(datagram, out int nameEnd);
        if (keys != SecureRejection.None)
        {
            return keys;
        }

        message = PairKeysMessage(SecureType.PairCommit, datagram, nameEnd, datagram[nameEnd..]);
        return SecureRejection.None;
    }

    private static SecureRejection ParsePairKeys(ReadOnlySpan<byte> datagram, out int nameEnd)
    {
        nameEnd = 0;
        ReadOnlySpan<byte> identityKey = datagram.Slice(PairHeadBytes, SecureLimits.IdentityKeyBytes);
        if (!identityKey.StartsWith(SecureLimits.SpkiPrefix) || identityKey[SecureLimits.SpkiPrefix.Length] != 0x04)
        {
            return SecureRejection.IdentityKey;
        }

        int nameLength = datagram[PairNameOffset];
        if (nameLength is < 1 or > SecureLimits.MaxNameBytes)
        {
            return SecureRejection.Name;
        }

        if (!DeviceName.IsValid(datagram.Slice(PairNameOffset + 1, nameLength)))
        {
            return SecureRejection.Name;
        }

        nameEnd = PairNameOffset + 1 + nameLength;
        return SecureRejection.None;
    }

    private static SecureMessage PairKeysMessage(
        SecureType type,
        ReadOnlySpan<byte> datagram,
        int nameEnd,
        ReadOnlySpan<byte> commitment
    ) =>
        new()
        {
            Type = type,
            PairingId = datagram.Slice(SecureLimits.HeaderBytes, SecureLimits.PairingIdBytes),
            IdentityKey = datagram.Slice(PairHeadBytes, SecureLimits.IdentityKeyBytes),
            EphemeralKey = datagram.Slice(PairHeadBytes + SecureLimits.IdentityKeyBytes, SecureLimits.EphemeralKeyBytes),
            Name = datagram[(PairNameOffset + 1)..nameEnd],
            Commitment = commitment,
        };

    private static SecureRejection ParsePairValue(ReadOnlySpan<byte> datagram, out SecureMessage message)
    {
        message = default;
        if (datagram.Length != PairValueBytes)
        {
            return SecureRejection.Length;
        }

        message = new SecureMessage
        {
            Type = (SecureType)datagram[3],
            PairingId = datagram.Slice(SecureLimits.HeaderBytes, SecureLimits.PairingIdBytes),
            Nonce = datagram[PairHeadBytes..],
        };
        return SecureRejection.None;
    }

    private static SecureRejection ParsePairSealed(ReadOnlySpan<byte> datagram, out SecureMessage message)
    {
        message = default;
        if (datagram.Length != PairSealedBytes)
        {
            return SecureRejection.Length;
        }

        message = new SecureMessage
        {
            Type = (SecureType)datagram[3],
            PairingId = datagram.Slice(SecureLimits.HeaderBytes, SecureLimits.PairingIdBytes),
            Head = datagram[..PairHeadBytes],
            Sealed = datagram[PairHeadBytes..],
        };
        return SecureRejection.None;
    }

    private static SecureRejection ParsePairRefused(ReadOnlySpan<byte> datagram, out SecureMessage message)
    {
        message = default;
        if (datagram.Length != PairRefusedBytes)
        {
            return SecureRejection.Length;
        }

        byte reason = datagram[PairHeadBytes];
        if (reason is < 1 or > MaxPairRefusedReason)
        {
            return SecureRejection.Reason;
        }

        message = new SecureMessage
        {
            Type = SecureType.PairRefused,
            PairingId = datagram.Slice(SecureLimits.HeaderBytes, SecureLimits.PairingIdBytes),
            Reason = reason,
        };
        return SecureRejection.None;
    }
}
