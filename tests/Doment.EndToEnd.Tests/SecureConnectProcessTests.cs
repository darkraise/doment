using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Core.Transport;
using Doment.Protocol.Secure;

namespace Doment.EndToEnd.Tests;

public enum TrustCase
{
    HostNotListed,
    SecondHostAtRecordedAddress,
    UnknownHostId,
    HostRemoved,
    SecondHostNamed,
}

public enum RefusalCase
{
    ClientNotPaired,
    KeyReadableByGroup,
    HostListDoesNotParse,
    NoCommonSuite,
}

public enum RevokeCase
{
    WhileStreaming,
    Offline,
    ListNotWritten,
}

// A class fixture: a client paired with two agents, the first through PairedState and the second after it, copied
// into fresh directories per test.
[UnsupportedOSPlatform("windows")]
public sealed class TwoHostsState : IDisposable
{
    private readonly PairedState _first = new();
    private readonly Lock _gate = new();
    private readonly string _root = Directory.CreateTempSubdirectory("doment-two-hosts-").FullName;
    private bool _paired;

    public void Dispose()
    {
        _first.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    public (string First, string Second, string Client) CopyTo(string root)
    {
        string first = Path.Combine(_root, "agent");
        string second = Path.Combine(_root, "second");
        string client = Path.Combine(_root, "client");
        lock (_gate)
        {
            if (!_paired)
            {
                _first.CopyTo(_root);
                Pairing run = Pairing.Run(second, client, [], ["--yes"], "", ["--yes"], "");
                if (run.Agent.ExitCode != 0 || run.Client.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"the second pairing failed: agent {run.Agent.ExitCode} {run.Agent.Error}; client {run.Client.ExitCode} {run.Client.Error}"
                    );
                }

                _paired = true;
            }
        }

        (string First, string Second, string Client) copy = (
            Path.Combine(root, "first"),
            Path.Combine(root, "second"),
            Path.Combine(root, "client")
        );
        PairedState.Copy(first, copy.First);
        PairedState.Copy(second, copy.Second);
        PairedState.Copy(client, copy.Client);
        return copy;
    }
}

// doment connect against real agents with the client's state (spec sections 6 and 11): which host key it pins, the
// refusals that come before or instead of a session, and revocation during and between sessions.
[Collection(EndToEndGroup.Name)]
[UnsupportedOSPlatform("windows")]
public sealed partial class SecureConnectProcessTests : IClassFixture<TwoHostsState>, IDisposable
{
    private const UnixFileMode Mode0640 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
    private const string UnknownId = "AAAA-BBBB-CCCC-DDDD";
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly string _root = Directory.CreateTempSubdirectory("doment-secure-connect-").FullName;
    private readonly string _first;
    private readonly string _second;
    private readonly string _client;

    public SecureConnectProcessTests(SimulationBuild build, TwoHostsState hosts)
    {
        Assert.NotNull(build.Directory);
        (_first, _second, _client) = hosts.CopyTo(_root);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(TrustCase.HostNotListed)]
    [InlineData(TrustCase.SecondHostAtRecordedAddress)]
    [InlineData(TrustCase.UnknownHostId)]
    [InlineData(TrustCase.HostRemoved)]
    [InlineData(TrustCase.SecondHostNamed)]
    public void Trust(TrustCase trust)
    {
        string firstId = StateKey.Display(_first);
        string secondId = StateKey.Display(_second);
        int recordedPort = RecordedPort(firstId);
        string client = _client;
        string[] extra = [];
        string agent = _first;
        int port = 0;
        switch (trust)
        {
            case TrustCase.HostNotListed:
                client = Path.Combine(_root, "unpaired");
                break;

            case TrustCase.SecondHostAtRecordedAddress:
                agent = _second;
                port = recordedPort;
                break;

            case TrustCase.UnknownHostId:
                extra = ["--host", UnknownId];
                break;

            case TrustCase.HostRemoved:
                port = recordedPort;
                ProcessResult removed = SimulationBuild.Run(
                    "doment",
                    ["hosts", "remove", firstId, "--state-dir", _client],
                    Generous
                );
                Assert.True(removed.ExitCode == 0, $"hosts remove exited {removed.ExitCode}: {removed.Error}");
                break;

            case TrustCase.SecondHostNamed:
                agent = _second;
                port = recordedPort;
                extra = ["--host", secondId];
                break;
        }

        using RunningProcess listen = StartListen(agent, port, out string destination);
        ProcessResult result = SimulationBuild.Run(
            "doment",
            ["connect", destination, "--frames", "30", "--state-dir", client, .. extra],
            Generous
        );

        if (trust == TrustCase.SecondHostNamed)
        {
            Assert.True(result.ExitCode == 0, $"exited {result.ExitCode}: {result.Error}");
            Assert.True(JsonLine(result.Output).GetProperty("ended").GetBoolean());
            return;
        }

        Assert.True(result.ExitCode == 7, $"exited {result.ExitCode}: {result.Error}");
        string received = agent == _second ? secondId : firstId;
        Assert.Contains($"untrusted host {destination} key {received}\n", result.Error, StringComparison.Ordinal);
        Assert.False(JsonLine(result.Output).GetProperty("accepted").GetBoolean());
    }

