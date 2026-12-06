using System.Reflection;
using Doment.Core.Seams;
using Doment.Core.Security;

namespace Doment.Core.Tests;

// The seam's shape, once: the store contract runs against every store.
public sealed class DeviceKeySeamTests
{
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
