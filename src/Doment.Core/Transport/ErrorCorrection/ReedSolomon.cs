using System.Diagnostics;

namespace Doment.Core.Transport.ErrorCorrection;

// Systematic Reed-Solomon over GF(2^8) with a Cauchy matrix (spec section 3): parity j of a block is
// Σᵢ C[j][i] · dᵢ with C[j][i] = 1 / ((k + j) ⊕ i). Any k of a block's k + m shards rebuild its data.
public sealed class ReedSolomon
{
    public const int MaxShards = 255;

    // Each row of the decode matrix holds the k × k submatrix beside its inverse.
    private const int RowBytes = 2 * MaxShards;

    private readonly byte[] _matrix = new byte[MaxShards * RowBytes];
    private readonly byte[] _swap = new byte[RowBytes];
    private readonly int[] _sources = new int[MaxShards];

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1822",
        Justification = "Encode and Decode are one codec's members by the media transport plan's Contracts."
    )]
    public void Encode(int k, int m, ReadOnlySpan<byte> data, int shardBytes, Span<byte> parity)
    {
        CheckShape(k, m, shardBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(data.Length, k * shardBytes, nameof(data));
        ArgumentOutOfRangeException.ThrowIfLessThan(parity.Length, m * shardBytes, nameof(parity));
        for (int j = 0; j < m; j++)
        {
            Span<byte> output = parity.Slice(j * shardBytes, shardBytes);
            output.Clear();
            for (int i = 0; i < k; i++)
            {
                Galois.MultiplyAdd(Cauchy(k, j, i), data.Slice(i * shardBytes, shardBytes), output);
            }
        }
    }

    public bool Decode(int k, int m, Span<byte> shards, int shardBytes, ReadOnlySpan<bool> present)
    {
        CheckShape(k, m, shardBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(shards.Length, (k + m) * shardBytes, nameof(shards));
        ArgumentOutOfRangeException.ThrowIfLessThan(present.Length, k + m, nameof(present));
        int chosen = 0;
        for (int t = 0; t < k + m && chosen < k; t++)
        {
            if (present[t])
            {
                _sources[chosen++] = t;
            }
        }
        if (chosen < k)
        {
            return false;
        }
        // The sources are the first k present shards in order, so every data shard is present exactly when the
        // last source is a data shard.
        if (_sources[k - 1] < k)
        {
            return true;
        }

        Invert(k);
        for (int e = 0; e < k; e++)
        {
            if (present[e])
            {
                continue;
            }
            Span<byte> output = shards.Slice(e * shardBytes, shardBytes);
            output.Clear();
            ReadOnlySpan<byte> inverse = _matrix.AsSpan(e * RowBytes + k, k);
            for (int c = 0; c < k; c++)
            {
                Galois.MultiplyAdd(inverse[c], shards.Slice(_sources[c] * shardBytes, shardBytes), output);
            }
        }
        return true;
    }

    // Gauss-Jordan over [M | I], M the generator rows of the k sources (identity rows for data shards, Cauchy rows
    // for parity shards); the right half becomes M⁻¹, whose row e rebuilds data shard e from the sources.
    private void Invert(int k)
    {
        int width = 2 * k;
        for (int r = 0; r < k; r++)
        {
            Span<byte> row = Row(r, width);
            row.Clear();
            int source = _sources[r];
            if (source < k)
            {
                row[source] = 1;
            }
            else
            {
                for (int i = 0; i < k; i++)
                {
                    row[i] = Cauchy(k, source - k, i);
                }
            }
            row[k + r] = 1;
        }

        for (int p = 0; p < k; p++)
        {
            int pivot = p;
            while (_matrix[pivot * RowBytes + p] == 0)
            {
                pivot++;
                if (pivot == k)
                {
                    throw new UnreachableException("every k rows of a systematic Cauchy generator are independent");
                }
            }
            Span<byte> pivotRow = Row(p, width);
            if (pivot != p)
            {
                Span<byte> other = Row(pivot, width);
                Span<byte> swap = _swap.AsSpan(0, width);
                pivotRow.CopyTo(swap);
                other.CopyTo(pivotRow);
                swap.CopyTo(other);
            }
            byte lead = pivotRow[p];
            if (lead != 1)
            {
                Galois.Scale(Galois.Inverse(lead), pivotRow);
            }
            for (int r = 0; r < k; r++)
            {
                byte factor = _matrix[r * RowBytes + p];
                if (r != p && factor != 0)
                {
                    Galois.MultiplyAdd(factor, pivotRow, Row(r, width));
                }
            }
        }
    }

    private Span<byte> Row(int r, int width) => _matrix.AsSpan(r * RowBytes, width);

    private static byte Cauchy(int k, int j, int i) => Galois.Inverse((byte)((k + j) ^ i));

    private static void CheckShape(int k, int m, int shardBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(k, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(m);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(k + m, MaxShards, nameof(m));
        ArgumentOutOfRangeException.ThrowIfLessThan(shardBytes, 1);
    }
}
