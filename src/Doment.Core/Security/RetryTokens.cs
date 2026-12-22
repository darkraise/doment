using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using Doment.Core.Seams;
using Doment.Protocol.Secure;

namespace Doment.Core.Security;

public sealed class RetryTokens(IMonotonicClock clock) : IDisposable
{
    private const int IntervalSeconds = 10;

    private readonly byte[] key = RandomNumberGenerator.GetBytes(HMACSHA256.HashSizeInBytes);
    private bool disposed;

    public void Write(SocketAddress from, Span<byte> token)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentOutOfRangeException.ThrowIfLessThan(token.Length, SecureLimits.TokenBytes, nameof(token));
        Compute(from, Interval(), token[..SecureLimits.TokenBytes]);
    }

    public bool Check(SocketAddress from, ReadOnlySpan<byte> token)
    {
        ArgumentNullException.ThrowIfNull(from);
        if (token.Length != SecureLimits.TokenBytes)
        {
            return false;
        }

        long interval = Interval();
        Span<byte> expected = stackalloc byte[SecureLimits.TokenBytes];
        Compute(from, interval, expected);
        bool current = CryptographicOperations.FixedTimeEquals(expected, token);
        Compute(from, interval - 1, expected);
        bool previous = CryptographicOperations.FixedTimeEquals(expected, token);
        return current | previous;
    }

    public void Dispose()
    {
        disposed = true;
        CryptographicOperations.ZeroMemory(key);
    }

    private long Interval() => clock.Now / (IntervalSeconds * clock.Frequency);

    private void Compute(SocketAddress from, long interval, Span<byte> token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ReadOnlySpan<byte> address = from.Buffer.Span[..from.Size];
        Span<byte> data = stackalloc byte[address.Length + sizeof(long)];
        address.CopyTo(data);
        BinaryPrimitives.WriteInt64BigEndian(data[address.Length..], interval);
        HMACSHA256.HashData(key, data, token);
    }
}
