#if DOMENT_SIMULATION
using Doment.Core.Seams;
using Doment.Core.Security;

namespace Doment.Cli;

// The client's state directory: its device key and paired-hosts.json under client.lock. Every state error is
// printed with its path and cause and gives exit 9.
internal sealed class ClientState : IDisposable
{
    public const int StateError = 9;

    private ClientState(string directory, IDeviceKey? key, IPairedDeviceStore hosts)
    {
        Directory = directory;
        Key = key;
        Hosts = hosts;
    }

    public string Directory { get; }

    // Null unless the key was asked for.
    public IDeviceKey? Key { get; }

    public IPairedDeviceStore Hosts { get; }

    // Returns 0 with the state open, or StateError after printing the cause.
    public static int Open(string? option, bool withKey, TextWriter stderr, out ClientState? state)
    {
        state = null;
        string? directory = StateDirectory.Resolve(option, "client", Environment.GetEnvironmentVariable);
        if (directory is null)
        {
            stderr.Write("state directory: neither XDG_DATA_HOME nor HOME is set; pass --state-dir\n");
            return StateError;
        }

        if (OperatingSystem.IsWindows())
        {
            stderr.Write(directory + ": the state directory needs Unix file modes\n");
            return StateError;
        }

        IDeviceKey? key = null;
        if (withKey)
        {
            KeyStoreResult opened = new KeyFileStore(directory).Open(out key);
            if (opened.Status != KeyStoreStatus.Ok)
            {
                return Failed(opened, directory, stderr);
            }
        }

        KeyStoreResult listed = PairedListFile.Open(
            directory,
            "paired-hosts.json",
            "client.lock",
            null,
            out PairedListFile? hosts
        );
        if (listed.Status != KeyStoreStatus.Ok)
        {
            key?.Dispose();
            return Failed(listed, directory, stderr);
        }

        state = new ClientState(directory, key, hosts!);
        return 0;
    }

    public static void Write(KeyStoreResult result, string directory, TextWriter stderr) =>
        stderr.Write($"{result.Path ?? directory}: {result.Detail ?? result.Status.ToString()}\n");

    public void Dispose() => Key?.Dispose();

    private static int Failed(KeyStoreResult result, string directory, TextWriter stderr)
    {
        Write(result, directory, stderr);
        return StateError;
    }
}
#endif
