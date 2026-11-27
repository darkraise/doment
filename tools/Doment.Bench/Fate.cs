using System.Buffers.Binary;
using System.Text;

namespace Doment.Bench;

internal readonly record struct PacketIdentity(string Node, string SourceName, string DestinationName, long Sequence);

internal static class Fate
{
    private const ulong FnvOffset = 14695981039346656037;
    private const ulong FnvPrime = 1099511628211;

    public static ulong Draw(ulong seed, string queue, PacketIdentity id, int draw)
    {
        ulong h = Integer(FnvOffset, (long)seed);
        h = Text(h, "fate");
        h = Text(h, queue);
        h = Text(h, id.Node);
        h = Text(h, id.SourceName);
        h = Text(h, id.DestinationName);
        h = Integer(h, id.Sequence);
        h = Integer(h, draw);
        return SplitMix64(h);
    }

    public static ulong PortDraw(ulong seed, string nat, string key, int attempt)
    {
        ulong h = Integer(FnvOffset, (long)seed);
        h = Text(h, "port");
        h = Text(h, nat);
        h = Text(h, key);
        h = Integer(h, attempt);
        return SplitMix64(h);
    }

    public static double Unit(ulong value) => value / 18446744073709551616.0;

    // Each string is preceded by its byte length, so ("ab", "c") and ("a", "bc") feed different bytes.
    private static ulong Text(ulong h, string s)
    {
        Span<byte> bytes =
            s.Length <= 128
                ? stackalloc byte[Encoding.UTF8.GetMaxByteCount(s.Length)]
                : new byte[Encoding.UTF8.GetMaxByteCount(s.Length)];
        int count = Encoding.UTF8.GetBytes(s, bytes);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, count);
        return Bytes(Bytes(h, length), bytes[..count]);
    }

    private static ulong Integer(ulong h, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        return Bytes(h, bytes);
    }

    private static ulong Bytes(ulong h, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            h = (h ^ b) * FnvPrime;
        }
        return h;
    }

    private static ulong SplitMix64(ulong x)
    {
        ulong z = x + 0x9E3779B97F4A7C15;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
        return z ^ (z >> 31);
    }
}
