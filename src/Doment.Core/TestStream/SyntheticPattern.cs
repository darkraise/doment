using System.Buffers.Binary;

namespace Doment.Core.TestStream;

public static class SyntheticPattern
{
    public static void Fill(long sequence, int width, int height, Span<byte> destination)
    {
        int length = checked(width * height * 4);
        Span<byte> frame = destination[..length];
        ulong key = (ulong)sequence << 32;
        int i = 0;
        for (; i + 8 <= length; i += 8)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(frame[i..], Mix(key + (ulong)(i >> 3)));
        }

        if (i < length)
        {
            ulong word = Mix(key + (ulong)(i >> 3));
            for (; i < length; i++, word >>= 8)
            {
                frame[i] = (byte)word;
            }
        }
    }

    public static bool Verify(long sequence, int width, int height, ReadOnlySpan<byte> bytes)
    {
        int length = checked(width * height * 4);
        if (bytes.Length != length)
        {
            return false;
        }

        ulong key = (ulong)sequence << 32;
        int i = 0;
        for (; i + 8 <= length; i += 8)
        {
            if (BinaryPrimitives.ReadUInt64LittleEndian(bytes[i..]) != Mix(key + (ulong)(i >> 3)))
            {
                return false;
            }
        }

        if (i < length)
        {
            ulong word = Mix(key + (ulong)(i >> 3));
            for (; i < length; i++, word >>= 8)
            {
                if (bytes[i] != (byte)word)
                {
                    return false;
                }
            }
        }

        return true;
    }

    // SplitMix64's output step: every input bit reaches every output byte.
    private static ulong Mix(ulong x)
    {
        ulong z = x + 0x9E3779B97F4A7C15;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
        return z ^ (z >> 31);
    }
}
