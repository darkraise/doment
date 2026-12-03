namespace Doment.Protocol.Secure;

public enum SecureType : byte
{
    ClientHello = 20,
    HostHello = 21,
    ClientFinish = 22,
    Sealed = 23,
    HandshakeRefused = 24,
    HelloRefused = 25,
    Retry = 26,
    PairHello = 30,
    PairCommit = 31,
    PairNonce = 32,
    PairReveal = 33,
    PairConfirm = 34,
    PairDone = 35,
    PairRefused = 36,
    Closed = 40,
    Denied = 41,
}

public enum SecureRejection
{
    None,

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1720",
        Justification = "The wire format names this rejection `short`."
    )]
    Short,

    Magic,
    Version,
    Type,
    Length,
    Padding,
    SuiteCount,
    TokenLength,
    ConnectionId,
    IdentityKey,
    Name,
    Reason,
}

public static class SecureLimits
{
    public const int HeaderBytes = 4;
    public const int SealedHeaderBytes = 16;
    public const int TagBytes = 16;
    public const int MaxDatagram = 1232;
    public const int PaddedBytes = 1200;
    public const int EphemeralKeyBytes = 65;
    public const int IdentityKeyBytes = 91;
    public const int SignatureBytes = 64;
    public const int RandomBytes = 32;
    public const int TokenBytes = 32;
    public const int PairingIdBytes = 16;
    public const int NonceBytes = 32;
    public const int CommitmentBytes = 32;
    public const int MaxSuites = 8;
    public const int MaxNameBytes = 64;
    public const int ConnectionIdBytes = 4;

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Style",
        "IDE0300",
        Justification = "Doment.Protocol takes no collection expressions (DOMENT034)."
    )]
    public static ReadOnlySpan<byte> SpkiPrefix =>
        new byte[]
        {
            0x30,
            0x59,
            0x30,
            0x13,
            0x06,
            0x07,
            0x2A,
            0x86,
            0x48,
            0xCE,
            0x3D,
            0x02,
            0x01,
            0x06,
            0x08,
            0x2A,
            0x86,
            0x48,
            0xCE,
            0x3D,
            0x03,
            0x01,
            0x07,
            0x03,
            0x42,
            0x00,
        };
}

public readonly ref struct SecureMessage
{
    public SecureType Type { get; init; }

    public uint ConnectionId { get; init; }

    public ReadOnlySpan<byte> Suites { get; init; }

    public ReadOnlySpan<byte> Random { get; init; }

    public ReadOnlySpan<byte> EphemeralKey { get; init; }

    public ReadOnlySpan<byte> Token { get; init; }

    public byte Suite { get; init; }

    public ReadOnlySpan<byte> IdentityKey { get; init; }

    public ReadOnlySpan<byte> Name { get; init; }

    public ReadOnlySpan<byte> Commitment { get; init; }

    public ReadOnlySpan<byte> Nonce { get; init; }

    public ReadOnlySpan<byte> PairingId { get; init; }

    public byte Reason { get; init; }

    public byte Channel { get; init; }

    public ulong PacketNumber { get; init; }

    public ReadOnlySpan<byte> Sealed { get; init; }

    public ReadOnlySpan<byte> Head { get; init; }
}

public static class SecureIdentifiers
{
    public static string Identifier(this SecureRejection r) =>
        r switch
        {
            SecureRejection.None => "none",
            SecureRejection.Short => "short",
            SecureRejection.Magic => "magic",
            SecureRejection.Version => "version",
            SecureRejection.Type => "type",
            SecureRejection.Length => "length",
            SecureRejection.Padding => "padding",
            SecureRejection.SuiteCount => "suite-count",
            SecureRejection.TokenLength => "token-length",
            SecureRejection.ConnectionId => "connection-id",
            SecureRejection.IdentityKey => "identity-key",
            SecureRejection.Name => "name",
            SecureRejection.Reason => "reason",
            _ => throw new ArgumentOutOfRangeException(nameof(r), r, null),
        };
}
