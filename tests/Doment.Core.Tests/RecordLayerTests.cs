using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using Doment.Core.Security;
using Doment.Protocol.Secure;

namespace Doment.Core.Tests;

public sealed class RecordLayerTests
{
    private const int HeaderBytes = 16;
    private const int TagBytes = 16;
    private const ulong EpochPackets = 1UL << 22;

    private static readonly byte[] Secret = Convert.FromHexString(
        "000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F"
    );

    [Fact]
    public void LabelsAreTheSpecs()
    {
        Assert.Equal("doment v1 key"u8, KeySchedule.KeyLabel);
        Assert.Equal("doment v1 iv"u8, KeySchedule.IvLabel);
        Assert.Equal("doment v1 update"u8, KeySchedule.UpdateLabel);
        Assert.Equal("doment v1 c2h"u8, KeySchedule.ClientToHostLabel);
        Assert.Equal("doment v1 h2c"u8, KeySchedule.HostToClientLabel);
        Assert.Equal("doment v1 hs h2c key"u8, KeySchedule.HandshakeHostToClientKeyLabel);
        Assert.Equal("doment v1 hs h2c iv"u8, KeySchedule.HandshakeHostToClientIvLabel);
        Assert.Equal("doment v1 pair c2h key"u8, KeySchedule.PairClientToHostKeyLabel);
        Assert.Equal("doment v1 pair c2h iv"u8, KeySchedule.PairClientToHostIvLabel);
    }

    [Fact]
    public void NoSealerAfterDiscard()
    {
        RecordDirection direction = RecordDirection.Create(Secret);
        direction.Discard();

        Assert.Throws<ObjectDisposedException>(() => direction.NewSealer());
    }

    // Two threads that share a sealer can hand it their packet numbers in the wrong order around an epoch's end.
    [Fact]
    public void SealerRefusesAnEarlierEpoch()
    {
        RecordDirection direction = RecordDirection.Create(Secret, EpochPackets);
        using RecordSealer sealer = direction.NewSealer();
        var datagram = new byte[HeaderBytes + 5 + TagBytes];
        sealer.Seal(7, "hello"u8, datagram);
        FieldInfo last = typeof(RecordDirection).GetField("lastTaken", BindingFlags.Instance | BindingFlags.NonPublic)!;
        last.SetValue(direction, EpochPackets - 2);
        var refused = new byte[datagram.Length];

        Assert.Throws<InvalidOperationException>(() => sealer.Seal(7, "hello"u8, refused));

        Assert.All(refused, b => Assert.Equal(0, b));
        Assert.Equal(datagram.Length, sealer.Seal(7, "hello"u8, datagram));
    }

    [Fact]
    public void KeyScheduleMatchesRfc5869()
    {
        byte[] inputKey = Convert.FromHexString("0B0B0B0B0B0B0B0B0B0B0B0B0B0B0B0B0B0B0B0B0B0B");
        byte[] salt = Convert.FromHexString("000102030405060708090A0B0C");
        byte[] info = Convert.FromHexString("F0F1F2F3F4F5F6F7F8F9");
        var secret = new byte[32];
        var output = new byte[42];

        KeySchedule.Extract(salt, inputKey, secret);
        KeySchedule.Expand(secret, info, output);

        Assert.Equal("077709362C2E32DF0DDC3F0DC47BBA6390B6C73BB50F9C3122EC844AD7C2B3E5", Convert.ToHexString(secret));
        Assert.Equal(
            "3CB25F25FAACD57A90434F64D0362F2A2D2D0A90CF1A5A4C5DB02D56ECC4C5BF34007208D5B887185865",
            Convert.ToHexString(output)
        );
    }

    [Fact]
    public void SealsAndOpens()
    {
        byte[] plaintext = Plaintext(1168, 1);
        var datagram = new byte[SecureLimits.MaxDatagram];
        RecordDirection direction = RecordDirection.Create(Secret);
        using RecordSealer sealer = direction.NewSealer();

        Assert.Equal(1200, sealer.Seal(7, plaintext, datagram));
        Assert.Equal(SecureRejection.None, SecureParser.Parse(datagram, out SecureMessage message));
        Assert.Equal(SecureType.Sealed, message.Type);
        Assert.Equal(7u, message.ConnectionId);
        Assert.Equal(0ul, message.PacketNumber);

        using var opener = new RecordOpener(Secret);
        var opened = new byte[1200];
        Assert.Equal(OpenStatus.Opened, opener.Open(datagram, opened, out int length));
        Assert.Equal(plaintext, opened.AsSpan(0, length).ToArray());

        Assert.Equal(plaintext, DecryptDirectly(EpochSecret(0), 0, datagram));

        const ulong packetNumber = 0x2A5A5A;
        RecordDirection later = RecordDirection.Create(Secret, packetNumber);
        using RecordSealer laterSealer = later.NewSealer();
        int written = laterSealer.Seal(7, plaintext, datagram);
        Assert.Equal(plaintext, DecryptDirectly(EpochSecret(0), packetNumber, datagram.AsSpan(0, written)));
    }

