using System.Security.Cryptography;
using Doment.Core.Seams;
using Doment.Core.Security;

namespace Doment.Core.Tests;

public sealed class EcdsaDeviceKeyTests
{
    private static readonly byte[] CurveOrder = Convert.FromHexString(
        "FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551"
    );

    [Fact]
    public void PemAndScalarRoundTrip()
    {
        using EcdsaDeviceKey key = EcdsaDeviceKey.Generate();
        var pem = new char[1024];
        Assert.True(key.TryWritePem(pem, out int written));

        Assert.Equal(KeyStoreStatus.Ok, EcdsaDeviceKey.FromPem(pem.AsSpan(0, written), out EcdsaDeviceKey? read));
        using (read)
        {
            Assert.NotNull(read);
            Assert.Equal(key.PublicKey.ToArray(), read.PublicKey.ToArray());
        }

        var scalar = new byte[32];
        key.ExportScalar(scalar);
        using (EcdsaDeviceKey? fromScalar = EcdsaDeviceKey.FromScalar(scalar))
        {
            Assert.NotNull(fromScalar);
            Assert.Equal(key.PublicKey.ToArray(), fromScalar.PublicKey.ToArray());
            Assert.Equal(key.Id, fromScalar.Id);
        }

        Assert.Null(EcdsaDeviceKey.FromScalar(new byte[32]));
        Assert.Null(EcdsaDeviceKey.FromScalar(CurveOrder));

        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Equal(KeyStoreStatus.Corrupt, EcdsaDeviceKey.FromPem(p384.ExportPkcs8PrivateKeyPem(), out var other));
        Assert.Null(other);
        using var named = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var explicitCurve = ECDsa.Create(named.ExportExplicitParameters(includePrivateParameters: true));
        Assert.Equal(KeyStoreStatus.Corrupt, EcdsaDeviceKey.FromPem(explicitCurve.ExportPkcs8PrivateKeyPem(), out other));
        Assert.Null(other);
        Assert.Equal(KeyStoreStatus.Corrupt, EcdsaDeviceKey.FromPem("not a key", out other));
        Assert.Null(other);
    }

    [Theory]
    [InlineData("", "", KeyStoreStatus.Ok)]
    [InlineData(" \r\n\t", "\n\n ", KeyStoreStatus.Ok)]
    [InlineData("a note\n", "", KeyStoreStatus.Corrupt)]
    [InlineData("", "\na note", KeyStoreStatus.Corrupt)]
    [InlineData("", "\n\0", KeyStoreStatus.Corrupt)]
    public void OnlyTheKeyBlock(string before, string after, KeyStoreStatus expected)
    {
        using EcdsaDeviceKey key = EcdsaDeviceKey.Generate();
        var pem = new char[1024];
        Assert.True(key.TryWritePem(pem, out int written));
        string block = new(pem, 0, written);

        Assert.Equal(expected, EcdsaDeviceKey.FromPem(before + block + after, out EcdsaDeviceKey? read));

        using (read)
        {
            Assert.Equal(expected == KeyStoreStatus.Ok ? key.Id : null, read?.Id);
        }

        Assert.Equal(KeyStoreStatus.Corrupt, EcdsaDeviceKey.FromPem(block + "\n" + block, out EcdsaDeviceKey? second));
        Assert.Null(second);
    }

    [Fact]
    public void ScalarJustBelowTheOrderIsAKey()
    {
        byte[] last = [.. CurveOrder];
        last[^1]--;

        using EcdsaDeviceKey? key = EcdsaDeviceKey.FromScalar(last);

        Assert.NotNull(key);
        Assert.True(P256.IsIdentityKey(key.PublicKey.Span));
    }
}