    [Theory]
    [InlineData(RefusalCase.ClientNotPaired)]
    [InlineData(RefusalCase.KeyReadableByGroup)]
    [InlineData(RefusalCase.HostListDoesNotParse)]
    [InlineData(RefusalCase.NoCommonSuite)]
    public void Refusals(RefusalCase refusal)
    {
        switch (refusal)
        {
            case RefusalCase.ClientNotPaired:
            {
                File.Delete(Path.Combine(_first, "paired-devices.json"));
                using RunningProcess listen = StartListen(_first, 0, out string destination);

                ProcessResult result = Connect(destination, "--frames", "30");

                Assert.True(result.ExitCode == 8, $"exited {result.ExitCode}: {result.Error}");
                JsonElement json = JsonLine(result.Output);
                Assert.False(json.GetProperty("accepted").GetBoolean());
                Assert.Equal(0, json.GetProperty("complete").GetInt64());
                string clientId = StateKey.Display(_client);
                listen.WaitForLine(
                    l =>
                        l.StartsWith("handshake refused peer 127.0.0.1:", StringComparison.Ordinal)
                        && l.EndsWith($" device {clientId} reason not-paired", StringComparison.Ordinal),
                    Wait
                );
                listen.Signal("TERM");
                Assert.Equal(0, listen.WaitForExit(Wait));
                Assert.Contains(listen.ErrorLines(), l => StopLine().IsMatch(l));
                break;
            }

            case RefusalCase.KeyReadableByGroup:
            case RefusalCase.HostListDoesNotParse:
            {
                string path = Path.Combine(
                    _client,
                    refusal == RefusalCase.KeyReadableByGroup ? "device-key.pem" : "paired-hosts.json"
                );
                if (refusal == RefusalCase.KeyReadableByGroup)
                {
                    File.SetUnixFileMode(path, Mode0640);
                }
                else
                {
                    File.WriteAllText(path, "{ not json");
                }

                byte[] before = File.ReadAllBytes(path);
                UnixFileMode mode = File.GetUnixFileMode(path);
                using UdpDatagramSocket sink = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
                var bound = (IPEndPoint)new IPEndPoint(IPAddress.Loopback, 0).Create(sink.LocalAddress);

                ProcessResult result = Connect($"127.0.0.1:{bound.Port}", "--frames", "30");

                Assert.True(result.ExitCode == 9, $"exited {result.ExitCode}: {result.Error}");
                Assert.Contains(path + ": ", result.Error, StringComparison.Ordinal);
                Assert.Equal(string.Empty, result.Output);
                Assert.Equal(before, File.ReadAllBytes(path));
                Assert.Equal(mode, File.GetUnixFileMode(path));
                var buffer = new byte[SecureLimits.MaxDatagram * 2];
                var from = new SocketAddress(AddressFamily.InterNetwork);
                Assert.False(sink.TryReceive(buffer, from, TimeSpan.FromMilliseconds(300), out _), "a datagram was sent");
                break;
            }

            case RefusalCase.NoCommonSuite:
            {
                using UdpDatagramSocket host = UdpDatagramSocket.Open(new IPEndPoint(IPAddress.Loopback, 0));
                var bound = (IPEndPoint)new IPEndPoint(IPAddress.Loopback, 0).Create(host.LocalAddress);
                using var stop = new CancellationTokenSource();
                int hellos = 0;
                var refuser = new Thread(() =>
                {
                    var buffer = new byte[SecureLimits.MaxDatagram * 2];
                    var refusal = new byte[SecureLimits.HeaderBytes + 1];
                    int length = SecureWriter.WriteHelloRefused(refusal, 1);
                    var from = new SocketAddress(AddressFamily.InterNetwork);
                    while (!stop.IsCancellationRequested)
                    {
                        if (
                            host.TryReceive(buffer, from, TimeSpan.FromMilliseconds(50), out int received)
                            && SecureParser.Parse(buffer.AsSpan(0, received), out SecureMessage message) == SecureRejection.None
                            && message.Type == SecureType.ClientHello
                        )
                        {
                            Interlocked.Increment(ref hellos);
                            host.Send(refusal.AsSpan(0, length), from);
                        }
                    }
                })
                {
                    IsBackground = true,
                };
                refuser.Start();
                var watch = Stopwatch.StartNew();

                ProcessResult result = Connect($"127.0.0.1:{bound.Port}", "--frames", "30");
                TimeSpan elapsed = watch.Elapsed;
                Thread.Sleep(300);
                stop.Cancel();
                refuser.Join();

                Assert.True(result.ExitCode == 4, $"exited {result.ExitCode}: {result.Error}");
                Assert.InRange(elapsed, TimeSpan.FromSeconds(4.5), TimeSpan.FromSeconds(7));
                Assert.Contains("no common suite\n", result.Error, StringComparison.Ordinal);
                Assert.Equal(25, Volatile.Read(ref hellos));
                break;
            }
        }
    }

