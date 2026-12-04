using System.Security.Cryptography;

namespace Doment.Core.Security;

public static class KeySchedule
{
    public const int SecretBytes = 32;
    public const int KeyBytes = 32;
    public const int IvBytes = 12;

    public static ReadOnlySpan<byte> KeyLabel => "doment v1 key"u8;

    public static ReadOnlySpan<byte> IvLabel => "doment v1 iv"u8;

    public static ReadOnlySpan<byte> UpdateLabel => "doment v1 update"u8;

    public static ReadOnlySpan<byte> ClientToHostLabel => "doment v1 c2h"u8;

    public static ReadOnlySpan<byte> HostToClientLabel => "doment v1 h2c"u8;

    public static ReadOnlySpan<byte> HandshakeHostToClientKeyLabel => "doment v1 hs h2c key"u8;

    public static ReadOnlySpan<byte> HandshakeHostToClientIvLabel => "doment v1 hs h2c iv"u8;

    public static ReadOnlySpan<byte> HandshakeClientToHostKeyLabel => "doment v1 hs c2h key"u8;

    public static ReadOnlySpan<byte> HandshakeClientToHostIvLabel => "doment v1 hs c2h iv"u8;

    public static ReadOnlySpan<byte> PairClientToHostKeyLabel => "doment v1 pair c2h key"u8;

    public static ReadOnlySpan<byte> PairClientToHostIvLabel => "doment v1 pair c2h iv"u8;

    public static ReadOnlySpan<byte> PairHostToClientKeyLabel => "doment v1 pair h2c key"u8;

    public static ReadOnlySpan<byte> PairHostToClientIvLabel => "doment v1 pair h2c iv"u8;

    public static void Extract(ReadOnlySpan<byte> salt, ReadOnlySpan<byte> inputKey, Span<byte> secret)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(secret.Length, SecretBytes, nameof(secret));
        HKDF.Extract(HashAlgorithmName.SHA256, inputKey, salt, secret);
    }

    public static void Expand(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> label, Span<byte> output)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(secret.Length, SecretBytes, nameof(secret));
        HKDF.Expand(HashAlgorithmName.SHA256, secret, output, label);
    }

    internal static void NextEpoch(Span<byte> secret)
    {
        Span<byte> next = stackalloc byte[SecretBytes];
        Expand(secret, UpdateLabel, next);
        next.CopyTo(secret);
        CryptographicOperations.ZeroMemory(next);
    }
}
