using Doment.Core.Seams;
using Doment.Core.Security;

namespace Doment.Simulation;

public sealed class SimulatedPairedDevices : IPairedDeviceStore
{
    private readonly List<PairedEntry> entries = [];

    // When set, Put and Remove return it and change nothing.
    public KeyStoreResult? FailWrites { get; set; }

    // When set, Put stores the entry and returns it, as a list file whose directory did not sync does.
    public KeyStoreResult? NotDurable { get; set; }

    public IReadOnlyList<PairedEntry> Entries => entries;

    public KeyStoreResult Put(PairedEntry entry)
    {
        if (FailWrites is KeyStoreResult failure)
        {
            return failure;
        }

        int index = entries.FindIndex(e => e.Id == entry.Id);
        if (index >= 0)
        {
            entries[index] = entry;
        }
        else
        {
            entries.Add(entry);
        }

        return NotDurable ?? new(KeyStoreStatus.Ok, null, null);
    }

    public KeyStoreResult Remove(DeviceId id)
    {
        if (FailWrites is KeyStoreResult failure)
        {
            return failure;
        }

        entries.RemoveAll(e => e.Id == id);
        return new(KeyStoreStatus.Ok, null, null);
    }
}
