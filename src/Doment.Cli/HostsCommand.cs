#if DOMENT_SIMULATION
using System.Globalization;
using Doment.Core.Seams;
using Doment.Core.Security;

namespace Doment.Cli;

internal static class HostsCommand
{
    // arguments: everything after "hosts".
    public static int Run(ReadOnlySpan<string> arguments, TextWriter stdout, TextWriter stderr)
    {
        if (!TryParse(arguments, out string? remove, out string? stateOption))
        {
            stderr.Write(ConnectCommand.Usage);
            return 2;
        }

        int opened = ClientState.Open(stateOption, withKey: false, stderr, out ClientState? state);
        if (opened != 0)
        {
            return opened;
        }

        using (state)
        {
            IReadOnlyList<PairedEntry> entries = state!.Hosts.Entries;
            if (remove is null)
            {
                foreach (PairedEntry entry in entries)
                {
                    string pairedAt = entry.PairedAt.UtcDateTime.ToString(
                        "yyyy-MM-dd'T'HH:mm:ss'Z'",
                        CultureInfo.InvariantCulture
                    );
                    stdout.Write($"{entry.Id.Display} {entry.Address ?? "-"} paired {pairedAt} {entry.Name}\n");
                }

                return 0;
            }

            switch (DeviceId.Match(remove, [.. entries.Select(e => e.Id)], out int index))
            {
                case IdMatch.One:
                    PairedEntry removed = entries[index];
                    KeyStoreResult written = state.Hosts.Remove(removed.Id);
                    if (written.Status != KeyStoreStatus.Ok)
                    {
                        ClientState.Write(written, state.Directory, stderr);
                        return ClientState.StateError;
                    }

                    stdout.Write($"removed {removed.Id.Display} {removed.Name}\n");
                    return 0;

                case IdMatch.Many:
                    stderr.Write($"more than one host matches {remove}\n");
                    return 4;

                case IdMatch.None:
                    stderr.Write($"no host matches {remove}\n");
                    return 4;

                default:
                    stderr.Write(ConnectCommand.Usage);
                    return 2;
            }
        }
    }

    private static bool TryParse(ReadOnlySpan<string> arguments, out string? remove, out string? stateOption)
    {
        remove = null;
        stateOption = null;
        int i = 0;
        if (arguments.Length >= 2 && arguments[0] == "remove")
        {
            remove = arguments[1];
            i = 2;
        }

        for (; i < arguments.Length; i++)
        {
            if (arguments[i] == "--state-dir" && stateOption is null && i + 1 < arguments.Length)
            {
                stateOption = arguments[++i];
                continue;
            }

            return false;
        }

        return true;
    }
}
#endif
