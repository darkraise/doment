using System.Buffers.Binary;
using System.Text;
using Doment.Protocol.Control;

namespace Doment.Protocol.Tests;

public sealed class ControlFrameTests
{
    private static readonly byte[] DeviceId = Encoding.ASCII.GetBytes("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567ABCDEFGHIJKLMNOPQRST");

    private static readonly byte[] Name = Encoding.UTF8.GetBytes("my laptop é");
    private static readonly byte[] TypedId = Encoding.UTF8.GetBytes("abcd-efgh");
    private static readonly byte[] Path = Encoding.UTF8.GetBytes("/var/lib/doment/paired-devices.json");
    private static readonly byte[] Cause = Encoding.UTF8.GetBytes("disk full");

    public static TheoryData<string> Frames
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (ControlType type in Enum.GetValues<ControlType>())
            {
                data.Add(type.ToString());
            }

            foreach (PairingOutcome outcome in Enum.GetValues<PairingOutcome>())
            {
                data.Add($"PairingResult {outcome}");
            }

            foreach (RevokeOutcome outcome in Enum.GetValues<RevokeOutcome>())
            {
                data.Add($"RevokeResult {outcome}");
            }

            return data;
        }
    }

    public static TheoryData<string, ControlRejection, string> RejectionCases =>
        new()
        {
            { "1-byte frame", ControlRejection.Short, "short" },
            { "type 5", ControlRejection.Type, "type" },
            { "ListDevices with a length of 4", ControlRejection.Length, "length" },
            { "OpenPairing with 3 body bytes", ControlRejection.Body, "body" },
            { "PairingRequest with a bad name", ControlRejection.Text, "text" },
            { "PairingResult with outcome 8", ControlRejection.Outcome, "outcome" },
            { "PairingRequest with code 1000000", ControlRejection.Body, "body" },
            { "Device paired after year 9999", ControlRejection.Body, "body" },
            { "RevokeResult Revoked with no device", ControlRejection.Text, "text" },
            { "RevokeResult ListNotWritten with no device", ControlRejection.Text, "text" },
        };

    private static IEnumerable<byte[]> All() => Frames.Select(row => Build((string)row.Data));

    private static byte[] Build(string name)
    {
        var frame = new byte[4098];
        int length = name switch
        {
            "OpenPairing" => ControlWriter.WriteOpenPairing(frame, 120),
            "PairingAnswer" => ControlWriter.WritePairingAnswer(frame, true),
            "ListDevices" => ControlWriter.WriteListDevices(frame),
            "Revoke" => ControlWriter.WriteRevoke(frame, TypedId),
            "PairingWaiting" => ControlWriter.WritePairingWaiting(frame, 119),
            "PairingRequest" => ControlWriter.WritePairingRequest(frame, DeviceId, 492817, Name),
            "PairingResult" => ControlWriter.WritePairingResult(frame, PairingOutcome.Paired, Path, Cause),
            "Device" => ControlWriter.WriteDevice(frame, DeviceId, 1796312264, Name),
            "DeviceListEnd" => ControlWriter.WriteDeviceListEnd(frame),
            "RevokeResult" => ControlWriter.WriteRevokeResult(frame, RevokeOutcome.Revoked, 2, DeviceId, Name, Path, Cause),
            _ when name.StartsWith("PairingResult ", StringComparison.Ordinal) => ControlWriter.WritePairingResult(
                frame,
                Enum.Parse<PairingOutcome>(name[14..]),
                Path,
                Cause
            ),
            _ when name.StartsWith("RevokeResult ", StringComparison.Ordinal) => RevokeResult(
                frame,
                Enum.Parse<RevokeOutcome>(name[13..])
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
        };
        return frame[..length];
    }

    private static int RevokeResult(byte[] frame, RevokeOutcome outcome) =>
        outcome == RevokeOutcome.Revoked || outcome == RevokeOutcome.ListNotWritten
            ? ControlWriter.WriteRevokeResult(frame, outcome, 1, DeviceId, Name, Path, Cause)
            : ControlWriter.WriteRevokeResult(frame, outcome, 0, [], [], [], []);

    [Theory]
    [MemberData(nameof(Frames))]
    public void WrittenFramesParse(string name)
    {
        byte[] frame = Build(name);

        ControlRejection rejection = ControlParser.Parse(frame, out var message);

        Assert.Equal(ControlRejection.None, rejection);
        Assert.Equal(frame.Length - 2, ControlParser.FrameLength(frame));
        string type = name.Split(' ')[0];
        Assert.Equal(Enum.Parse<ControlType>(type), message.Type);
        switch (type)
        {
            case "OpenPairing":
                Assert.Equal(120, message.Seconds);
                break;
            case "PairingAnswer":
                Assert.True(message.Accept);
                break;
            case "Revoke":
                Assert.Equal(TypedId, message.Text.ToArray());
                break;
            case "PairingWaiting":
                Assert.Equal(119, message.Seconds);
                break;
            case "PairingRequest":
                Assert.Equal(DeviceId, message.DeviceId.ToArray());
                Assert.Equal(492817u, message.Code);
                Assert.Equal(Name, message.Name.ToArray());
                break;
            case "PairingResult":
                PairingOutcome expected = name.Contains(' ', StringComparison.Ordinal)
                    ? Enum.Parse<PairingOutcome>(name[14..])
                    : PairingOutcome.Paired;
                Assert.Equal((byte)expected, message.Outcome);
                Assert.Equal(Path, message.Path.ToArray());
                Assert.Equal(Cause, message.Cause.ToArray());
                break;
            case "Device":
                Assert.Equal(DeviceId, message.DeviceId.ToArray());
                Assert.Equal(1796312264, message.PairedAt);
                Assert.Equal(Name, message.Name.ToArray());
                break;
            case "RevokeResult":
                RevokeOutcome outcome = name.Contains(' ', StringComparison.Ordinal)
                    ? Enum.Parse<RevokeOutcome>(name[13..])
                    : RevokeOutcome.Revoked;
                Assert.Equal((byte)outcome, message.Outcome);
                bool device = outcome is RevokeOutcome.Revoked or RevokeOutcome.ListNotWritten;
                Assert.Equal(device ? (name.Contains(' ', StringComparison.Ordinal) ? 1 : 2) : 0, message.Sessions);
                Assert.Equal(device ? DeviceId : [], message.DeviceId.ToArray());
                Assert.Equal(device ? Name : [], message.Name.ToArray());
                Assert.Equal(device ? Path : [], message.Path.ToArray());
                Assert.Equal(device ? Cause : [], message.Cause.ToArray());
                break;
            default:
                Assert.Equal(3, frame.Length);
                break;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4097)]
    public void FrameLengthRefusesPrefix(int prefix)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)prefix);

        Assert.Equal(-1, ControlParser.FrameLength(bytes));
    }

    [Theory]
    [MemberData(nameof(RejectionCases))]
    public void FrameRejections(string frame, ControlRejection expected, string identifier)
    {
        byte[] bytes = Frame(frame);

        ControlRejection actual = ControlParser.Parse(bytes, out _);

        Assert.Equal(expected, actual);
        Assert.Equal(identifier, actual.Identifier());
    }

    [Fact]
    public void NeverThrowsOnSeededFrames()
    {
        var samples = All().ToArray();
        var random = new Random(1);
        var buffer = new byte[4098 + 64];
        int accepted = 0;
        int rejected = 0;

        for (int i = 0; i < 1_000_000; i++)
        {
            byte[] sample = samples[random.Next(samples.Length)];
            int length;
            switch (random.Next(4))
            {
                case 0:
                    length = random.Next(0, 300);
                    random.NextBytes(buffer.AsSpan(0, length));
                    break;
                case 1:
                    sample.CopyTo(buffer, 0);
                    length = sample.Length;
                    buffer[random.Next(length)] = (byte)random.Next(256);
                    break;
                case 2:
                    sample.CopyTo(buffer, 0);
                    length = random.Next(sample.Length);
                    break;
                default:
                    sample.CopyTo(buffer, 0);
                    int extra = random.Next(1, 65);
                    random.NextBytes(buffer.AsSpan(sample.Length, extra));
                    length = sample.Length + extra;
                    break;
            }

            if (ControlParser.Parse(buffer.AsSpan(0, length), out _) == ControlRejection.None)
            {
                accepted++;
            }
            else
            {
                rejected++;
            }

            ControlParser.FrameLength(buffer.AsSpan(0, length));
        }

        Assert.Equal(1_000_000, accepted + rejected);
        Assert.True(accepted > 0, "no mutated frame parsed");
        Assert.True(rejected > 0, "no input was rejected");
    }

    private static byte[] Frame(string name)
    {
        switch (name)
        {
            case "1-byte frame":
                return [0];
            case "type 5":
                byte[] typed = Build("ListDevices");
                typed[2] = 5;
                return typed;
            case "ListDevices with a length of 4":
                byte[] listed = Build("ListDevices");
                listed[1] = 4;
                return listed;
            case "OpenPairing with 3 body bytes":
                return [0, 4, (byte)ControlType.OpenPairing, 0, 120, 0];
            case "PairingRequest with a bad name":
                byte[] request = Build("PairingRequest");
                request[^1] = 0x07;
                return request;
            case "PairingResult with outcome 8":
                byte[] result = Build("PairingResult");
                result[3] = 8;
                return result;
            case "PairingRequest with code 1000000":
                return Written(f => ControlWriter.WritePairingRequest(f, DeviceId, 1_000_000, Name));
            case "Device paired after year 9999":
                return Written(f => ControlWriter.WriteDevice(f, DeviceId, 253402300800, Name));
            case "RevokeResult Revoked with no device":
                return Written(f => ControlWriter.WriteRevokeResult(f, RevokeOutcome.Revoked, 1, [], [], Path, Cause));
            case "RevokeResult ListNotWritten with no device":
                return Written(f => ControlWriter.WriteRevokeResult(f, RevokeOutcome.ListNotWritten, 1, [], [], Path, Cause));
            default:
                throw new ArgumentOutOfRangeException(nameof(name), name, null);
        }
    }

    private static byte[] Written(Func<byte[], int> write)
    {
        var frame = new byte[4098];
        return frame[..write(frame)];
    }
}