    [Fact]
    public void a1_sealing_more_than_1168_plaintext_bytes_throws()
    {
        var datagram = new byte[1300];
        RecordDirection direction = RecordDirection.Create(Secret);
        using RecordSealer sealer = direction.NewSealer();

        Assert.Throws<ArgumentOutOfRangeException>(() => sealer.Seal(7, Plaintext(1169, 4), datagram));
        Assert.Equal(1200, sealer.Seal(7, Plaintext(1168, 4), datagram));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(700)]
    [InlineData(1183)]
    [InlineData(1184)]
    [InlineData(1199)]
    public void DropsTamperedAndReplayed(int changedByte)
    {
        byte[] plaintext = Plaintext(1168, 2);
        byte[] datagram = SealAt(0, plaintext);
        byte[] tampered = (byte[])datagram.Clone();
        tampered[changedByte] ^= 0x01;

        using var opener = new RecordOpener(Secret);
        var opened = new byte[1200];
        Assert.Equal(OpenStatus.Failed, opener.Open(tampered, opened, out _));
        Assert.Equal(OpenStatus.Opened, opener.Open(datagram, opened, out int length));
        Assert.Equal(plaintext, opened.AsSpan(0, length).ToArray());
        Assert.Equal(OpenStatus.Replayed, opener.Open(datagram, opened, out _));

        Assert.Equal(OpenStatus.Opened, opener.Open(SealAt(2000, plaintext), opened, out _));
        Assert.Equal(OpenStatus.Replayed, opener.Open(SealAt(975, plaintext), opened, out _));
        Assert.Equal(OpenStatus.Opened, opener.Open(SealAt(977, plaintext), opened, out _));
        Assert.Equal(OpenStatus.Replayed, opener.Open(SealAt(977, plaintext), opened, out _));
    }

