using System.Globalization;
using System.Text;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Protocol.Control;

namespace Doment.Agent;

internal static class DevicesCommand
{
    private const int StateError = 1;
    private const int NoMatch = 4;
    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";
    private static readonly TimeSpan LockRetry = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReplyWithin = TimeSpan.FromSeconds(10);

    // arguments: everything after "devices".
    public static int Run(ReadOnlySpan<string> arguments, TextWriter stdout, TextWriter stderr)
    {
        if (!TryParse(arguments, out string? revoke, out string? stateOption))
        {
            stderr.Write(ListenCommand.Usage);
            return 2;
        }

        string? directory = StateDirectory.Resolve(stateOption, "agent", Environment.GetEnvironmentVariable);
        if (directory is null)
        {
            stderr.Write("state directory: neither XDG_DATA_HOME nor HOME is set; pass --state-dir\n");
            return StateError;
        }

        using (ControlClient? control = ControlClient.Open(directory, stderr, out int? refused))
        {
            if (refused is { } code)
            {
                return code;
            }
            if (control is not null)
            {
                return revoke is null ? ListOnline(control, stdout, stderr) : RevokeOnline(control, revoke, stdout, stderr);
            }
        }

        return Offline(directory, revoke, stdout, stderr);
    }

    private static int ListOnline(ControlClient control, TextWriter stdout, TextWriter stderr)
    {
        if (!control.Send(f => ControlWriter.WriteListDevices(f)))
        {
            return Lost(stderr);
        }

        while (true)
        {
            if (control.Receive(ReplyWithin, out ControlMessage message) != ControlReceive.Frame)
            {
                return Lost(stderr);
            }

            switch (message.Type)
            {
                case ControlType.Device:
                    string pairedAt = DateTimeOffset
                        .FromUnixTimeSeconds(message.PairedAt)
                        .ToString(TimeFormat, CultureInfo.InvariantCulture);
                    stdout.Write(
                        $"{ControlClient.Display(message.DeviceId)} paired {pairedAt} {ControlClient.Text(message.Name)}\n"
                    );
                    break;

                case ControlType.DeviceListEnd:
                    return 0;

                default:
                    return Lost(stderr);
            }
        }
    }

    private static int RevokeOnline(ControlClient control, string typed, TextWriter stdout, TextWriter stderr)
    {
        if (!control.Send(f => ControlWriter.WriteRevoke(f, Encoding.UTF8.GetBytes(typed))))
        {
            return Lost(stderr);
        }

        if (
            control.Receive(ReplyWithin, out ControlMessage message) != ControlReceive.Frame
            || message.Type != ControlType.RevokeResult
        )
        {
            return Lost(stderr);
        }

        switch ((RevokeOutcome)message.Outcome)
        {
            case RevokeOutcome.Revoked:
                stdout.Write(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"revoked {ControlClient.Display(message.DeviceId)} sessions {message.Sessions} {ControlClient.Text(message.Name)}\n"
                    )
                );
                return 0;

            case RevokeOutcome.ListNotWritten:
                // The running agent has revoked the device; a restarted one would read the old list.
                stderr.Write($"{ControlClient.Text(message.Path)}: {ControlClient.Text(message.Cause)}\n");
                return StateError;

            case RevokeOutcome.Ambiguous:
                stderr.Write($"more than one device matches {typed}\n");
                return NoMatch;

            default:
                stderr.Write($"no device matches {typed}\n");
                return NoMatch;
        }
    }

    // No agent answers: take agent.lock and read or write the list file directly (spec section 10).
    private static int Offline(string directory, string? revoke, TextWriter stdout, TextWriter stderr)
    {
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

        string lockPath = Path.Combine(directory, AgentState.LockName);
        FileStream? held;
        try
        {
            held = StateDirectory.Lock(directory, AgentState.LockName, LockRetry);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            stderr.Write($"{lockPath}: {e.Message}\n");
            return StateError;
        }

        if (held is null)
        {
            stderr.Write($"{lockPath}: another process holds the state directory\n");
            return StateError;
        }

        using (held)
        {
            // agent.lock is held for the list's whole lifetime, so the list takes no lock of its own.
            KeyStoreResult opened = PairedListFile.Open(
                directory,
                AgentState.ListName,
                null,
                AgentState.SyncError,
                out PairedListFile? list
            );
            if (opened.Status != KeyStoreStatus.Ok)
            {
                return Failed(opened, directory, stderr);
            }

            IReadOnlyList<PairedEntry> entries = list!.Entries;
            if (revoke is null)
            {
                foreach (PairedEntry entry in entries)
                {
                    string pairedAt = entry.PairedAt.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);
                    stdout.Write($"{entry.Id.Display} paired {pairedAt} {entry.Name}\n");
                }

                return 0;
            }

            switch (DeviceId.Match(revoke, [.. entries.Select(e => e.Id)], out int index))
            {
                case IdMatch.One:
                    PairedEntry removed = entries[index];
                    KeyStoreResult written = list.Remove(removed.Id);
                    if (written.Status != KeyStoreStatus.Ok)
                    {
                        return Failed(written, directory, stderr);
                    }

                    stdout.Write($"revoked {removed.Id.Display} sessions 0 {removed.Name}\n");
                    return 0;

                case IdMatch.Many:
                    stderr.Write($"more than one device matches {revoke}\n");
                    return NoMatch;

                default:
                    stderr.Write($"no device matches {revoke}\n");
                    return NoMatch;
            }
        }
    }

    private static int Lost(TextWriter stderr)
    {
        stderr.Write("the agent closed the control connection\n");
        return StateError;
    }

    private static int Failed(KeyStoreResult result, string directory, TextWriter stderr)
    {
        stderr.Write($"{result.Path ?? directory}: {result.Detail ?? result.Status.ToString()}\n");
        return StateError;
    }

    // A malformed id is a usage error here, before the agent or the list is reached (spec section 4).
    private static bool TryParse(ReadOnlySpan<string> arguments, out string? revoke, out string? stateOption)
    {
        revoke = null;
        stateOption = null;
        int i = 0;
        if (arguments.Length >= 2 && arguments[0] == "revoke")
        {
            revoke = arguments[1];
            if (DeviceId.Match(revoke, [], out _) == IdMatch.Malformed)
            {
                return false;
            }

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
