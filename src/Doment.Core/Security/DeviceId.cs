using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Doment.Core.Security;

public enum IdMatch
{
    One,
    None,
    Many,
    Malformed,
}

public readonly record struct DeviceId
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const int FullLength = 52;
    private const int DisplayLength = 16;

    private readonly ulong a;
    private readonly ulong b;
    private readonly ulong c;
    private readonly ulong d;

    private DeviceId(ReadOnlySpan<byte> sha256)
    {
        a = BinaryPrimitives.ReadUInt64BigEndian(sha256);
        b = BinaryPrimitives.ReadUInt64BigEndian(sha256[8..]);
        c = BinaryPrimitives.ReadUInt64BigEndian(sha256[16..]);
        d = BinaryPrimitives.ReadUInt64BigEndian(sha256[24..]);
    }

    public static DeviceId FromPublicKey(ReadOnlySpan<byte> spki)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(spki, hash);
        return new DeviceId(hash);
    }

    public static DeviceId FromHash(ReadOnlySpan<byte> sha256)
    {
        if (sha256.Length != SHA256.HashSizeInBytes)
        {
            throw new ArgumentException("a device id hash is 32 bytes", nameof(sha256));
        }

        return new DeviceId(sha256);
    }

    public string Full =>
        string.Create(
            FullLength,
            this,
            static (text, id) =>
            {
                Span<byte> hash = stackalloc byte[32];
                BinaryPrimitives.WriteUInt64BigEndian(hash, id.a);
                BinaryPrimitives.WriteUInt64BigEndian(hash[8..], id.b);
                BinaryPrimitives.WriteUInt64BigEndian(hash[16..], id.c);
                BinaryPrimitives.WriteUInt64BigEndian(hash[24..], id.d);
                int buffer = 0;
                int bits = 0;
                int at = 0;
                foreach (byte value in hash)
                {
                    buffer = (buffer << 8) | value;
                    bits += 8;
                    while (bits >= 5)
                    {
                        text[at++] = Alphabet[(buffer >> (bits - 5)) & 31];
                        bits -= 5;
                    }
                }

                text[at] = Alphabet[(buffer << (5 - bits)) & 31];
            }
        );

    public string Display
    {
        get
        {
            string full = Full;
            return $"{full[..4]}-{full[4..8]}-{full[8..12]}-{full[12..16]}";
        }
    }

    public static IdMatch Match(string typed, IReadOnlyList<DeviceId> candidates, out int index)
    {
        ArgumentNullException.ThrowIfNull(typed);
        ArgumentNullException.ThrowIfNull(candidates);
        index = -1;
        Span<char> normal = stackalloc char[FullLength];
        int length = 0;
        foreach (char ch in typed)
        {
            if (ch == '-')
            {
                continue;
            }

            char upper = char.ToUpperInvariant(ch);
            if (length == FullLength || !Alphabet.Contains(upper, StringComparison.Ordinal))
            {
                return IdMatch.Malformed;
            }

            normal[length++] = upper;
        }

        if (length is not DisplayLength and not FullLength)
        {
            return IdMatch.Malformed;
        }

        ReadOnlySpan<char> wanted = normal[..length];
        int found = 0;
        for (int i = 0; i < candidates.Count; i++)
        {
            if (candidates[i].Full.AsSpan(0, length).SequenceEqual(wanted))
            {
                found++;
                index = i;
            }
        }

        if (found == 1)
        {
            return IdMatch.One;
        }

        index = -1;
        return found == 0 ? IdMatch.None : IdMatch.Many;
    }

    public override string ToString() => Full;
}