    [Theory]
    [InlineData(RevokeCase.WhileStreaming)]
    [InlineData(RevokeCase.Offline)]
    [InlineData(RevokeCase.ListNotWritten)]
    public void RevokeMidStream(RevokeCase revoke)
    {
        string clientId = StateKey.Display(_client);
        if (revoke == RevokeCase.Offline)
        {
            ProcessResult offline = Revoke(clientId);
            Assert.True(offline.ExitCode == 0, $"revoke exited {offline.ExitCode}: {offline.Error}");
            Assert.StartsWith($"revoked {clientId} sessions 0 ", offline.Output, StringComparison.Ordinal);
            using RunningProcess restarted = StartListen(_first, 0, out string address);

            ProcessResult refused = Connect(address, "--frames", "30");

            Assert.True(refused.ExitCode == 8, $"exited {refused.ExitCode}: {refused.Error}");
            restarted.WaitForLine(l => l.EndsWith($" device {clientId} reason not-paired", StringComparison.Ordinal), Wait);
            return;
        }

        using RunningProcess listen = StartListen(_first, 0, out string destination);
        using RunningProcess streaming = RunningProcess.Start("doment", ConnectArguments(destination, "--duration", "20"));
        listen.WaitForLine(
            l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains(" open peer ", StringComparison.Ordinal),
            Wait
        );
        string list = Path.Combine(_first, "paired-devices.json");
        if (revoke == RevokeCase.ListNotWritten)
        {
            File.Delete(list);
            Directory.CreateDirectory(list);
        }

        var watch = Stopwatch.StartNew();
        ProcessResult result = Revoke(clientId);
        listen.WaitForLine(
            l =>
                l.StartsWith("session ", StringComparison.Ordinal)
                && l.Contains(" close ", StringComparison.Ordinal)
                && l.Contains(" end revoked ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5)
        );
        Assert.Equal(8, streaming.WaitForExit(TimeSpan.FromSeconds(5)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"the session ended {watch.Elapsed} after the revoke started");

        if (revoke == RevokeCase.WhileStreaming)
        {
            Assert.True(result.ExitCode == 0, $"revoke exited {result.ExitCode}: {result.Error}");
            Assert.StartsWith($"revoked {clientId} sessions 1 ", result.Output, StringComparison.Ordinal);
            ProcessResult devices = SimulationBuild.Run("doment-agent", ["devices", "--state-dir", _first], Generous);
            Assert.Equal(0, devices.ExitCode);
            Assert.DoesNotContain(clientId, devices.Output, StringComparison.Ordinal);
        }
        else
        {
            Assert.True(result.ExitCode == 1, $"revoke exited {result.ExitCode}: {result.Error}");
            Assert.StartsWith(list + ": ", result.Error, StringComparison.Ordinal);
            Assert.True(result.Error.Length > list.Length + 3, $"no cause in: {result.Error}");
            Assert.True(Directory.Exists(list), "the list changed");
        }

        ProcessResult next = Connect(destination, "--frames", "30");
        Assert.True(next.ExitCode == 8, $"the next connect exited {next.ExitCode}: {next.Error}");
    }

    [GeneratedRegex(@"^listening 127\.0\.0\.1:(\d+)$")]
    private static partial Regex ListeningLine();

    [GeneratedRegex(@"^endpoint stop clear \d+ unknownConnection \d+ handshakesDropped \d+$")]
    private static partial Regex StopLine();

    private ProcessResult Revoke(string clientId) =>
        SimulationBuild.Run("doment-agent", ["devices", "revoke", clientId, "--state-dir", _first], Generous);

    private string[] ConnectArguments(string destination, params string[] options) =>
        ["connect", destination, .. options, "--state-dir", _client, "--host", StateKey.Display(_first)];

    private ProcessResult Connect(string destination, params string[] options) =>
        SimulationBuild.Run("doment", ConnectArguments(destination, options), Generous);

    // The port the client recorded when it paired with the first agent.
    private int RecordedPort(string firstId)
    {
        KeyStoreResult opened = PairedListFile.Open(_client, "paired-hosts.json", "client.lock", null, out PairedListFile? list);
        Assert.Equal(KeyStoreStatus.Ok, opened.Status);
        PairedEntry entry = Assert.Single(list!.Entries, e => e.Id.Display == firstId);
        return IPEndPoint.Parse(entry.Address!).Port;
    }

    private static RunningProcess StartListen(string state, int port, out string destination)
    {
        RunningProcess listen = RunningProcess.Start(
            "doment-agent",
            ["listen", "--port", port.ToString(CultureInfo.InvariantCulture), "--bind", "127.0.0.1", "--state-dir", state]
        );
        try
        {
            string line = listen.WaitForLine(l => l.StartsWith("listening ", StringComparison.Ordinal), Wait);
            destination = "127.0.0.1:" + ListeningLine().Match(line).Groups[1].Value;
            return listen;
        }
        catch
        {
            listen.Dispose();
            throw;
        }
    }

    private static JsonElement JsonLine(string output)
    {
        string line = Assert.Single(output.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        using JsonDocument document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    }
}
