using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Doment.Core.Security;
using Doment.Protocol.Secure;

namespace Doment.Core.Tests;

public sealed class DeviceIdTests
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private static readonly DeviceId[] Candidates = [Id(1), Id(2), Id(3)];

    public static TheoryData<string, IdMatch, int> MatchCases =>
        new()
        {
            { "full", IdMatch.One, 1 },
            { "display", IdMatch.One, 1 },
            { "display without dashes", IdMatch.One, 1 },
            { "full in lower case", IdMatch.One, 1 },
            { "display in lower case without dashes", IdMatch.One, 1 },
            { "15-character prefix", IdMatch.Malformed, -1 },
            { "xyz", IdMatch.Malformed, -1 },
            { "unknown full id", IdMatch.None, -1 },
            { "shared display form", IdMatch.Many, -1 },
        };

    [Fact]
    public void Forms()
    {
        byte[] spki = Spki(9);
        string expected = Base32(SHA256.HashData(spki));

        DeviceId id = DeviceId.FromPublicKey(spki);

        Assert.Equal(52, id.Full.Length);
        Assert.Equal(expected, id.Full);
        Assert.Equal($"{expected[..4]}-{expected[4..8]}-{expected[8..12]}-{expected[12..16]}", id.Display);
        Assert.Equal(id, DeviceId.FromHash(SHA256.HashData(spki)));
    }

    [Theory]
    [MemberData(nameof(MatchCases))]
    public void Match(string typed, IdMatch expected, int expectedIndex)
    {
        DeviceId target = Candidates[1];
        IReadOnlyList<DeviceId> candidates = Candidates;
        string text = typed switch
        {
            "full" => target.Full,
            "display" => target.Display,
            "display without dashes" => target.Display.Replace("-", "", StringComparison.Ordinal),
            "full in lower case" => target.Full.ToLowerInvariant(),
            "display in lower case without dashes" => target
                .Display.Replace("-", "", StringComparison.Ordinal)
                .ToLowerInvariant(),
            "15-character prefix" => target.Full[..15],
            "xyz" => "xyz",
            "unknown full id" => Id(4).Full,
            "shared display form" => Twins(out candidates)[0].Display,
            _ => throw new ArgumentOutOfRangeException(nameof(typed), typed, null),
        };

        IdMatch actual = DeviceId.Match(text, candidates, out int index);

        Assert.Equal(expected, actual);
        if (expected == IdMatch.One)
        {
            Assert.Equal(expectedIndex, index);
        }
    }

    [Fact]
    public void IdentityKeyChecks()
    {
        using EcdsaDeviceKey key = EcdsaDeviceKey.Generate();
        byte[] spki = key.PublicKey.ToArray();
        Assert.True(P256.IsIdentityKey(spki));
        Assert.True(P256.IsPoint(spki.AsSpan(26)));

        byte[] prefix = [.. spki];
        prefix[5] ^= 1;
        Assert.False(P256.IsIdentityKey(prefix));

        byte[] compressed = [.. spki];
        compressed[26] = 0x02;
        Assert.False(P256.IsIdentityKey(compressed));

        byte[] offCurve = [.. spki];
        offCurve[90] ^= 1;
        Assert.False(P256.IsIdentityKey(offCurve));
        Assert.False(P256.IsPoint(offCurve.AsSpan(26)));
    }

    [Fact]
    public void NonCanonicalCoordinates()
    {
        BigInteger p = BigInteger.Parse(
            "0FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF",
            System.Globalization.NumberStyles.HexNumber,
            provider: null
        );
        BigInteger b = BigInteger.Parse(
            "05AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B",
            System.Globalization.NumberStyles.HexNumber,
            provider: null
        );
        BigInteger x = 1;
        BigInteger y;
        while (true)
        {
            BigInteger rhs = BigInteger.ModPow(x, 3, p) - (3 * x) + b;
            rhs = ((rhs % p) + p) % p;
            y = BigInteger.ModPow(rhs, (p + 1) / 4, p);
            if (y * y % p == rhs)
            {
                break;
            }

            x++;
        }

        byte[] point = Point(x, y);
        Assert.True(P256.IsPoint(point));

        byte[] shifted = Point(x + p, y);
        Assert.False(P256.IsPoint(shifted));
        byte[] spki = [.. SecureLimits.SpkiPrefix, .. shifted];
        Assert.False(P256.IsIdentityKey(spki));
    }

    private static byte[] Point(BigInteger x, BigInteger y)
    {
        var point = new byte[65];
        point[0] = 0x04;
        byte[] xs = x.ToByteArray(isUnsigned: true, isBigEndian: true);
        byte[] ys = y.ToByteArray(isUnsigned: true, isBigEndian: true);
        xs.CopyTo(point, 33 - xs.Length);
        ys.CopyTo(point, 65 - ys.Length);
        return point;
    }

    private static DeviceId[] Twins(out IReadOnlyList<DeviceId> candidates)
    {
        var first = new byte[32];
        var second = new byte[32];
        for (int i = 0; i < 32; i++)
        {
            first[i] = (byte)(i + 1);
            second[i] = i < 10 ? (byte)(i + 1) : (byte)(200 - i);
        }

        DeviceId[] twins = [DeviceId.FromHash(first), DeviceId.FromHash(second)];
        Assert.NotEqual(twins[0], twins[1]);
        candidates = [Candidates[0], twins[0], twins[1]];
        return twins;
    }

    private static DeviceId Id(byte seed) => DeviceId.FromPublicKey(Spki(seed));

    private static byte[] Spki(byte seed)
    {
        var spki = new byte[91];
        SecureLimits.SpkiPrefix.CopyTo(spki);
        spki[26] = 0x04;
        for (int i = 27; i < 91; i++)
        {
            spki[i] = (byte)(seed + i);
        }

        return spki;
    }

    private static string Base32(byte[] data)
    {
        var text = new StringBuilder();
        int buffer = 0;
        int bits = 0;
        foreach (byte b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                text.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            text.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return text.ToString();
    }
}
