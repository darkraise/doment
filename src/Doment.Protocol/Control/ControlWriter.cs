using System.Buffers.Binary;

namespace Doment.Protocol.Control;

public static class ControlWriter
{
    public static int WriteOpenPairing(Span<byte> frame, ushort seconds) => WriteSeconds(frame, ControlType.OpenPairing, seconds);

    public static int WritePairingAnswer(Span<byte> frame, bool accept)
    {
        var w = new Writer(frame, ControlType.PairingAnswer);
        w.Byte(accept ? (byte)1 : (byte)0);
        return w.Finish();
    }

    public static int WriteListDevices(Span<byte> frame) => new Writer(frame, ControlType.ListDevices).Finish();

    public static int WriteRevoke(Span<byte> frame, ReadOnlySpan<byte> typedId)
    {
        var w = new Writer(frame, ControlType.Revoke);
        w.Text(typedId);
        return w.Finish();
    }

    public static int WritePairingWaiting(Span<byte> frame, ushort seconds) =>
        WriteSeconds(frame, ControlType.PairingWaiting, seconds);

    public static int WritePairingRequest(Span<byte> frame, ReadOnlySpan<byte> deviceId, uint code, ReadOnlySpan<byte> name)
    {
        var w = new Writer(frame, ControlType.PairingRequest);
        w.DeviceId(deviceId);
        w.UInt32(code);
        w.Text(name);
        return w.Finish();
    }

    public static int WritePairingResult(
        Span<byte> frame,
        PairingOutcome outcome,
        ReadOnlySpan<byte> path,
        ReadOnlySpan<byte> cause
    )
    {
        var w = new Writer(frame, ControlType.PairingResult);
        w.Byte((byte)outcome);
        w.Text(path);
        w.Text(cause);
        return w.Finish();
    }

    public static int WriteDevice(Span<byte> frame, ReadOnlySpan<byte> deviceId, long pairedAt, ReadOnlySpan<byte> name)
    {
        var w = new Writer(frame, ControlType.Device);
        w.DeviceId(deviceId);
        w.Int64(pairedAt);
        w.Text(name);
        return w.Finish();
    }

    public static int WriteDeviceListEnd(Span<byte> frame) => new Writer(frame, ControlType.DeviceListEnd).Finish();

    /// <param name="deviceId">The 52-byte id, or empty when there is no device (written as 52 zero bytes).</param>
    public static int WriteRevokeResult(
        Span<byte> frame,
        RevokeOutcome outcome,
        ushort sessions,
        ReadOnlySpan<byte> deviceId,
        ReadOnlySpan<byte> name,
        ReadOnlySpan<byte> path,
        ReadOnlySpan<byte> cause
    )
    {
        var w = new Writer(frame, ControlType.RevokeResult);
        w.Byte((byte)outcome);
        w.UInt16(sessions);
        if (deviceId.IsEmpty)
        {
            w.Zeros(ControlLimits.DeviceIdBytes);
        }
        else
        {
            w.DeviceId(deviceId);
        }

        w.Text(name);
        w.Text(path);
        w.Text(cause);
        return w.Finish();
    }

    private static int WriteSeconds(Span<byte> frame, ControlType type, ushort seconds)
    {
        var w = new Writer(frame, type);
        w.UInt16(seconds);
        return w.Finish();
    }

    private ref struct Writer
    {
        private readonly Span<byte> frame;
        private int at;

        public Writer(Span<byte> frame, ControlType type)
        {
            this.frame = frame;
            frame[ControlLimits.PrefixBytes] = (byte)type;
            at = ControlLimits.PrefixBytes + 1;
        }

        public void Byte(byte value) => frame[at++] = value;

        public void UInt16(ushort value)
        {
            BinaryPrimitives.WriteUInt16BigEndian(frame[at..], value);
            at += 2;
        }

        public void UInt32(uint value)
        {
            BinaryPrimitives.WriteUInt32BigEndian(frame[at..], value);
            at += 4;
        }

        public void Int64(long value)
        {
            BinaryPrimitives.WriteInt64BigEndian(frame[at..], value);
            at += 8;
        }

        public void DeviceId(ReadOnlySpan<byte> id)
        {
            if (id.Length != ControlLimits.DeviceIdBytes)
            {
                throw new ArgumentException($"device id of {id.Length} bytes, expected 52", nameof(id));
            }

            id.CopyTo(frame[at..]);
            at += id.Length;
        }

        public void Zeros(int count)
        {
            frame.Slice(at, count).Clear();
            at += count;
        }

        public void Text(ReadOnlySpan<byte> text)
        {
            UInt16(checked((ushort)text.Length));
            text.CopyTo(frame[at..]);
            at += text.Length;
        }

        public readonly int Finish()
        {
            int length = at - ControlLimits.PrefixBytes;
            if (length > ControlLimits.MaxFrameLength)
            {
                throw new ArgumentException("frame above 4,096 bytes", nameof(frame));
            }

            BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)length);
            return at;
        }
    }
}
