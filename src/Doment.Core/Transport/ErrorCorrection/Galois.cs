using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Doment.Core.Transport.ErrorCorrection;

// GF(2^8) with polynomial 0x11D (spec section 3).
internal static class Galois
{
    private const int Polynomial = 0x11D;

    // Products[a * 256 + b] = a · b.
    private static readonly byte[] Products = BuildProducts();

    private static readonly byte[] Inverses = BuildInverses();

    // A product c · x splits into c · (x & 0x0F) ⊕ c · (x & 0xF0): two 16-entry tables per coefficient, looked up
    // 16 or 32 bytes at a time by a byte shuffle.
    private static readonly byte[] LowNibbles = BuildNibbles(0);

    private static readonly byte[] HighNibbles = BuildNibbles(4);

    public static byte Inverse(byte a) => Inverses[a];

    public static void Scale(byte c, Span<byte> bytes)
    {
        ReadOnlySpan<byte> products = Products.AsSpan(c << 8, 256);
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = products[bytes[i]];
        }
    }

    // destination ⊕= c · source, byte for byte over destination's length. Tier-0 code runs the vector loop several
    // times slower, so the kernel is compiled optimized from its first call.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void MultiplyAdd(byte c, ReadOnlySpan<byte> source, Span<byte> destination)
    {
        if (c == 0)
        {
            return;
        }
        int length = destination.Length;
        ArgumentOutOfRangeException.ThrowIfLessThan(source.Length, length, nameof(source));
        ref byte from = ref MemoryMarshal.GetReference(source);
        ref byte to = ref MemoryMarshal.GetReference(destination);
        int i = 0;
        if (Avx2.IsSupported && length >= Vector256<byte>.Count)
        {
            Vector128<byte> low128 = Vector128.Create(LowNibbles.AsSpan(c << 4, 16));
            Vector128<byte> high128 = Vector128.Create(HighNibbles.AsSpan(c << 4, 16));
            Vector256<byte> low = Vector256.Create(low128, low128);
            Vector256<byte> high = Vector256.Create(high128, high128);
            Vector256<byte> mask = Vector256.Create((byte)0x0F);
            for (; i <= length - Vector256<byte>.Count; i += Vector256<byte>.Count)
            {
                Vector256<byte> x = Vector256.LoadUnsafe(ref from, (nuint)i);
                Vector256<byte> product =
                    Avx2.Shuffle(low, x & mask)
                    ^ Avx2.Shuffle(high, Vector256.ShiftRightLogical(x.AsUInt16(), 4).AsByte() & mask);
                (Vector256.LoadUnsafe(ref to, (nuint)i) ^ product).StoreUnsafe(ref to, (nuint)i);
            }
        }
        if (Ssse3.IsSupported && length - i >= Vector128<byte>.Count)
        {
            Vector128<byte> low = Vector128.Create(LowNibbles.AsSpan(c << 4, 16));
            Vector128<byte> high = Vector128.Create(HighNibbles.AsSpan(c << 4, 16));
            Vector128<byte> mask = Vector128.Create((byte)0x0F);
            for (; i <= length - Vector128<byte>.Count; i += Vector128<byte>.Count)
            {
                Vector128<byte> x = Vector128.LoadUnsafe(ref from, (nuint)i);
                Vector128<byte> product =
                    Ssse3.Shuffle(low, x & mask)
                    ^ Ssse3.Shuffle(high, Vector128.ShiftRightLogical(x.AsUInt16(), 4).AsByte() & mask);
                (Vector128.LoadUnsafe(ref to, (nuint)i) ^ product).StoreUnsafe(ref to, (nuint)i);
            }
        }
        ReadOnlySpan<byte> products = Products.AsSpan(c << 8, 256);
        for (; i < length; i++)
        {
            destination[i] ^= products[source[i]];
        }
    }

    private static byte[] BuildProducts()
    {
        Span<byte> exp = stackalloc byte[510];
        Span<byte> log = stackalloc byte[256];
        int x = 1;
        for (int e = 0; e < 255; e++)
        {
            exp[e] = (byte)x;
            exp[e + 255] = (byte)x;
            log[x] = (byte)e;
            x <<= 1;
            if (x >= 256)
            {
                x ^= Polynomial;
            }
        }
        var products = new byte[256 * 256];
        for (int a = 1; a < 256; a++)
        {
            for (int b = 1; b < 256; b++)
            {
                products[(a << 8) | b] = exp[log[a] + log[b]];
            }
        }
        return products;
    }

    private static byte[] BuildInverses()
    {
        var inverses = new byte[256];
        for (int a = 1; a < 256; a++)
        {
            for (int b = 1; b < 256; b++)
            {
                if (Products[(a << 8) | b] == 1)
                {
                    inverses[a] = (byte)b;
                    break;
                }
            }
        }
        return inverses;
    }

    private static byte[] BuildNibbles(int shift)
    {
        var nibbles = new byte[256 * 16];
        for (int c = 0; c < 256; c++)
        {
            for (int n = 0; n < 16; n++)
            {
                nibbles[(c << 4) | n] = Products[(c << 8) | (n << shift)];
            }
        }
        return nibbles;
    }
}
