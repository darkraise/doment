#if DOMENT_SIMULATION
using System.Net.Sockets;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Platform.Linux;

namespace Doment.Agent;

// The agent's state directory, held under agent.lock for the whole run: its device key and paired-devices.json.
// Every state error is printed with its path and cause and gives exit 3.
internal sealed class AgentState : IDisposable
{
    public const int StateError = 3;
    internal const string LockName = "agent.lock";
    internal const string ListName = "paired-devices.json";

    private readonly FileStream _lock;

    private AgentState(string directory, FileStream held, IDeviceKey key, PairedListFile devices)
    {
        Directory = directory;
        _lock = held;
        Key = key;
        Devices = devices;
    }

    public string Directory { get; }

    public IDeviceKey Key { get; }

    public PairedListFile Devices { get; }

    public string ControlSocketPath => Path.Combine(Directory, "control.sock");

    // Returns 0 with the state open, or StateError after printing the cause.
    public static int Open(string? option, TextWriter stderr, out AgentState? state)
    {
        state = null;
        string? directory = StateDirectory.Resolve(option, "agent", Environment.GetEnvironmentVariable);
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

        KeyStoreResult prepared = StateDirectory.Prepare(directory);
        if (prepared.Status != KeyStoreStatus.Ok)
        {
            return Failed(prepared, directory, stderr);
        }

        string lockPath = Path.Combine(directory, LockName);
        FileStream? held;
        try
        {
            held = StateDirectory.Lock(directory, LockName, TimeSpan.Zero);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            stderr.Write($"{lockPath}: {e.Message}\n");
            return StateError;
        }

        if (held is null)
        {
            stderr.Write($"{lockPath}: another agent is using the state directory\n");
            return StateError;
        }

        Action<string> sync = d => Sync(d, stderr);
        KeyStoreResult opened = new KeyFileStore(directory, sync).Open(out IDeviceKey? key);
        if (opened.Status != KeyStoreStatus.Ok)
        {
            held.Dispose();
            return Failed(opened, directory, stderr);
        }

        // The list takes no lock of its own: agent.lock is held for the list's whole lifetime.
        KeyStoreResult listed = PairedListFile.Open(directory, ListName, null, SyncError, out PairedListFile? devices);
        if (listed.Status != KeyStoreStatus.Ok)
        {
            key!.Dispose();
            held.Dispose();
            return Failed(listed, directory, stderr);
        }

        state = new AgentState(directory, held, key!, devices!);
        return 0;
    }

    // Spec section 10: a control connection is kept only for root or the agent's own effective uid.
    public static bool Admit(Socket socket) =>
        PeerCredentials.TryGetUid(socket, out uint uid) && (uid == 0 || uid == PeerCredentials.EffectiveUid);

    public void Dispose()
    {
        Key.Dispose();
        _lock.Dispose();
    }

    // Spec section 8: a list change is durable only once the directory is synced, so its failure fails the change.
    internal static string? SyncError(string directory) =>
        DirectorySync.TrySync(directory, out string? error) ? null : $"fsync failed {error}";

    // The key file is already in place, so a failed directory sync is reported and the run goes on.
    internal static void Sync(string directory, TextWriter stderr)
    {
        if (!DirectorySync.TrySync(directory, out string? error))
        {
            stderr.Write($"fsync failed {error}\n");
        }
    }

    private static int Failed(KeyStoreResult result, string directory, TextWriter stderr)
    {
        stderr.Write($"{result.Path ?? directory}: {result.Detail ?? result.Status.ToString()}\n");
        return StateError;
    }
}
#endif
