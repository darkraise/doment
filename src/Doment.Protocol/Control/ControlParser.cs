using System.Buffers.Binary;
using System.Text.Unicode;
using Doment.Protocol.Secure;

namespace Doment.Protocol.Control;

public static class ControlParser
{
    public static int FrameLength(ReadOnlySpan<byte> prefix)
    {
        if (prefix.Length < ControlLimits.PrefixBytes)
        {
            return -1;
        }

        int length = BinaryPrimitives.ReadUInt16BigEndian(prefix);
        return length is < 1 or > ControlLimits.MaxFrameLength ? -1 : length;
    }

    public static ControlRejection Parse(ReadOnlySpan<byte> frame, out ControlMessage message)
    {
        message = default;
        if (frame.Length < ControlLimits.PrefixBytes + 1)
        {
            return ControlRejection.Short;
        }

        int length = FrameLength(frame);
        if (length < 0 || length != frame.Length - ControlLimits.PrefixBytes)
        {
            return ControlRejection.Length;
        }

        var type = (ControlType)frame[ControlLimits.PrefixBytes];
        var body = new Reader(frame[(ControlLimits.PrefixBytes + 1)..]);
        return type switch
        {
            ControlType.OpenPairing or ControlType.PairingWaiting => ParseSeconds(type, body, out message),
            ControlType.PairingAnswer => ParseAnswer(body, out message),
            ControlType.ListDevices or ControlType.DeviceListEnd => ParseEmpty(type, body, out message),
            ControlType.Revoke => ParseRevoke(body, out message),
            ControlType.PairingRequest => ParsePairingRequest(body, out message),
            ControlType.PairingResult => ParsePairingResult(body, out message),
            ControlType.Device => ParseDevice(body, out message),
            ControlType.RevokeResult => ParseRevokeResult(body, out message),
            _ => ControlRejection.Type,
        };
    }

    private static ControlRejection ParseSeconds(ControlType type, Reader body, out ControlMessage message)
    {
        message = default;
        if (!body.TryUInt16(out ushort seconds) || !body.AtEnd)
        {
            return ControlRejection.Body;
        }

        message = new ControlMessage { Type = type, Seconds = seconds };
        return ControlRejection.None;
    }

    private static ControlRejection ParseAnswer(Reader body, out ControlMessage message)
    {
        message = default;
        if (!body.TryByte(out byte answer) || !body.AtEnd || answer > 1)
        {
            return ControlRejection.Body;
        }

        message = new ControlMessage { Type = ControlType.PairingAnswer, Accept = answer == 1 };
        return ControlRejection.None;
    }

    private static ControlRejection ParseEmpty(ControlType type, Reader body, out ControlMessage message)
    {
        message = default;
        if (!body.AtEnd)
        {
            return ControlRejection.Body;
        }

        message = new ControlMessage { Type = type };
        return ControlRejection.None;
    }

    private static ControlRejection ParseRevoke(Reader body, out ControlMessage message)
    {
        message = default;
        if (!body.TryText(out var text) || !body.AtEnd)
        {
            return ControlRejection.Body;
        }

        if (!Utf8.IsValid(text))
        {
            return ControlRejection.Text;
        }

        message = new ControlMessage { Type = ControlType.Revoke, Text = text };
        return ControlRejection.None;
    }

    private static ControlRejection ParsePairingRequest(Reader body, out ControlMessage message)
    {
        message = default;
        if (
            !body.TryBytes(ControlLimits.DeviceIdBytes, out var deviceId)
            || !body.TryUInt32(out uint code)
            || !body.TryText(out var name)
            || !body.AtEnd
            || code > ControlLimits.MaxCode
        )
        {
            return ControlRejection.Body;
        }

        if (!IsDeviceId(deviceId) || !DeviceName.IsValid(name))
        {
            return ControlRejection.Text;
        }

        message = new ControlMessage
        {
            Type = ControlType.PairingRequest,
            DeviceId = deviceId,
            Code = code,
            Name = name,
        };
        return ControlRejection.None;
    }

