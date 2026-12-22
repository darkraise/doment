using System.Security.Cryptography;
using Doment.Core.Seams;
using Doment.Protocol.Secure;

namespace Doment.Core.Security;

public sealed class EcdsaDeviceKey : IDeviceKey
{
    private const string PemLabel = "PRIVATE KEY";
    private const int ScalarBytes = 32;
    private const string P256Oid = "1.2.840.10045.3.1.7";

    private static readonly byte[] CurveOrder = Convert.FromHexString(
        "FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551"
    );

    private readonly ECDsa ecdsa;
    private readonly byte[] publicKey;

    private EcdsaDeviceKey(ECDsa ecdsa)
    {
        this.ecdsa = ecdsa;
        publicKey = ecdsa.ExportSubjectPublicKeyInfo();
        Id = DeviceId.FromPublicKey(publicKey);
    }

    public DeviceId Id { get; }

    public ReadOnlyMemory<byte> PublicKey => publicKey;

    public static EcdsaDeviceKey Generate() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256));

    public static EcdsaDeviceKey? FromScalar(ReadOnlySpan<byte> d)
    {
        if (d.Length != ScalarBytes || !d.ContainsAnyExcept((byte)0) || d.SequenceCompareTo(CurveOrder) >= 0)
        {
            return null;
        }

        var parameters = new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = d.ToArray() };
        try
        {
            return new EcdsaDeviceKey(ECDsa.Create(parameters));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(parameters.D);
        }
    }

    public static KeyStoreStatus FromPem(ReadOnlySpan<char> pem, out EcdsaDeviceKey? key)
    {
        key = null;
        if (
            !PemEncoding.TryFind(pem, out PemFields fields)
            || !pem[fields.Label].SequenceEqual(PemLabel)
            || !pem[..fields.Location.Start].IsWhiteSpace()
            || !pem[fields.Location.End..].IsWhiteSpace()
        )
        {
            return KeyStoreStatus.Corrupt;
        }

        var der = new byte[fields.DecodedDataLength];
        var ecdsa = ECDsa.Create();
        try
        {
            if (!Convert.TryFromBase64Chars(pem[fields.Base64Data], der, out int length))
            {
                ecdsa.Dispose();
                return KeyStoreStatus.Corrupt;
            }

            ecdsa.ImportPkcs8PrivateKey(der.AsSpan(0, length), out int read);
            if (read != length || ecdsa.KeySize != 256 || ecdsa.ExportParameters(false).Curve.Oid?.Value != P256Oid)
            {
                ecdsa.Dispose();
                return KeyStoreStatus.Corrupt;
            }

            key = new EcdsaDeviceKey(ecdsa);
            return KeyStoreStatus.Ok;
        }
        catch (CryptographicException)
        {
            ecdsa.Dispose();
            return KeyStoreStatus.Corrupt;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(der);
        }
    }

    public bool TryWritePem(Span<char> destination, out int written)
    {
        Span<byte> der = stackalloc byte[256];
        try
        {
            written = 0;
            return ecdsa.TryExportPkcs8PrivateKey(der, out int length)
                && PemEncoding.TryWrite(PemLabel, der[..length], destination, out written);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(der);
        }
    }

    public void ExportScalar(Span<byte> d)
    {
        ECParameters parameters = ecdsa.ExportParameters(true);
        try
        {
            parameters.D.AsSpan().CopyTo(d);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(parameters.D);
        }
    }

    public KeyStoreStatus Sign(ReadOnlySpan<byte> content, Span<byte> signature)
    {
        try
        {
            return
                ecdsa.TrySignData(
                    content,
                    signature,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation,
                    out int written
                )
                && written == SecureLimits.SignatureBytes
                ? KeyStoreStatus.Ok
                : KeyStoreStatus.Failed;
        }
        catch (CryptographicException)
        {
            return KeyStoreStatus.Failed;
        }
    }

    public void Dispose() => ecdsa.Dispose();
}
