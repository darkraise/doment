using System.Reflection;
using Doment.Core.Seams;
using Doment.Core.Security;

namespace Doment.Core.Tests;

// Every device key store's contract; KeyFileStore and the simulated store derive from it.
public abstract class DeviceKeyStoreContract
{
    private static readonly byte[] Content = "doment v1 contract content"u8.ToArray();

    private static readonly Type[] AllowedTypes =
    [
        typeof(void),
        typeof(DeviceId),
        typeof(ReadOnlyMemory<byte>),
        typeof(ReadOnlySpan<byte>),
        typeof(Span<byte>),
        typeof(KeyStoreStatus),
        typeof(KeyStoreResult),
        typeof(IDeviceKey),
    ];

    protected abstract IDeviceKeyStore CreateStore();

    protected abstract IEnumerable<IDeviceKeyStore> FailingStores();

    [Fact]
    public void SecondOpenGivesSameKey()
    {
        IDeviceKeyStore store = CreateStore();

        KeyStoreResult first = store.Open(out IDeviceKey? a);
        KeyStoreResult second = store.Open(out IDeviceKey? b);

        Assert.Equal(KeyStoreStatus.Ok, first.Status);
        Assert.Equal(KeyStoreStatus.Ok, second.Status);
        using (a)
        using (b)
        {
            Assert.NotNull(a);
            Assert.NotNull(b);
            Assert.Equal(a.Id, b.Id);
            Assert.Equal(91, a.PublicKey.Length);
            Assert.Equal(a.PublicKey.ToArray(), b.PublicKey.ToArray());
        }
    }

    [Fact]
    public void SignatureVerifies()
    {
        Assert.Equal(KeyStoreStatus.Ok, CreateStore().Open(out IDeviceKey? key).Status);
        using (key)
        {
            Assert.NotNull(key);
            var signature = new byte[64];

            Assert.Equal(KeyStoreStatus.Ok, key.Sign(Content, signature));

            Assert.True(P256.Verify(key.PublicKey.Span, Content, signature));
            byte[] changedContent = [.. Content];
            changedContent[3] ^= 1;
            Assert.False(P256.Verify(key.PublicKey.Span, changedContent, signature));
            byte[] changedSignature = [.. signature];
            changedSignature[40] ^= 1;
            Assert.False(P256.Verify(key.PublicKey.Span, Content, changedSignature));
        }
    }

    [Fact]
    public void FailuresCarryPathAndDetail()
    {
        int count = 0;
        foreach (IDeviceKeyStore store in FailingStores())
        {
            KeyStoreResult result = store.Open(out IDeviceKey? key);

            Assert.NotEqual(KeyStoreStatus.Ok, result.Status);
            Assert.NotNull(result.Path);
            Assert.NotNull(result.Detail);
            Assert.Null(key);
            count++;
        }

        Assert.True(count > 0, "no failing store");
    }

    [Fact]
    public void SeamMembers()
    {
        MethodInfo[] storeMethods = typeof(IDeviceKeyStore).GetMethods();
        Assert.Equal(["Open"], [.. storeMethods.Select(m => m.Name)]);
        Assert.Empty(typeof(IDeviceKeyStore).GetProperties());

        Type[] keyTypes = [typeof(IDeviceKey), .. typeof(IDeviceKey).GetInterfaces()];
        Assert.Equal([typeof(IDeviceKey), typeof(IDisposable)], keyTypes);
        MethodInfo[] keyMethods = [.. keyTypes.SelectMany(t => t.GetMethods())];
        Assert.Equal(
            ["Dispose", "Sign"],
            [.. keyMethods.Where(m => !m.IsSpecialName).Select(m => m.Name).Order(StringComparer.Ordinal)]
        );
        Assert.Equal(
            ["Id", "PublicKey"],
            [.. keyTypes.SelectMany(t => t.GetProperties()).Select(p => p.Name).Order(StringComparer.Ordinal)]
        );
        Assert.Equal(
            ["get_Id", "get_PublicKey"],
            [.. keyMethods.Where(m => m.IsSpecialName).Select(m => m.Name).Order(StringComparer.Ordinal)]
        );

        foreach (MethodInfo method in storeMethods.Concat(keyMethods))
        {
            Assert.Contains(method.ReturnType, AllowedTypes);
            foreach (ParameterInfo parameter in method.GetParameters())
            {
                Type type = parameter.ParameterType;
                Type unwrapped = type.IsByRef ? type.GetElementType()! : type;
                Assert.Contains(unwrapped, AllowedTypes);
            }
        }
    }
}
