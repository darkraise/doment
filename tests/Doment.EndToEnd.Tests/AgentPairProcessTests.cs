using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Doment.Core.Seams;
using Doment.Core.Security;

namespace Doment.EndToEnd.Tests;

public enum AgentPairDecline
{
    Agent,
    Client,
}

public enum AgentPairExit
{
    NoListen,
    ExpiresWithSecondRefused,
    TimeoutBelowRange,
}

[Collection(EndToEndGroup.Name)]
[UnsupportedOSPlatform("windows")]
public sealed partial class AgentPairProcessTests(SimulationBuild build, PairedState paired)
    : IClassFixture<PairedState>,
        IDisposable
{
    private const string Id = "[A-Z2-7]{4}-[A-Z2-7]{4}-[A-Z2-7]{4}-[A-Z2-7]{4}";
    private const string Timestamp = @"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ";
    private const UnixFileMode Mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode Mode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);

    private readonly string _root = Directory.CreateTempSubdirectory("doment-agent-pair-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void BothAccept()
    {
        string agentState = Path.Combine(_root, "agent");
        string clientState = Path.Combine(_root, "client");
        string? clientId = null;
        ProcessResult? listedOnline = null;
        ProcessResult? revokedOnline = null;
        ProcessResult? emptyOnline = null;

        Pairing run = Pairing.Run(
            agentState,
            clientState,
            [],
            ["--yes"],
            "",
            ["--yes", "--name", "laptop"],
            "",
            whileListening: () =>
            {
                listedOnline = Agent(["devices", "--state-dir", agentState]);
                clientId = listedOnline.Output.Split(' ')[0];
                revokedOnline = Agent(["devices", "revoke", clientId, "--state-dir", agentState]);
                emptyOnline = Agent(["devices", "--state-dir", agentState]);
            }
        );

        Assert.True(run.Agent.ExitCode == 0, $"agent exit {run.Agent.ExitCode}: {run.Agent.Error}");
        Assert.True(run.Client.ExitCode == 0, $"client exit {run.Client.ExitCode}: {run.Client.Error}");
        Match agent = Regex.Match(
            run.Agent.Output,
            $@"^waiting for a device \(120 s\)\n({Id}) laptop wants to pair\ncode: (\d{{3}} \d{{3}})\naccept\? \[y/N\] \npaired \1 laptop\n$"
        );
        Assert.True(agent.Success, run.Agent.Output);
        Assert.Equal(
            $"host {run.AgentId} studio\ncode: {agent.Groups[2].Value}\naccept? [y/N] \npaired {run.AgentId} studio\n",
            run.Client.Output
        );
        Assert.Equal(agent.Groups[1].Value, clientId);
        Assert.Matches($"^{Regex.Escape(clientId!)} paired {Timestamp} laptop\n$", listedOnline!.Output);
        Assert.Equal(0, revokedOnline!.ExitCode);
        Assert.Equal($"revoked {clientId} sessions 0 laptop\n", revokedOnline.Output);
        Assert.Equal((0, ""), (emptyOnline!.ExitCode, emptyOnline.Output));
        Assert.Equal((0, ""), Exit(Agent(["devices", "--state-dir", agentState])));
        Assert.Matches(
            $"^{Regex.Escape(run.AgentId)} 127\\.0\\.0\\.1:{run.Port} paired {Timestamp} studio\n$",
            ClientPairProcessTests.Doment(["hosts", "--state-dir", clientState]).Output
        );
    }

    [Theory]
    [InlineData(AgentPairDecline.Agent)]
    [InlineData(AgentPairDecline.Client)]
    public void Declines(AgentPairDecline row)
    {
        string agentState = Path.Combine(_root, "agent");
        string clientState = Path.Combine(_root, "client");
        bool agentDeclines = row == AgentPairDecline.Agent;

        Pairing run = Pairing.Run(
            agentState,
            clientState,
            [],
            agentDeclines ? [] : ["--yes"],
            agentDeclines ? "n\n" : "",
            agentDeclines ? ["--yes"] : [],
            agentDeclines ? "" : "n\n"
        );

        Assert.True(run.Agent.ExitCode == (agentDeclines ? 3 : 6), $"agent exit {run.Agent.ExitCode}: {run.Agent.Error}");
        Assert.True(run.Client.ExitCode == (agentDeclines ? 6 : 3), $"client exit {run.Client.ExitCode}: {run.Client.Error}");
        Assert.False(File.Exists(Path.Combine(agentState, "paired-devices.json")), "the agent's list was written");
        Assert.False(File.Exists(Path.Combine(clientState, "paired-hosts.json")), "the client's list was written");
    }

    [Theory]
    [InlineData(AgentPairExit.NoListen)]
    [InlineData(AgentPairExit.ExpiresWithSecondRefused)]
    [InlineData(AgentPairExit.TimeoutBelowRange)]
    public void PairExits(AgentPairExit row)
    {
        string agentState = Path.Combine(_root, "agent");
        switch (row)
        {
            case AgentPairExit.NoListen:
                ProcessResult none = Agent(["pair", "--yes", "--state-dir", agentState]);
                Assert.True(none.ExitCode == 1, $"exit {none.ExitCode}: {none.Error}");
                Assert.Contains(Path.Combine(agentState, "control.sock"), none.Error, StringComparison.Ordinal);
                break;

            case AgentPairExit.ExpiresWithSecondRefused:
                // One 10-second window serves both rows of A27 and the expiry: the second pair runs while it is open.
                using (RunningProcess listen = Pairing.StartListen(agentState, [], out _, out _))
                {
                    var watch = Stopwatch.StartNew();
                    using ChildProcess first = ChildProcess.Start(
                        "doment-agent",
                        ["pair", "--timeout", "10", "--state-dir", agentState]
                    );
                    first.WaitForOutput("waiting for a device (10 s)\n", Generous);

                    ProcessResult second = Agent(["pair", "--state-dir", agentState]);
                    ProcessResult expired = first.Wait(Generous);

                    Assert.True(second.ExitCode == 5, $"second exit {second.ExitCode}: {second.Error}");
                    Assert.True(expired.ExitCode == 4, $"first exit {expired.ExitCode}: {expired.Error}");
                    Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(9.5), $"expired after {watch.Elapsed}");
                    listen.Signal("TERM");
                    Assert.Equal(0, listen.WaitForExit(Generous));
                }

                break;

            case AgentPairExit.TimeoutBelowRange:
                ProcessResult usage = Agent(["pair", "--timeout", "9", "--state-dir", agentState]);
                Assert.Equal(2, usage.ExitCode);
                Assert.StartsWith("usage: doment-agent ", usage.Error, StringComparison.Ordinal);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(row));
        }
    }

    [Fact]
    public void RevokeOffline()
    {
        (string agentState, _) = paired.CopyTo(Path.Combine(_root, "first"));
        ProcessResult listed = Agent(["devices", "--state-dir", agentState]);
        Match entry = Regex.Match(listed.Output, $"^({Id}) paired {Timestamp} (.+)\n$");
        Assert.True(entry.Success, listed.Output + listed.Error);
        string id = entry.Groups[1].Value;

        ProcessResult revoked = Agent(["devices", "revoke", id, "--state-dir", agentState]);

        Assert.True(revoked.ExitCode == 0, $"exit {revoked.ExitCode}: {revoked.Error}");
        Assert.Equal($"revoked {id} sessions 0 {entry.Groups[2].Value}\n", revoked.Output);
        Assert.Equal((0, ""), Exit(Agent(["devices", "--state-dir", agentState])));
        Assert.Equal(4, Agent(["devices", "revoke", "AAAA-AAAA-AAAA-AAAA", "--state-dir", agentState]).ExitCode);

        (string held, _) = paired.CopyTo(Path.Combine(_root, "second"));
        string list = Path.Combine(held, "paired-devices.json");
        byte[] before = File.ReadAllBytes(list);
        using (FileStream? holding = StateDirectory.Lock(held, "agent.lock", TimeSpan.Zero))
        {
            Assert.NotNull(holding);
            var watch = Stopwatch.StartNew();

            ProcessResult blocked = Agent(["devices", "revoke", id, "--state-dir", held]);

            Assert.True(blocked.ExitCode == 1, $"exit {blocked.ExitCode}: {blocked.Error}");
            Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(2), $"gave up after {watch.Elapsed}");
            Assert.Contains(Path.Combine(held, "agent.lock"), blocked.Error, StringComparison.Ordinal);
        }

        Assert.Equal(before, File.ReadAllBytes(list));
    }

    [Fact]
    public void ListNotWritten()
    {
        string agentState = Path.Combine(_root, "agent");
        string list = Path.Combine(agentState, "paired-devices.json");

        Pairing run = Pairing.Run(
            agentState,
            Path.Combine(_root, "client"),
            [],
            ["--yes"],
            "",
            ["--yes"],
            "",
            afterListening: () => Directory.CreateDirectory(list)
        );

        Assert.True(run.Agent.ExitCode == 6, $"agent exit {run.Agent.ExitCode}: {run.Agent.Error}");
        Assert.True(run.Client.ExitCode == 6, $"client exit {run.Client.ExitCode}: {run.Client.Error}");
        Assert.StartsWith(list + ": ", run.Agent.Error, StringComparison.Ordinal);
        Assert.True(Directory.Exists(list) && !Directory.EnumerateFileSystemEntries(list).Any(), "the agent's list changed");
    }

    [Fact]
    public void PairedStateCopiesKeepIds()
    {
        (string agentOne, string clientOne) = paired.CopyTo(Path.Combine(_root, "one"));
        (string agentTwo, string clientTwo) = paired.CopyTo(Path.Combine(_root, "two"));

        Assert.Equal(KeyId(agentOne), KeyId(agentTwo));
        Assert.Equal(KeyId(clientOne), KeyId(clientTwo));
        foreach (string state in new[] { agentOne, clientOne })
        {
            Assert.Equal(Mode0700, File.GetUnixFileMode(state));
            Assert.Equal(Mode0600, File.GetUnixFileMode(Path.Combine(state, "device-key.pem")));
        }

        Assert.Equal(Mode0600, File.GetUnixFileMode(Path.Combine(agentOne, "paired-devices.json")));
        Assert.Equal(Mode0600, File.GetUnixFileMode(Path.Combine(clientOne, "paired-hosts.json")));
    }

    private static (int, string) Exit(ProcessResult result) => (result.ExitCode, result.Output);

    private static DeviceId KeyId(string state)
    {
        Assert.Equal(KeyStoreStatus.Ok, new KeyFileStore(state).Open(out IDeviceKey? key).Status);
        using (key)
        {
            return key!.Id;
        }
    }

    private ProcessResult Agent(IEnumerable<string> arguments)
    {
        Assert.NotNull(build.Directory);
        return SimulationBuild.Run("doment-agent", arguments, Generous);
    }
}
