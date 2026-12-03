using Doment.Core.Security;

namespace Doment.Core.Seams;

public interface IDeviceKeyStore
{
    // Loads the device key, creating it on first run.
    KeyStoreResult Open(out IDeviceKey? key);
}

public enum KeyStoreStatus
{
    Ok,
    Exposed,
    Corrupt,
    Unavailable,
    Failed,
}

public readonly record struct KeyStoreResult(KeyStoreStatus Status, string? Path, string? Detail);

public interface IDeviceKey : IDisposable
{
    DeviceId Id { get; }

    // SubjectPublicKeyInfo DER, 91 bytes for P-256.
    ReadOnlyMemory<byte> PublicKey { get; }

    // ECDSA P-256 over SHA-256(content), IEEE P1363, 64 bytes.
    KeyStoreStatus Sign(ReadOnlySpan<byte> content, Span<byte> signature);
}
