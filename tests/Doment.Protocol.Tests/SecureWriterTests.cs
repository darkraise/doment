using Doment.Protocol.Secure;

namespace Doment.Protocol.Tests;

public sealed class SecureWriterTests
{
    private const uint ConnectionId = 0x0A0B0C0D;
    private const ulong PacketNumber = 0x0102030405060708;

    private static readonly string[] Names =
    [
        "ClientHello",
        "ClientHello with token",
        "HostHello",
        "ClientFinish",
        "Sealed",
        "HandshakeRefused",
        "HelloRefused",
        "Retry",
        "Closed",
        "Denied",
    ];

    public static TheoryData<string> Messages => [.. Names];

    internal static IEnumerable<byte[]> All() => Names.Select(Build);

    internal static byte[] Suites => [1, 7];

    internal static byte[] Random => Fill(SecureLimits.RandomBytes, 3);

    internal static byte[] EphemeralKey => Fill(SecureLimits.EphemeralKeyBytes, 5);

    internal static byte[] Token => Fill(SecureLimits.TokenBytes, 11);

    internal static byte[] Build(string name)
    {
        var buffer = new byte[SecureLimits.MaxDatagram];
        int length = name switch
        {
            "ClientHello" => SecureWriter.WriteClientHello(buffer, Suites, Random, EphemeralKey, []),
            "ClientHello with token" => SecureWriter.WriteClientHello(buffer, Suites, Random, EphemeralKey, Token),
            "HostHello" => WithSealed(
                buffer,
                SecureWriter.WriteHostHelloHead(buffer, ConnectionId, 1, Random, EphemeralKey),
                171
            ),
            "ClientFinish" => WithSealed(
                buffer,
                SecureWriter.WriteConnectionHead(buffer, SecureType.ClientFinish, ConnectionId),
                171
            ),
            "Sealed" => WithSealed(buffer, SecureWriter.WriteSealedHeader(buffer, ConnectionId, PacketNumber), 1184),
            "HandshakeRefused" => WithSealed(
                buffer,
                SecureWriter.WriteConnectionHead(buffer, SecureType.HandshakeRefused, ConnectionId),
                17
            ),
            "HelloRefused" => SecureWriter.WriteHelloRefused(buffer, 1),
            "Retry" => SecureWriter.WriteRetry(buffer, Token),
            "Closed" => SecureWriter.WriteClosed(buffer, 1),
            "Denied" => SecureWriter.WriteDenied(buffer, 2),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
        };
        return buffer[..length];
    }

    [Theory]
    [MemberData(nameof(Messages))]
    public void WrittenMessagesParse(string name)
    {
        byte[] datagram = Build(name);

        SecureRejection rejection = SecureParser.Parse(datagram, out var message);

        Assert.Equal(SecureRejection.None, rejection);
        switch (name)
        {
            case "ClientHello":
            case "ClientHello with token":
                Assert.Equal(SecureType.ClientHello, message.Type);
                Assert.Equal(1200, datagram.Length);
                Assert.Equal(Suites, message.Suites.ToArray());
                Assert.Equal(Random, message.Random.ToArray());
                Assert.Equal(EphemeralKey, message.EphemeralKey.ToArray());
                Assert.Equal(name == "ClientHello" ? [] : Token, message.Token.ToArray());
                break;
            case "HostHello":
                Assert.Equal(SecureType.HostHello, message.Type);
                Assert.Equal(ConnectionId, message.ConnectionId);
                Assert.Equal(1, message.Suite);
                Assert.Equal(Random, message.Random.ToArray());
                Assert.Equal(EphemeralKey, message.EphemeralKey.ToArray());
                AssertHeadAndSealed(datagram, message, 106, 171);
                break;
            case "ClientFinish":
                Assert.Equal(SecureType.ClientFinish, message.Type);
                Assert.Equal(ConnectionId, message.ConnectionId);
                AssertHeadAndSealed(datagram, message, 8, 171);
                break;
            case "Sealed":
                Assert.Equal(SecureType.Sealed, message.Type);
                Assert.Equal(1200, datagram.Length);
                Assert.Equal(ConnectionId, message.ConnectionId);
                Assert.Equal(PacketNumber, message.PacketNumber);
                AssertHeadAndSealed(datagram, message, 16, 1184);
                break;
            case "HandshakeRefused":
                Assert.Equal(SecureType.HandshakeRefused, message.Type);
                Assert.Equal(ConnectionId, message.ConnectionId);
                AssertHeadAndSealed(datagram, message, 8, 17);
                break;
            case "HelloRefused":
                Assert.Equal(SecureType.HelloRefused, message.Type);
                Assert.Equal(1, message.Reason);
                break;
            case "Retry":
                Assert.Equal(SecureType.Retry, message.Type);
                Assert.Equal(Token, message.Token.ToArray());
                break;
            case "Closed":
                Assert.Equal(SecureType.Closed, message.Type);
                Assert.Equal(1, message.Reason);
                break;
            case "Denied":
                Assert.Equal(SecureType.Denied, message.Type);
                Assert.Equal(2, message.Channel);
                break;
            default:
                Assert.Fail($"no case {name}");
                break;
        }
    }

    private static void AssertHeadAndSealed(byte[] datagram, SecureMessage message, int head, int sealedBytes)
    {
        Assert.Equal(head + sealedBytes, datagram.Length);
        Assert.Equal(datagram[..head], message.Head.ToArray());
        Assert.Equal(Fill(sealedBytes, 13), message.Sealed.ToArray());
    }

    private static int WithSealed(byte[] buffer, int head, int sealedBytes)
    {
        Fill(sealedBytes, 13).CopyTo(buffer, head);
        return head + sealedBytes;
    }

    private static byte[] Fill(int length, int step)
    {
        var bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = (byte)(1 + (i * step));
        }

        return bytes;
    }
}
