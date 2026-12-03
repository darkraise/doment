namespace Doment.Protocol.Control;

public enum ControlType : byte
{
    OpenPairing = 1,
    PairingAnswer = 2,
    ListDevices = 3,
    Revoke = 4,
    PairingWaiting = 16,
    PairingRequest = 17,
    PairingResult = 18,
    Device = 19,
    DeviceListEnd = 20,
    RevokeResult = 21,
}

public enum PairingOutcome : byte
{
    Paired = 1,
    DeclinedHere,
    DeclinedThere,
    Failed,
    Expired,
    WindowOpen,
    ListNotWritten,
}

public enum RevokeOutcome : byte
{
    Revoked = 1,
    ListNotWritten,
    NoDevice,
    Ambiguous,
}

public enum ControlRejection
{
    None,

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1720",
        Justification = "The control format names this rejection `short`."
    )]
    Short,

    Length,
    Type,
    Body,
    Text,
    Outcome,
}

public static class ControlLimits
{
    public const int PrefixBytes = 2;
    public const int MaxFrameLength = 4096;
    public const int MaxFrameBytes = PrefixBytes + MaxFrameLength;
    public const int DeviceIdBytes = 52;
}

public readonly ref struct ControlMessage
{
    public ControlType Type { get; init; }

    public ushort Seconds { get; init; }

    public bool Accept { get; init; }

    public ReadOnlySpan<byte> Text { get; init; }

    public ReadOnlySpan<byte> DeviceId { get; init; }

    public uint Code { get; init; }

    public ReadOnlySpan<byte> Name { get; init; }

    public byte Outcome { get; init; }

    public ushort Sessions { get; init; }

    public long PairedAt { get; init; }

    public ReadOnlySpan<byte> Path { get; init; }

    public ReadOnlySpan<byte> Cause { get; init; }
}

public static class ControlIdentifiers
{
    public static string Identifier(this ControlRejection r) =>
        r switch
        {
            ControlRejection.None => "none",
            ControlRejection.Short => "short",
            ControlRejection.Length => "length",
            ControlRejection.Type => "type",
            ControlRejection.Body => "body",
            ControlRejection.Text => "text",
            ControlRejection.Outcome => "outcome",
            _ => throw new ArgumentOutOfRangeException(nameof(r), r, null),
        };
}
