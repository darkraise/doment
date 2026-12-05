using Doment.Core.Seams;

namespace Doment.Core.Security;

// Address is the host address the client paired at; the agent's list leaves it null.
public sealed record PairedEntry(DeviceId Id, string Name, byte[] PublicKey, DateTimeOffset PairedAt, string? Address);

public interface IPairedDeviceStore
{
    IReadOnlyList<PairedEntry> Entries { get; }

    // Replaces an entry with the same id. On a failed write Entries is unchanged.
    KeyStoreResult Put(PairedEntry entry);

    KeyStoreResult Remove(DeviceId id);
}