    [Fact]
    public void CrossesEpochs()
    {
        const ulong first = 4_194_294;
        RecordDirection direction = RecordDirection.Create(Secret, first);
        var datagrams = new List<byte[]>();
        using (RecordSealer sealer = direction.NewSealer())
        {
            for (int i = 0; i < 20; i++)
            {
                datagrams.Add(Seal(sealer, Plaintext(100, i)));
            }
        }

        var perThread = new List<byte[]>[2];
        var threads = new Thread[2];
        for (int t = 0; t < 2; t++)
        {
            var list = new List<byte[]>();
            perThread[t] = list;
            threads[t] = new Thread(() =>
            {
                using RecordSealer sealer = direction.NewSealer();
                for (int i = 0; i < 10; i++)
                {
                    list.Add(Seal(sealer, Plaintext(100, 1000 + i)));
                }
            });
        }

        foreach (Thread thread in threads)
        {
            thread.Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        datagrams.AddRange(perThread[0]);
        datagrams.AddRange(perThread[1]);
        var byNumber = datagrams.ToDictionary(PacketNumber);
        Assert.Equal(40, byNumber.Count);
        Assert.Equal(first, byNumber.Keys.Min());
        Assert.Equal(first + 39, byNumber.Keys.Max());

        using var opener = new RecordOpener(Secret);
        var opened = new byte[1200];
        foreach (ulong number in byNumber.Keys.OrderDescending())
        {
            Assert.Equal(OpenStatus.Opened, opener.Open(byNumber[number], opened, out _));
        }

        foreach (byte[] datagram in datagrams)
        {
            Assert.Equal(OpenStatus.Replayed, opener.Open(datagram, opened, out _));
        }

        byte[] epochOne = EpochSecret(1);
        Assert.NotNull(DecryptDirectly(epochOne, EpochPackets, byNumber[EpochPackets]));
        Assert.Throws<AuthenticationTagMismatchException>(() =>
            DecryptDirectly(epochOne, EpochPackets - 1, byNumber[EpochPackets - 1])
        );
        Assert.NotNull(DecryptDirectly(EpochSecret(0), EpochPackets - 1, byNumber[EpochPackets - 1]));
    }

    [Fact]
    public void TwoThreadsNeverShareAPacketNumber()
    {
        const int perThread = 500_000;
        RecordDirection direction = RecordDirection.Create(Secret);
        var numbers = new ulong[2][];
        var threads = new Thread[2];
        for (int t = 0; t < 2; t++)
        {
            var taken = new ulong[perThread];
            numbers[t] = taken;
            threads[t] = new Thread(() =>
            {
                using RecordSealer sealer = direction.NewSealer();
                var plaintext = new byte[16];
                var datagram = new byte[SecureLimits.MaxDatagram];
                for (int i = 0; i < perThread; i++)
                {
                    sealer.Seal(9, plaintext, datagram);
                    taken[i] = BinaryPrimitives.ReadUInt64BigEndian(datagram.AsSpan(8));
                }
            });
        }

        foreach (Thread thread in threads)
        {
            thread.Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        var distinct = new HashSet<ulong>(numbers[0]);
        distinct.UnionWith(numbers[1]);
        Assert.Equal(2 * perThread, distinct.Count);
        Assert.Equal((ulong)(2 * perThread) - 1, distinct.Max());
    }

    [Fact]
    public void SteadyStateAllocatesNothing()
    {
        byte[] plaintext = Plaintext(1168, 3);
        var datagram = new byte[SecureLimits.MaxDatagram];
        var opened = new byte[1200];
        RecordDirection direction = RecordDirection.Create(Secret);
        using RecordSealer sealer = direction.NewSealer();
        using var opener = new RecordOpener(Secret);

        int failures = SealAndOpen(sealer, opener, plaintext, datagram, opened, 1_000);
        long before = GC.GetAllocatedBytesForCurrentThread();
        failures += SealAndOpen(sealer, opener, plaintext, datagram, opened, 100_000);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, failures);
        Assert.Equal(0, allocated);
    }

    private static int SealAndOpen(
        RecordSealer sealer,
        RecordOpener opener,
        byte[] plaintext,
        byte[] datagram,
        byte[] opened,
        int count
    )
    {
        int failures = 0;
        for (int i = 0; i < count; i++)
        {
            int written = sealer.Seal(3, plaintext, datagram);
            if (opener.Open(datagram.AsSpan(0, written), opened, out _) != OpenStatus.Opened)
            {
                failures++;
            }
        }

        return failures;
    }

    private static byte[] SealAt(ulong packetNumber, byte[] plaintext)
    {
        using RecordSealer sealer = RecordDirection.Create(Secret, packetNumber).NewSealer();
        return Seal(sealer, plaintext);
    }

    private static byte[] Seal(RecordSealer sealer, byte[] plaintext)
    {
        var datagram = new byte[SecureLimits.MaxDatagram];
        int written = sealer.Seal(5, plaintext, datagram);
        return datagram.AsSpan(0, written).ToArray();
    }

    private static ulong PacketNumber(byte[] datagram) => BinaryPrimitives.ReadUInt64BigEndian(datagram.AsSpan(8));

    private static byte[] Plaintext(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static byte[] EpochSecret(int epoch)
    {
        byte[] secret = (byte[])Secret.Clone();
        for (int i = 0; i < epoch; i++)
        {
            var next = new byte[32];
            KeySchedule.Expand(secret, "doment v1 update"u8, next);
            secret = next;
        }

        return secret;
    }

    private static byte[] DecryptDirectly(byte[] epochSecret, ulong packetNumber, ReadOnlySpan<byte> datagram)
    {
        var key = new byte[32];
        var iv = new byte[12];
        KeySchedule.Expand(epochSecret, "doment v1 key"u8, key);
        KeySchedule.Expand(epochSecret, "doment v1 iv"u8, iv);

        var nonce = (byte[])iv.Clone();
        var number = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(number, packetNumber);
        for (int i = 0; i < 8; i++)
        {
            nonce[4 + i] ^= number[i];
        }

        int cipherLength = datagram.Length - HeaderBytes - TagBytes;
        var plaintext = new byte[cipherLength];
        using var aes = new AesGcm(key, TagBytes);
        aes.Decrypt(
            nonce,
            datagram.Slice(HeaderBytes, cipherLength),
            datagram[(HeaderBytes + cipherLength)..],
            plaintext,
            datagram[..HeaderBytes]
        );
        return plaintext;
    }
}
