using System.Text;
using Doment.Protocol.Secure;

namespace Doment.Protocol.Tests;

public sealed class PairingFormatTests
{
    private const int NameOffset = 4 + 16 + 91 + 65;

    private static readonly string[] Names =
    [
        "PairHello",
        "PairCommit",
        "PairNonce",
        "PairReveal",
        "PairConfirm",
        "PairDone",
        "PairRefused 1",
        "PairRefused 2",
        "PairRefused 3",
        "PairRefused 4",
    ];

    public static TheoryData<string> Messages => [.. Names];

    internal static readonly (string Label, byte[] Name)[] BadNames =
    [
        ("length 0", []),
        ("65 bytes", Encoding.UTF8.GetBytes(new string('a', 65))),
        ("byte 0x07", [0x61, 0x07]),
        ("byte 0x7F", [0x61, 0x7F]),
        ("U+0085", [0xC2, 0x85]),
        ("U+202E", [0xE2, 0x80, 0xAE]),
        ("invalid C3 28", [0xC3, 0x28]),
    ];

    public static TheoryData<string, SecureRejection, string> RejectionCases
    {
        get
        {
            var data = new TheoryData<string, SecureRejection, string>
            {
                { "identity key first byte", SecureRejection.IdentityKey, "identity-key" },
                { "identity key byte 27 is 0x02", SecureRejection.IdentityKey, "identity-key" },
                { "PairRefused reason 5", SecureRejection.Reason, "reason" },
                { "PairHello padding", SecureRejection.Padding, "padding" },
            };
            foreach (var (label, _) in BadNames)
            {
                data.Add($"name {label}", SecureRejection.Name, "name");
            }

            return data;
        }
    }

    internal static byte[] PairingId => Fill(SecureLimits.PairingIdBytes, 3);

    internal static byte[] IdentityKey
    {
        get
        {
            var key = new byte[SecureLimits.IdentityKeyBytes];
            SecureLimits.SpkiPrefix.CopyTo(key);
            key[26] = 0x04;
            Fill(64, 7).CopyTo(key, 27);
            return key;
        }
    }

    internal static byte[] EphemeralKey => Fill(SecureLimits.EphemeralKeyBytes, 5);

    internal static byte[] DeviceNameBytes => Encoding.UTF8.GetBytes("my laptop é");

    internal static byte[] Commitment => Fill(SecureLimits.CommitmentBytes, 9);

    internal static byte[] Nonce => Fill(SecureLimits.NonceBytes, 11);

    internal static IEnumerable<byte[]> All() => Names.Select(Build);

    internal static byte[] Build(string name)
    {
        var buffer = new byte[SecureLimits.MaxDatagram];
        int length = name switch
        {
            "PairHello" => SecureWriter.WritePairHello(buffer, PairingId, IdentityKey, EphemeralKey, DeviceNameBytes),
            "PairCommit" => SecureWriter.WritePairCommit(
                buffer,
                PairingId,
                IdentityKey,
                EphemeralKey,
                DeviceNameBytes,
                Commitment
            ),
            "PairNonce" => SecureWriter.WritePairNonce(buffer, PairingId, Nonce),
            "PairReveal" => SecureWriter.WritePairReveal(buffer, PairingId, Nonce),
            "PairConfirm" => WithSealed(buffer, SecureWriter.WritePairHead(buffer, SecureType.PairConfirm, PairingId)),
            "PairDone" => WithSealed(buffer, SecureWriter.WritePairHead(buffer, SecureType.PairDone, PairingId)),
            _ when name.StartsWith("PairRefused ", StringComparison.Ordinal) => SecureWriter.WritePairRefused(
                buffer,
                PairingId,
                byte.Parse(name.AsSpan(12), provider: null)
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
        };
        return buffer[..length];
    }

    [Theory]
    [MemberData(nameof(Messages))]
    public void WrittenPairingMessagesParse(string name)
    {
        byte[] datagram = Build(name);

        SecureRejection rejection = SecureParser.Parse(datagram, out var message);

        Assert.Equal(SecureRejection.None, rejection);
        Assert.Equal(PairingId, message.PairingId.ToArray());
        switch (name)
        {
            case "PairHello":
                Assert.Equal(SecureType.PairHello, message.Type);
                Assert.Equal(1200, datagram.Length);
                AssertKeysAndName(message);
                break;
            case "PairCommit":
                Assert.Equal(SecureType.PairCommit, message.Type);
                Assert.Equal(4 + 16 + 91 + 65 + 1 + DeviceNameBytes.Length + 32, datagram.Length);
                AssertKeysAndName(message);
                Assert.Equal(Commitment, message.Commitment.ToArray());
                break;
            case "PairNonce":
            case "PairReveal":
                Assert.Equal(name == "PairNonce" ? SecureType.PairNonce : SecureType.PairReveal, message.Type);
                Assert.Equal(52, datagram.Length);
                Assert.Equal(Nonce, message.Nonce.ToArray());
                break;
            case "PairConfirm":
            case "PairDone":
                Assert.Equal(name == "PairConfirm" ? SecureType.PairConfirm : SecureType.PairDone, message.Type);
                Assert.Equal(100, datagram.Length);
                Assert.Equal(datagram[..20], message.Head.ToArray());
                Assert.Equal(Fill(80, 13), message.Sealed.ToArray());
                break;
            default:
                Assert.Equal(SecureType.PairRefused, message.Type);
                Assert.Equal(21, datagram.Length);
                Assert.Equal(byte.Parse(name.AsSpan(12), provider: null), message.Reason);
                break;
        }
    }

    [Theory]
    [MemberData(nameof(RejectionCases))]
    public void PairingRejections(string datagram, SecureRejection expected, string identifier)
    {
        byte[] bytes = Datagram(datagram);

        SecureRejection actual = SecureParser.Parse(bytes, out _);

        Assert.Equal(expected, actual);
        Assert.Equal(identifier, actual.Identifier());
    }

    [Fact]
    public void NeverThrowsOnSeededPairingInput()
    {
        var samples = All().ToArray();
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

    private static void AssertKeysAndName(SecureMessage message)
    {
        Assert.Equal(IdentityKey, message.IdentityKey.ToArray());
        Assert.Equal(EphemeralKey, message.EphemeralKey.ToArray());
        Assert.Equal(DeviceNameBytes, message.Name.ToArray());
    }

    private static byte[] Datagram(string name)
    {
        byte[] hello = Build("PairHello");
        switch (name)
        {
            case "identity key first byte":
                hello[4 + 16] ^= 0xFF;
                return hello;
            case "identity key byte 27 is 0x02":
                hello[4 + 16 + 26] = 0x02;
                return hello;
            case "PairRefused reason 5":
                byte[] refused = Build("PairRefused 1");
                refused[20] = 5;
                return refused;
            case "PairHello padding":
                hello[1199] = 1;
                return hello;
            default:
                byte[] bad = BadNames.Single(n => $"name {n.Label}" == name).Name;
                hello.AsSpan(NameOffset).Clear();
                hello[NameOffset] = (byte)bad.Length;
                bad.CopyTo(hello, NameOffset + 1);
                return hello;
        }
    }

    private static int WithSealed(byte[] buffer, int head)
    {
        Fill(80, 13).CopyTo(buffer, head);
        return head + 80;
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
