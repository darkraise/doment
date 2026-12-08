using System.Text;
using Doment.Protocol.Control;
using Doment.Protocol.Secure;

namespace Doment.Protocol.Tests;

/// <summary>
/// Acceptance tests of the device-identity-sessions spec for the protocol parsers (A11, A12). Expectations are
/// literal values taken from sections 5, 6 and 10 of the spec.
/// </summary>
public sealed class DeviceIdentitySessionsProtocolAcceptance
{
    // Section 5: header 4, pairing id 16, identity key 91, ephemeral key 65, then the name's length byte.
    private const int PairNameLengthOffset = 4 + 16 + 91 + 65;

    private static byte[] Identity(byte seed)
    {
        var key = new byte[91];
        SecureLimits.SpkiPrefix.CopyTo(key);
        key[26] = 0x04;
        for (int i = 27; i < key.Length; i++)
        {
            key[i] = (byte)(seed + i);
        }

        return key;
    }

    private static byte[] Filled(int length, byte seed)
    {
        var bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = (byte)(seed ^ (i * 7));
        }

        return bytes;
    }

    private static byte[] Ephemeral(byte seed)
    {
        byte[] key = Filled(65, seed);
        key[0] = 0x04;
        return key;
    }

    private static byte[] PairHello(string name = "laptop")
    {
        var buffer = new byte[1300];
        int length = SecureWriter.WritePairHello(buffer, Filled(16, 1), Identity(2), Ephemeral(3), Encoding.UTF8.GetBytes(name));
        return buffer.AsSpan(0, length).ToArray();
    }

    private static byte[] PairCommit(string name = "studio")
    {
        var buffer = new byte[400];
        int length = SecureWriter.WritePairCommit(
            buffer,
            Filled(16, 1),
            Identity(2),
            Ephemeral(3),
            Encoding.UTF8.GetBytes(name),
            Filled(32, 9)
        );
        return buffer.AsSpan(0, length).ToArray();
    }

    // Replaces the name of a PairHello with the given bytes, writing the length byte as given.
    private static byte[] WithName(byte[] hello, byte[] name, int? declared = null)
    {
        byte[] copy = (byte[])hello.Clone();
        copy[PairNameLengthOffset] = (byte)(declared ?? name.Length);
        Array.Clear(copy, PairNameLengthOffset + 1, 80);
        name.CopyTo(copy, PairNameLengthOffset + 1);
        return copy;
    }

    public static TheoryData<string, byte[]> BadNames =>
        new()
        {
            { "control character BEL", Encoding.UTF8.GetBytes("lap\atop") },
            { "C1 control U+0085", Encoding.UTF8.GetBytes("lap\u0085top") },
            { "DEL", Encoding.UTF8.GetBytes("lap\u007ftop") },
            { "right-to-left override U+202E", Encoding.UTF8.GetBytes("lap‮top") },
            { "zero width joiner U+200D", Encoding.UTF8.GetBytes("lap‍top") },
            { "invalid UTF-8 0xFF", new byte[] { 0x6C, 0xFF, 0x70 } },
            { "truncated UTF-8 sequence", new byte[] { 0x6C, 0xE2, 0x82 } },
            { "65 bytes", Encoding.ASCII.GetBytes(new string('a', 65)) },
            { "empty", Array.Empty<byte>() },
        };

    [Theory]
    [MemberData(nameof(BadNames))]
    public void a11_pair_hello_with_a_name_that_breaks_the_rules_is_rejected(string kind, byte[] name)
    {
        byte[] datagram = WithName(PairHello(), name);

        SecureRejection rejection = SecureParser.Parse(datagram, out _);

        Assert.True(rejection != SecureRejection.None, $"a PairHello with {kind} was accepted");
    }

    [Fact]
    public void a11_a_64_byte_name_with_spaces_is_accepted_and_a_65_byte_one_is_not()
    {
        byte[] ok = WithName(PairHello(), Encoding.ASCII.GetBytes(new string('a', 30) + " " + new string('b', 33)));
        byte[] tooLong = WithName(PairHello(), Encoding.ASCII.GetBytes(new string('a', 30) + " " + new string('b', 34)));

        Assert.Equal(SecureRejection.None, SecureParser.Parse(ok, out SecureMessage message));
        Assert.Equal(64, message.Name.Length);
        Assert.NotEqual(SecureRejection.None, SecureParser.Parse(tooLong, out _));
    }

    [Fact]
    public void a11_pair_commit_with_a_bad_name_is_rejected()
    {
        byte[] commit = PairCommit();
        byte[] bad = new byte[commit.Length];
        commit.CopyTo(bad, 0);
        bad[PairNameLengthOffset + 3] = 0x07;

        Assert.Equal(SecureRejection.None, SecureParser.Parse(commit, out _));
        Assert.NotEqual(SecureRejection.None, SecureParser.Parse(bad, out _));
    }

    [Theory]
    [InlineData(0, 0x31)]
    [InlineData(5, 0x00)]
    [InlineData(25, 0x01)]
    [InlineData(26, 0x02)]
    [InlineData(26, 0x00)]
    public void a11_pair_hello_with_an_identity_key_without_the_p256_prefix_is_rejected(int index, byte value)
    {
        byte[] datagram = PairHello();
        datagram[4 + 16 + index] = value;

        Assert.Equal(SecureRejection.IdentityKey, SecureParser.Parse(datagram, out _));
    }

    [Fact]
    public void a11_pair_hello_with_a_valid_identity_key_is_accepted()
    {
        Assert.Equal(SecureRejection.None, SecureParser.Parse(PairHello(), out SecureMessage message));
        Assert.Equal(SecureType.PairHello, message.Type);
        Assert.Equal(Encoding.UTF8.GetBytes("laptop"), message.Name.ToArray());
        Assert.Equal(Identity(2), message.IdentityKey.ToArray());
    }

    // ---- A12 ---------------------------------------------------------------------------------------------------

    private static List<byte[]> SecureSamples()
    {
        var samples = new List<byte[]>();
        var buffer = new byte[1300];
        void Add(int length, int pad = 0)
        {
            var bytes = new byte[length + pad];
            buffer.AsSpan(0, length).CopyTo(bytes);
            for (int i = length; i < bytes.Length; i++)
            {
                bytes[i] = (byte)(i * 31);
            }

            samples.Add(bytes);
        }

        Add(SecureWriter.WriteClientHello(buffer, [1], Filled(32, 4), Ephemeral(5), []));
        Add(SecureWriter.WriteClientHello(buffer, [1, 2, 3, 4, 5, 6, 7, 8], Filled(32, 4), Ephemeral(5), Filled(32, 6)));
        Add(SecureWriter.WriteHostHelloHead(buffer, 0x01020304, 1, Filled(32, 7), Ephemeral(8)), 91 + 64 + 16);
        Add(SecureWriter.WriteConnectionHead(buffer, SecureType.ClientFinish, 0x01020304), 91 + 64 + 16);
        Add(SecureWriter.WriteConnectionHead(buffer, SecureType.HandshakeRefused, 0x01020304), 1 + 16);
        Add(SecureWriter.WriteHelloRefused(buffer, 1));
        Add(SecureWriter.WriteRetry(buffer, Filled(32, 3)));
        Add(SecureWriter.WriteSealedHeader(buffer, 7, 123456789), 100 + 16);
        Add(SecureWriter.WriteSealedHeader(buffer, 7, 0), 16 + 1168);
        Add(SecureWriter.WriteClosed(buffer, 1));
        Add(SecureWriter.WriteDenied(buffer, 2));
        Add(SecureWriter.WritePairHello(buffer, Filled(16, 1), Identity(2), Ephemeral(3), "laptop"u8));
        Add(SecureWriter.WritePairCommit(buffer, Filled(16, 1), Identity(2), Ephemeral(3), "studio"u8, Filled(32, 9)));
        Add(SecureWriter.WritePairNonce(buffer, Filled(16, 1), Filled(32, 2)));
        Add(SecureWriter.WritePairReveal(buffer, Filled(16, 1), Filled(32, 2)));
        Add(SecureWriter.WritePairHead(buffer, SecureType.PairConfirm, Filled(16, 1)), 64 + 16);
        Add(SecureWriter.WritePairHead(buffer, SecureType.PairDone, Filled(16, 1)), 64 + 16);
        for (byte reason = 1; reason <= 4; reason++)
        {
            Add(SecureWriter.WritePairRefused(buffer, Filled(16, 1), reason));
        }

        return samples;
    }

    private static List<byte[]> ControlSamples()
    {
        var samples = new List<byte[]>();
        var buffer = new byte[ControlLimits.MaxFrameBytes];
        byte[] id = Encoding.ASCII.GetBytes("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567ABCDEFGHIJKLMNOPQRST");
        void Add(int length) => samples.Add(buffer.AsSpan(0, length).ToArray());

        Add(ControlWriter.WriteOpenPairing(buffer, 120));
        Add(ControlWriter.WritePairingAnswer(buffer, true));
        Add(ControlWriter.WritePairingAnswer(buffer, false));
        Add(ControlWriter.WriteListDevices(buffer));
        Add(ControlWriter.WriteRevoke(buffer, "ABCD-EFGH-IJKL-MNOP"u8));
        Add(ControlWriter.WritePairingWaiting(buffer, 120));
        Add(ControlWriter.WritePairingRequest(buffer, id, 492817, "laptop"u8));
        foreach (PairingOutcome outcome in Enum.GetValues<PairingOutcome>())
        {
            Add(
                ControlWriter.WritePairingResult(
                    buffer,
                    outcome,
                    outcome == PairingOutcome.ListNotWritten ? "/tmp/x/paired-devices.json"u8 : [],
                    outcome == PairingOutcome.ListNotWritten ? "Is a directory"u8 : []
                )
            );
        }

        Add(ControlWriter.WriteDevice(buffer, id, 1_764_756_000, "laptop"u8));
        Add(ControlWriter.WriteDeviceListEnd(buffer));
        foreach (RevokeOutcome outcome in Enum.GetValues<RevokeOutcome>())
        {
            Add(
                ControlWriter.WriteRevokeResult(
                    buffer,
                    outcome,
                    3,
                    outcome is RevokeOutcome.NoDevice or RevokeOutcome.Ambiguous ? [] : id,
                    outcome is RevokeOutcome.NoDevice or RevokeOutcome.Ambiguous ? [] : "laptop"u8,
                    outcome == RevokeOutcome.ListNotWritten ? "/tmp/x/paired-devices.json"u8 : [],
                    outcome == RevokeOutcome.ListNotWritten ? "Is a directory"u8 : []
                )
            );
        }

        return samples;
    }

    [Fact]
    public void a12_the_secure_parser_accepts_every_message_its_writer_produces()
    {
        List<byte[]> samples = SecureSamples();
        Assert.True(samples.Count >= 20);

        foreach (byte[] sample in samples)
        {
            Assert.Equal(SecureRejection.None, SecureParser.Parse(sample, out SecureMessage message));
            Assert.Equal((SecureType)sample[3], message.Type);
        }
    }

    [Fact]
    public void a12_the_control_parser_accepts_every_message_its_writer_produces()
    {
        List<byte[]> samples = ControlSamples();
        Assert.True(samples.Count >= 18);

        foreach (byte[] sample in samples)
        {
            ControlRejection rejection = ControlParser.Parse(sample, out ControlMessage message);
            Assert.True(
                rejection == ControlRejection.None,
                $"{(ControlType)sample[2]} frame {Convert.ToHexString(sample)} was rejected as {rejection}"
            );
            Assert.Equal((ControlType)sample[2], message.Type);
        }
    }

    private static int Mutate(Random random, byte[] sample, byte[] buffer)
    {
        int length = random.Next(5) switch
        {
            0 => random.Next(0, buffer.Length),
            1 => random.Next(0, sample.Length + 1),
            _ => sample.Length,
        };
        for (int i = 0; i < length; i++)
        {
            buffer[i] = i < sample.Length ? sample[i] : (byte)random.Next(256);
        }

        int edits = random.Next(0, 4);
        for (int e = 0; e < edits && length > 0; e++)
        {
            int at = random.Next(5) == 0 ? random.Next(Math.Min(length, 8)) : random.Next(length);
            buffer[at] = random.Next(3) switch
            {
                0 => (byte)random.Next(256),
                1 => (byte)(buffer[at] ^ (1 << random.Next(8))),
                _ => (byte)(random.Next(2) == 0 ? 0 : 255),
            };
        }

        return length;
    }

    [Fact]
    public void a12_the_secure_parser_returns_a_rejection_identifier_and_never_throws_on_1000000_inputs()
    {
        List<byte[]> samples = SecureSamples();
        var random = new Random(20261203);
        var buffer = new byte[1400];
        int accepted = 0;
        int rejected = 0;

        for (int i = 0; i < 1_000_000; i++)
        {
            int length;
            if (random.Next(3) == 0)
            {
                length = random.Next(0, 1400);
                random.NextBytes(buffer.AsSpan(0, length));
                if (length >= 4 && random.Next(2) == 0)
                {
                    buffer[0] = 0x44;
                    buffer[1] = 0x4D;
                    buffer[2] = 1;
                    buffer[3] = (byte)random.Next(18, 44);
                }
            }
            else
            {
                length = Mutate(random, samples[random.Next(samples.Count)], buffer);
            }

            SecureRejection rejection = SecureParser.Parse(buffer.AsSpan(0, length), out _);
            if (rejection == SecureRejection.None)
            {
                accepted++;
            }
            else
            {
                rejected++;
                Assert.False(string.IsNullOrEmpty(rejection.Identifier()));
                Assert.NotEqual("none", rejection.Identifier());
            }
        }

        Assert.True(accepted > 1000, $"only {accepted} inputs were accepted: the run does not reach the accept paths");
        Assert.True(rejected > 1000);
    }

    [Fact]
    public void a12_the_control_parser_returns_a_rejection_identifier_and_never_throws_on_1000000_inputs()
    {
        List<byte[]> samples = ControlSamples();
        var random = new Random(20261204);
        var buffer = new byte[ControlLimits.MaxFrameBytes + 64];
        int accepted = 0;
        int rejected = 0;

        for (int i = 0; i < 1_000_000; i++)
        {
            int length;
            if (random.Next(3) == 0)
            {
                length = random.Next(0, 300);
                random.NextBytes(buffer.AsSpan(0, length));
                if (length >= 3 && random.Next(2) == 0)
                {
                    buffer[0] = 0;
                    buffer[1] = (byte)(length - 2);
                    buffer[2] = (byte)random.Next(0, 24);
                }
            }
            else
            {
                length = Mutate(random, samples[random.Next(samples.Count)], buffer);
            }

            ControlRejection rejection = ControlParser.Parse(buffer.AsSpan(0, length), out _);
            if (rejection == ControlRejection.None)
            {
                accepted++;
            }
            else
            {
                rejected++;
                Assert.False(string.IsNullOrEmpty(rejection.Identifier()));
                Assert.NotEqual("none", rejection.Identifier());
            }
        }

        Assert.True(accepted > 1000, $"only {accepted} inputs were accepted: the run does not reach the accept paths");
        Assert.True(rejected > 1000);
    }
}
