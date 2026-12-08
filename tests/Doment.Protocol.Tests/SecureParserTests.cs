using Doment.Protocol.Secure;

namespace Doment.Protocol.Tests;

public sealed class SecureParserTests
{
    public static TheoryData<string, SecureRejection, string> RejectionCases =>
        new()
        {
            { "3-byte datagram", SecureRejection.Short, "short" },
            { "bad magic", SecureRejection.Magic, "magic" },
            { "wire-format-0 Hello", SecureRejection.Version, "version" },
            { "type 27", SecureRejection.Type, "type" },
            { "ClientHello of 1199 bytes", SecureRejection.Length, "length" },
            { "ClientHello with a non-zero padding byte", SecureRejection.Padding, "padding" },
            { "suite count 0", SecureRejection.SuiteCount, "suite-count" },
            { "suite count 9", SecureRejection.SuiteCount, "suite-count" },
            { "token length 16", SecureRejection.TokenLength, "token-length" },
            { "HostHello with connection id 0", SecureRejection.ConnectionId, "connection-id" },
            { "Closed with reason 2", SecureRejection.Reason, "reason" },
            { "Denied with channel 9", SecureRejection.Reason, "reason" },
        };

    [Theory]
    [MemberData(nameof(RejectionCases))]
    public void Rejections(string datagram, SecureRejection expected, string identifier)
    {
        byte[] bytes = Datagram(datagram);

        SecureRejection actual = SecureParser.Parse(bytes, out _);

        Assert.Equal(expected, actual);
        Assert.Equal(identifier, actual.Identifier());
    }

    [Theory]
    [InlineData(1201)]
    [InlineData(1232)]
    public void a1_a_sealed_datagram_above_1200_bytes_is_rejected_as_length(int bytes)
    {
        var datagram = new byte[bytes];
        SecureWriter.WriteSealedHeader(datagram, 7, 1);

        SecureRejection actual = SecureParser.Parse(datagram, out _);

        Assert.Equal(SecureRejection.Length, actual);
        Assert.Equal("length", actual.Identifier());
        Assert.Equal(SecureRejection.None, SecureParser.Parse(datagram.AsSpan(0, 1200), out SecureMessage largest));
        Assert.Equal(SecureType.Sealed, largest.Type);
    }

    [Fact]
    public void NeverThrowsOnSeededInput()
    {
        var samples = SecureWriterTests.All().ToArray();
        var random = new Random(1);
        var buffer = new byte[1300 + 64];
        int accepted = 0;
        int rejected = 0;

        for (int i = 0; i < 1_000_000; i++)
        {
            byte[] sample = samples[random.Next(samples.Length)];
            int length;
            switch (random.Next(4))
            {
                case 0:
                    length = random.Next(0, 1301);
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

            if (SecureParser.Parse(buffer.AsSpan(0, length), out _) == SecureRejection.None)
            {
                accepted++;
            }
            else
            {
                rejected++;
            }
        }

        Assert.Equal(1_000_000, accepted + rejected);
        Assert.True(accepted > 0, "no mutated message parsed");
        Assert.True(rejected > 0, "no input was rejected");
    }

    private static byte[] Datagram(string name)
    {
        switch (name)
        {
            case "3-byte datagram":
                return [0x44, 0x4D, 1];
            case "bad magic":
                return Changed("ClientHello", 1, 0x4E);
            case "wire-format-0 Hello":
                // Magic, version 0, type 1 (Hello), session 7, then frames 10, 30 fps, 64 x 64.
                return [0x44, 0x4D, 0, 1, 0, 0, 0, 7, 0, 0, 0, 10, 0, 30, 0, 64, 0, 64];
            case "type 27":
                return Changed("Closed", 3, 27);
            case "ClientHello of 1199 bytes":
                return SecureWriterTests.Build("ClientHello")[..1199];
            case "ClientHello with a non-zero padding byte":
                return Changed("ClientHello", 1199, 1);
            case "suite count 0":
                return Changed("ClientHello", 4, 0);
            case "suite count 9":
                return Changed("ClientHello", 4, 9);
            case "token length 16":
                return Changed("ClientHello", 4 + 1 + 2 + 32 + 65, 16);
            case "HostHello with connection id 0":
                byte[] hostHello = SecureWriterTests.Build("HostHello");
                hostHello.AsSpan(4, 4).Clear();
                return hostHello;
            case "Closed with reason 2":
                return Changed("Closed", 4, 2);
            case "Denied with channel 9":
                return Changed("Denied", 4, 9);
            default:
                throw new ArgumentOutOfRangeException(nameof(name), name, null);
        }
    }

    private static byte[] Changed(string message, int index, byte value)
    {
        byte[] bytes = SecureWriterTests.Build(message);
        bytes[index] = value;
        return bytes;
    }
}