    private static ControlRejection ParsePairingResult(Reader body, out ControlMessage message)
    {
        message = default;
        if (!body.TryByte(out byte outcome) || !body.TryText(out var path) || !body.TryText(out var cause) || !body.AtEnd)
        {
            return ControlRejection.Body;
        }

        if (outcome is < (byte)PairingOutcome.Paired or > (byte)PairingOutcome.ListNotWritten)
        {
            return ControlRejection.Outcome;
        }

        if (!Utf8.IsValid(path) || !Utf8.IsValid(cause))
        {
            return ControlRejection.Text;
        }

        message = new ControlMessage
        {
            Type = ControlType.PairingResult,
            Outcome = outcome,
            Path = path,
            Cause = cause,
        };
        return ControlRejection.None;
    }

    private static ControlRejection ParseDevice(Reader body, out ControlMessage message)
    {
        message = default;
        if (
            !body.TryBytes(ControlLimits.DeviceIdBytes, out var deviceId)
            || !body.TryInt64(out long pairedAt)
            || !body.TryText(out var name)
            || !body.AtEnd
            || pairedAt is < ControlLimits.MinPairedAt or > ControlLimits.MaxPairedAt
        )
        {
            return ControlRejection.Body;
        }

        if (!IsDeviceId(deviceId) || !DeviceName.IsValid(name))
        {
            return ControlRejection.Text;
        }

        message = new ControlMessage
        {
            Type = ControlType.Device,
            DeviceId = deviceId,
            PairedAt = pairedAt,
            Name = name,
        };
        return ControlRejection.None;
    }

    private static ControlRejection ParseRevokeResult(Reader body, out ControlMessage message)
    {
        message = default;
        if (
            !body.TryByte(out byte outcome)
            || !body.TryUInt16(out ushort sessions)
            || !body.TryBytes(ControlLimits.DeviceIdBytes, out var deviceId)
            || !body.TryText(out var name)
            || !body.TryText(out var path)
            || !body.TryText(out var cause)
            || !body.AtEnd
        )
        {
            return ControlRejection.Body;
        }

        if (outcome is < (byte)RevokeOutcome.Revoked or > (byte)RevokeOutcome.Ambiguous)
        {
            return ControlRejection.Outcome;
        }

        bool noDevice = !deviceId.ContainsAnyExcept((byte)0);
        bool needsDevice = outcome is (byte)RevokeOutcome.Revoked or (byte)RevokeOutcome.ListNotWritten;
        bool deviceValid = noDevice ? name.IsEmpty && !needsDevice : IsDeviceId(deviceId) && DeviceName.IsValid(name);
        if (!deviceValid || !Utf8.IsValid(path) || !Utf8.IsValid(cause))
        {
            return ControlRejection.Text;
        }

        message = new ControlMessage
        {
            Type = ControlType.RevokeResult,
            Outcome = outcome,
            Sessions = sessions,
            DeviceId = noDevice ? default : deviceId,
            Name = name,
            Path = path,
            Cause = cause,
        };
        return ControlRejection.None;
    }

    private static bool IsDeviceId(ReadOnlySpan<byte> id)
    {
        foreach (byte b in id)
        {
            if (b is not (>= (byte)'A' and <= (byte)'Z') and not (>= (byte)'2' and <= (byte)'7'))
            {
                return false;
            }
        }

        return true;
    }

    private ref struct Reader(ReadOnlySpan<byte> body)
    {
        private ReadOnlySpan<byte> rest = body;

        public readonly bool AtEnd => rest.IsEmpty;

        public bool TryBytes(int count, out ReadOnlySpan<byte> bytes)
        {
            if (rest.Length < count)
            {
                bytes = default;
                return false;
            }

            bytes = rest[..count];
            rest = rest[count..];
            return true;
        }

        public bool TryByte(out byte value)
        {
            bool ok = TryBytes(1, out var bytes);
            value = ok ? bytes[0] : (byte)0;
            return ok;
        }

        public bool TryUInt16(out ushort value)
        {
            bool ok = TryBytes(2, out var bytes);
            value = ok ? BinaryPrimitives.ReadUInt16BigEndian(bytes) : (ushort)0;
            return ok;
        }

        public bool TryUInt32(out uint value)
        {
            bool ok = TryBytes(4, out var bytes);
            value = ok ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : 0;
            return ok;
        }

        public bool TryInt64(out long value)
        {
            bool ok = TryBytes(8, out var bytes);
            value = ok ? BinaryPrimitives.ReadInt64BigEndian(bytes) : 0;
            return ok;
        }

        public bool TryText(out ReadOnlySpan<byte> text)
        {
            text = default;
            return TryUInt16(out ushort length) && TryBytes(length, out text);
        }
    }
}
