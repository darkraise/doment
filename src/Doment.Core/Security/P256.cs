using System.Security.Cryptography;
using Doment.Protocol.Secure;

namespace Doment.Core.Security;

public static class P256
{
    private const int CoordinateBytes = 32;
    private const int PointBytes = 1 + (2 * CoordinateBytes);

    private static ReadOnlySpan<byte> FieldPrime =>
        [
            0xFF,
            0xFF,
            0xFF,
            0xFF,
            0x00,
            0x00,
            0x00,
            0x01,
            0x00,
            0x00,
            0x00,
            0x00,
            0x00,
            0x00,
            0x00,
            0x00,
            0x00,
            0x00,
            0x00,
            0x00,
            0xFF,
            0xFF,
            0xFF,
            0xFF,
            0xFF,
            0xFF,
            0xFF,
            0xFF,
            0xFF,
            0xFF,
            0xFF,
            0xFF,
        ];

    public static bool IsIdentityKey(ReadOnlySpan<byte> spki) =>
        spki.Length == SecureLimits.IdentityKeyBytes
        && spki.StartsWith(SecureLimits.SpkiPrefix)
        && IsPoint(spki[SecureLimits.SpkiPrefix.Length..]);

    public static bool IsPoint(ReadOnlySpan<byte> uncompressed65)
    {
        if (uncompressed65.Length != PointBytes || uncompressed65[0] != 0x04)
        {
            return false;
        }

        // A coordinate at or above p would give one point a second encoding, and so a second device id.
        if (
            uncompressed65.Slice(1, CoordinateBytes).SequenceCompareTo(FieldPrime) >= 0
            || uncompressed65.Slice(1 + CoordinateBytes, CoordinateBytes).SequenceCompareTo(FieldPrime) >= 0
        )
        {
            return false;
        }

        try
        {
            using var ecdh = ECDiffieHellman.Create(Parameters(uncompressed65));
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static bool Verify(ReadOnlySpan<byte> spki, ReadOnlySpan<byte> content, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != SecureLimits.SignatureBytes || !IsIdentityKey(spki))
        {
            return false;
        }

        try
        {
            using var ecdsa = ECDsa.Create(Parameters(spki[SecureLimits.SpkiPrefix.Length..]));
            return ecdsa.VerifyData(
                content,
                signature,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation
            );
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    internal static ECParameters Parameters(ReadOnlySpan<byte> uncompressed65) =>
        new()
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = uncompressed65.Slice(1, CoordinateBytes).ToArray(),
                Y = uncompressed65.Slice(1 + CoordinateBytes, CoordinateBytes).ToArray(),
            },
        };
}
