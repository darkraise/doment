using System.Globalization;
using Doment.Core.Security;
using Doment.Protocol.Control;

namespace Doment.Agent;

internal static class PairCommand
{
    private const int NoAgent = 1;
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);

    // arguments: everything after "pair".
    public static int Run(ReadOnlySpan<string> arguments, TextWriter stdout, TextWriter stderr, TextReader stdin)
    {
        if (!TryParse(arguments, out int seconds, out bool yes, out string? stateOption))
        {
            stderr.Write(ListenCommand.Usage);
            return 2;
        }

        string? directory = StateDirectory.Resolve(stateOption, "agent", Environment.GetEnvironmentVariable);
        if (directory is null)
        {
            stderr.Write("state directory: neither XDG_DATA_HOME nor HOME is set; pass --state-dir\n");
            return NoAgent;
        }

        using ControlClient? control = ControlClient.Open(directory, stderr, out int? refused);
        if (refused is { } code)
        {
            return code;
        }
        if (control is null || !control.Send(f => ControlWriter.WriteOpenPairing(f, (ushort)seconds)))
        {
            stderr.Write($"no agent answers on {Path.Combine(directory, "control.sock")}\n");
            return NoAgent;
        }

        string? peer = null;
        Task<string?>? answer = null;
        bool answered = false;
        while (true)
        {
            ControlReceive received = control.Receive(Tick, out ControlMessage message);
            if (received == ControlReceive.Timeout)
            {
                if (answer is { IsCompleted: true } && !answered)
                {
                    answered = true;
                    if (!control.Send(f => ControlWriter.WritePairingAnswer(f, Accepts(answer.Result))))
                    {
                        return Lost(stderr);
                    }
                }

                continue;
            }

            if (received != ControlReceive.Frame)
            {
                return Lost(stderr);
            }

            switch (message.Type)
            {
                case ControlType.PairingWaiting:
                    stdout.Write(string.Create(CultureInfo.InvariantCulture, $"waiting for a device ({message.Seconds} s)\n"));
                    break;

                case ControlType.PairingRequest:
                    peer = $"{ControlClient.Display(message.DeviceId)} {ControlClient.Text(message.Name)}";
                    stdout.Write($"{peer} wants to pair\ncode: {PairingCode.Format((int)message.Code)}\naccept? [y/N] ");
                    stdout.Flush();
                    if (yes)
                    {
                        stdout.Write("\n");
                        answered = true;
                        if (!control.Send(f => ControlWriter.WritePairingAnswer(f, true)))
                        {
                            return Lost(stderr);
                        }
                    }
                    else
                    {
                        answer = Task.Run(stdin.ReadLine);
                    }

                    break;

                case ControlType.PairingResult:
                    return Result(
                        (PairingOutcome)message.Outcome,
                        peer,
                        ControlClient.Text(message.Path),
                        ControlClient.Text(message.Cause),
                        seconds,
                        stdout,
                        stderr
                    );

                default:
                    return Lost(stderr);
            }
        }
    }

    private static int Result(
        PairingOutcome outcome,
        string? peer,
        string path,
        string cause,
        int seconds,
        TextWriter stdout,
        TextWriter stderr
    )
    {
        switch (outcome)
        {
            case PairingOutcome.Paired:
                stdout.Write($"paired {peer}\n");
                return 0;

            case PairingOutcome.DeclinedHere:
                stderr.Write("declined\n");
                return 3;

            case PairingOutcome.Expired:
                stderr.Write(string.Create(CultureInfo.InvariantCulture, $"no device asked to pair within {seconds} s\n"));
                return 4;

            case PairingOutcome.WindowOpen:
                stderr.Write("another pairing window is open\n");
                return 5;

            case PairingOutcome.DeclinedThere:
                stderr.Write("declined on the other device\n");
                return 6;

            case PairingOutcome.ListNotWritten:
                stderr.Write($"{path}: {cause}\n");
                return 6;

            default:
                stderr.Write("pairing failed\n");
                return 6;
        }
    }

    private static int Lost(TextWriter stderr)
    {
        stderr.Write("the agent closed the control connection\n");
        return NoAgent;
    }

    private static bool Accepts(string? line)
    {
        string answer = (line ?? string.Empty).Trim();
        return answer.Equals("y", StringComparison.OrdinalIgnoreCase) || answer.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParse(ReadOnlySpan<string> arguments, out int seconds, out bool yes, out string? stateOption)
    {
        seconds = 120;
        yes = false;
        stateOption = null;
        bool timed = false;
        for (int i = 0; i < arguments.Length; i++)
        {
            switch (arguments[i])
            {
#if DOMENT_SIMULATION
                // --yes accepts a pairing without a person comparing the code, so only simulation builds take it.
                case "--yes" when !yes:
                    yes = true;
                    break;
#endif

                case "--timeout"
                    when !timed
                        && i + 1 < arguments.Length
                        && int.TryParse(arguments[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                        && value is >= 10 and <= 600:
                    seconds = value;
                    timed = true;
                    i++;
                    break;

                case "--state-dir" when stateOption is null && i + 1 < arguments.Length:
                    stateOption = arguments[++i];
                    break;

                default:
                    return false;
            }
        }

        return true;
    }
}
