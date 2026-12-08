using System.Net;
using Doment.Client;
using Doment.Core;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Secure;

namespace Doment.Cli;

internal static class PairCommand
{
    // arguments: everything after "pair".
    public static int Run(ReadOnlySpan<string> arguments, TextWriter stdout, TextWriter stderr, TextReader stdin)
    {
        if (!TryParse(arguments, out IPEndPoint? host, out byte[] name, out bool yes, out string? stateOption))
        {
            stderr.Write(ConnectCommand.Usage);
            return 2;
        }

        int opened = ClientState.Open(stateOption, withKey: true, stderr, out ClientState? state);
        if (opened != 0)
        {
            return opened;
        }

        using (state)
        {
            PairingClientResult result = Pair(host, state!.Key!, name, yes, stdout, stdin);
            switch (result.Outcome)
            {
                case PairingClientOutcome.Paired:
                    PairedPeer peer = result.Host!;
                    KeyStoreResult written = state.Hosts.Put(
                        new PairedEntry(peer.Id, peer.Name, peer.PublicKey, DateTimeOffset.UtcNow, host.ToString())
                    );
                    if (written.Status != KeyStoreStatus.Ok)
                    {
                        // Spec section 5 step 8: the host keeps its entry, as it never acts on an unauthenticated
                        // PairRefused.
                        ClientState.Write(written, state.Directory, stderr);
                        stderr.Write("the host may list this device; pairing again replaces the entry\n");
                        return 6;
                    }

                    stdout.Write($"paired {peer.Id.Display} {peer.Name}\n");
                    return 0;

                case PairingClientOutcome.NoAnswer:
                    stderr.Write($"no answer from {host}\n");
                    return 4;

                case PairingClientOutcome.NotAccepting:
                    stderr.Write($"{host} is not accepting pairings\n");
                    return 5;

                case PairingClientOutcome.Busy:
                    stderr.Write($"{host} is pairing with another device\n");
                    return 5;

                case PairingClientOutcome.DeclinedHere:
                    stderr.Write("declined\n");
                    return 3;

                default:
                    stderr.Write("pairing failed\n");
                    return 6;
            }
        }
    }

    private static PairingClientResult Pair(
        IPEndPoint host,
        IDeviceKey key,
        byte[] name,
        bool yes,
        TextWriter stdout,
        TextReader stdin
    )
    {
        using UdpDatagramSocket socket = UdpDatagramSocket.Open(null);
        using var interrupt = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            interrupt.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            var client = new PairingClient(socket, host, key, name, SystemClock.Instance);
            return client.Run(
                (peer, code) =>
                {
                    stdout.Write($"host {peer.Id.Display} {peer.Name}\ncode: {PairingCode.Format(code)}\naccept? [y/N] ");
                    if (yes)
                    {
                        stdout.Write("\n");
                        return true;
                    }

                    // The line is read off this thread so that Ctrl-C, which only cancels the token, ends the wait.
                    Task<string?> line = Task.Run(stdin.ReadLine);
                    try
                    {
                        line.Wait(interrupt.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return false;
                    }

                    string answer = (line.Result ?? string.Empty).Trim();
                    return answer.Equals("y", StringComparison.OrdinalIgnoreCase)
                        || answer.Equals("yes", StringComparison.OrdinalIgnoreCase);
                },
                interrupt.Token
            );
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    private static bool TryParse(
        ReadOnlySpan<string> arguments,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPEndPoint? host,
        out byte[] name,
        out bool yes,
        out string? stateOption
    )
    {
        name = [];
        yes = false;
        stateOption = null;
        string? nameText = null;
        if (arguments.IsEmpty || !ConnectOptions.TryParseHost(arguments[0], out host))
        {
            host = null;
            return false;
        }

        for (int i = 1; i < arguments.Length; i++)
        {
            switch (arguments[i])
            {
#if DOMENT_SIMULATION
                // --yes accepts a pairing without a person comparing the code, so only simulation builds take it.
                case "--yes" when !yes:
                    yes = true;
                    break;
#endif

                case "--name" when nameText is null && i + 1 < arguments.Length:
                    nameText = arguments[++i];
                    break;

                case "--state-dir" when stateOption is null && i + 1 < arguments.Length:
                    stateOption = arguments[++i];
                    break;

                default:
                    return false;
            }
        }

        // A default name that the rules leave empty falls back to a fixed one rather than failing the command.
        name = nameText is null ? DeviceName.FromMachineName(Environment.MachineName) : DeviceName.FromText(nameText);
        if (nameText is null && name.Length == 0)
        {
            name = DeviceName.FromText("doment");
        }

        return name.Length > 0;
    }
}
