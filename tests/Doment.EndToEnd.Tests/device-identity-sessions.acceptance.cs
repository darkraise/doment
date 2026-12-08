using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Doment.EndToEnd.Tests;

/// <summary>
/// Acceptance tests of the device-identity-sessions spec through the two executables (A1, A2, A5, A6, A14, A22, A23,
/// A26, A27, A28, A31, A35, A36, A37, A38, A40, A41, A42). Every process gets a state directory of its own; the
/// expectations are the literal values of sections 4, 5, 8, 10 and 11 of the spec.
/// </summary>
[Collection(EndToEndGroup.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class DeviceIdentitySessionsEndToEndAcceptance(SimulationBuild build, PairedState paired)
    : IClassFixture<PairedState>,
        IDisposable
{
    private const string Id = "[A-Z2-7]{4}-[A-Z2-7]{4}-[A-Z2-7]{4}-[A-Z2-7]{4}";
    private const string Timestamp = @"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ";
    private const UnixFileMode Mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode Mode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private readonly string _root = Directory.CreateTempSubdirectory("doment-qa-e2e-").FullName;
    private int _counter;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Fresh(string name) => Path.Combine(_root, name + (++_counter).ToString(CultureInfo.InvariantCulture));

    private static ProcessResult Agent(params string[] arguments) => SimulationBuild.Run("doment-agent", arguments, Generous);

    private static ProcessResult Cli(params string[] arguments) => SimulationBuild.Run("doment", arguments, Generous);

    private (string Agent, string Client) Paired()
    {
        string root = Directory.CreateDirectory(Fresh("paired")).FullName;
        return paired.CopyTo(root);
    }

    private static string Listing(ProcessResult result) =>
        $"exit {result.ExitCode}\nstdout:\n{result.Output}\nstderr:\n{result.Error}";

    private static string ClientIdOf(string agentState)
    {
        ProcessResult devices = Agent("devices", "--state-dir", agentState);
        Assert.Equal(0, devices.ExitCode);
        return devices.Output.Split(' ')[0];
    }

    // A child process whose standard input stays open until the test writes to it.
    private sealed class Held : IDisposable
    {
        private readonly Process _process;
        private readonly StringBuilder _output = new();
        private readonly StringBuilder _error = new();

        private Held(Process process)
        {
            _process = process;
            process.OutputDataReceived += (_, e) =>
            {
                lock (_output)
                {
                    _output.Append(e.Data).Append('\n');
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                lock (_error)
                {
                    _error.Append(e.Data).Append('\n');
                }
            };
        }

        public static Held Start(string file, params string[] arguments)
        {
            var start = new ProcessStartInfo(file)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (string argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            var held = new Held(Process.Start(start)!);
            held._process.BeginOutputReadLine();
            held._process.BeginErrorReadLine();
            return held;
        }

        public string Output
        {
            get
            {
                lock (_output)
                {
                    return _output.ToString();
                }
            }
        }

        public void WaitForOutput(string text, TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (!Output.Contains(text, StringComparison.Ordinal))
            {
                Assert.True(watch.Elapsed < timeout && !_process.HasExited, $"no \"{text}\" in:\n{Output}");
                Thread.Sleep(10);
            }
        }

        public void WriteLine(string line)
        {
            _process.StandardInput.WriteLine(line);
            _process.StandardInput.Flush();
        }

        public int WaitForExit(TimeSpan timeout)
        {
            Assert.True(_process.WaitForExit(timeout), "the process did not exit");
            _process.WaitForExit();
            return _process.ExitCode;
        }

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit();
                }
            }
            finally
            {
                _process.Dispose();
            }
        }
    }

    // ---- A1 and A5 ---------------------------------------------------------------------------------------------

    [Fact]
    public void a1_first_run_creates_a_0600_key_in_a_0700_directory_and_a_second_run_reports_the_same_device_id()
    {
        string agentState = Fresh("agent");
        string clientState = Fresh("client");

        Pairing first = Pairing.Run(agentState, clientState, [], [], "y\n", ["--name", "laptop"], "y\n");

        Assert.Equal(0, first.Agent.ExitCode);
        Assert.Equal(0, first.Client.ExitCode);
        foreach (string state in new[] { agentState, clientState })
        {
            Assert.Equal(Mode0700, File.GetUnixFileMode(state));
            Assert.Equal(Mode0600, File.GetUnixFileMode(Path.Combine(state, "device-key.pem")));
        }

        string clientIdFirst = Regex
            .Match(first.Agent.Output, $"^({Id}) laptop wants to pair$", RegexOptions.Multiline)
            .Groups[1]
            .Value;
        Assert.NotEmpty(clientIdFirst);

        Pairing second = Pairing.Run(agentState, clientState, [], [], "y\n", ["--name", "laptop"], "y\n");

        Assert.Equal(0, second.Agent.ExitCode);
        Assert.Equal(first.AgentId, second.AgentId);
        string clientIdSecond = Regex
            .Match(second.Agent.Output, $"^({Id}) laptop wants to pair$", RegexOptions.Multiline)
            .Groups[1]
            .Value;
        Assert.Equal(clientIdFirst, clientIdSecond);
        Assert.Equal(Mode0600, File.GetUnixFileMode(Path.Combine(agentState, "device-key.pem")));
        Assert.Equal(Mode0600, File.GetUnixFileMode(Path.Combine(clientState, "device-key.pem")));
    }

    [Fact]
    public void a5_both_users_answering_y_see_the_same_code_exit_0_and_list_each_other_with_name_and_id()
    {
        string agentState = Fresh("agent");
        string clientState = Fresh("client");

        Pairing run = Pairing.Run(agentState, clientState, [], [], "y\n", ["--name", "laptop"], "y\n");

        Assert.True(run.Agent.ExitCode == 0, Listing(run.Agent));
        Assert.True(run.Client.ExitCode == 0, Listing(run.Client));
        string agentCode = Regex.Match(run.Agent.Output, @"^code: \d{3} \d{3}$", RegexOptions.Multiline).Value;
        string clientCode = Regex.Match(run.Client.Output, @"^code: \d{3} \d{3}$", RegexOptions.Multiline).Value;
        Assert.NotEmpty(agentCode);
        Assert.Equal(agentCode, clientCode);
        string clientId = Regex.Match(run.Agent.Output, $"^({Id}) laptop wants to pair$", RegexOptions.Multiline).Groups[1].Value;
        Assert.EndsWith($"accept? [y/N] paired {clientId} laptop\n", run.Agent.Output, StringComparison.Ordinal);
        Assert.Contains($"host {run.AgentId} studio\n", run.Client.Output, StringComparison.Ordinal);
        Assert.Contains($"paired {run.AgentId} studio\n", run.Client.Output, StringComparison.Ordinal);

        ProcessResult devices = Agent("devices", "--state-dir", agentState);
        ProcessResult hosts = Cli("hosts", "--state-dir", clientState);

        Assert.Equal(0, devices.ExitCode);
        Assert.Matches($"^{clientId} paired {Timestamp} laptop\n$", devices.Output);
        Assert.Equal(0, hosts.ExitCode);
        Assert.Matches($"^{run.AgentId} 127\\.0\\.0\\.1:{run.Port} paired {Timestamp} studio\n$", hosts.Output);
    }

    // ---- A6 ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("agent")]
    [InlineData("client")]
    public void a6_when_either_user_declines_neither_side_adds_the_other(string decliner)
    {
        string agentState = Fresh("agent");
        string clientState = Fresh("client");

        Pairing run = Pairing.Run(
            agentState,
            clientState,
            [],
            [],
            decliner == "agent" ? "n\n" : "y\n",
            ["--name", "laptop"],
            decliner == "client" ? "n\n" : "y\n"
        );

        ProcessResult decliningSide = decliner == "agent" ? run.Agent : run.Client;
        ProcessResult otherSide = decliner == "agent" ? run.Client : run.Agent;
        Assert.True(decliningSide.ExitCode == 3, Listing(decliningSide));
        Assert.True(otherSide.ExitCode == 6, Listing(otherSide));
        Assert.Equal("", Agent("devices", "--state-dir", agentState).Output);
        Assert.Equal("", Cli("hosts", "--state-dir", clientState).Output);
    }

    // ---- A2 ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("directory 0750")]
    [InlineData("key 0640")]
    [InlineData("key text")]
    [InlineData("key P-384")]
    public void a2_an_exposed_or_corrupt_state_stops_listen_with_exit_3_and_connect_with_exit_9_naming_the_path(string spoil)
    {
        (string agentState, string clientState) = Paired();
        foreach ((string state, bool agent) in new[] { (agentState, true), (clientState, false) })
        {
            string key = Path.Combine(state, "device-key.pem");
            File.SetUnixFileMode(state, Mode0700);
            File.SetUnixFileMode(key, Mode0600);
            string sensitive = spoil.StartsWith("directory", StringComparison.Ordinal) ? state : key;
            switch (spoil)
            {
                case "directory 0750":
                    File.SetUnixFileMode(state, Mode0700 | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
                    break;
                case "key 0640":
                    File.SetUnixFileMode(key, Mode0600 | UnixFileMode.GroupRead);
                    break;
                case "key text":
                    File.WriteAllText(key, "not a PEM key\n");
                    break;
                default:
                    using (
                        var p384 = System.Security.Cryptography.ECDsa.Create(
                            System.Security.Cryptography.ECCurve.NamedCurves.nistP384
                        )
                    )
                    {
                        File.WriteAllText(key, p384.ExportPkcs8PrivateKeyPem());
                    }

                    break;
            }

            byte[] before = File.ReadAllBytes(key);
            UnixFileMode keyMode = File.GetUnixFileMode(key);
            UnixFileMode stateMode = File.GetUnixFileMode(state);

            ProcessResult result = agent
                ? Agent("listen", "--port", "0", "--bind", "127.0.0.1", "--state-dir", state)
                : Cli("connect", "127.0.0.1:9", "--frames", "1", "--state-dir", state);

            Assert.True(result.ExitCode == (agent ? 3 : 9), Listing(result));
            Assert.Contains(sensitive, result.Error, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllBytes(key));
            Assert.Equal(keyMode, File.GetUnixFileMode(key));
            Assert.Equal(stateMode, File.GetUnixFileMode(state));
        }
    }

    // ---- A40 ---------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("not json")]
    [InlineData("id not the hash of the key")]
    [InlineData("repeated id")]
    [InlineData("mode 0644")]
    public void a40_a_bad_paired_list_stops_listen_with_exit_3_and_connect_with_exit_9_naming_the_file(string spoil)
    {
        (string agentState, string clientState) = Paired();
        foreach (
            (string state, string fileName, bool agent) in new[]
            {
                (agentState, "paired-devices.json", true),
                (clientState, "paired-hosts.json", false),
            }
        )
        {
            string file = Path.Combine(state, fileName);
            JsonNode document = JsonNode.Parse(File.ReadAllText(file))!;
            JsonArray entries = document["devices"]!.AsArray();
            switch (spoil)
            {
                case "not json":
                    File.WriteAllText(file, "{\"schema\": ");
                    break;
                case "id not the hash of the key":
                    string id = entries[0]!["id"]!.GetValue<string>();
                    entries[0]!["id"] = (id[0] == 'A' ? 'B' : 'A') + id[1..];
                    File.WriteAllText(file, document.ToJsonString());
                    break;
                case "repeated id":
                    entries.Add(JsonNode.Parse(entries[0]!.ToJsonString()));
                    File.WriteAllText(file, document.ToJsonString());
                    break;
                default:
                    File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
                    break;
            }

            ProcessResult result = agent
                ? Agent("listen", "--port", "0", "--bind", "127.0.0.1", "--state-dir", state)
                : Cli("connect", "127.0.0.1:9", "--frames", "1", "--state-dir", state);

            Assert.True(result.ExitCode == (agent ? 3 : 9), Listing(result));
            Assert.Contains(file, result.Error, StringComparison.Ordinal);
        }
    }

    // ---- A22 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a22_a_revoke_during_a_streaming_session_closes_it_with_end_revoked_and_connect_exits_8_within_5_seconds()
    {
        (string agentState, string clientState) = Paired();
        string clientId = ClientIdOf(agentState);
        using RunningProcess listen = Pairing.StartListen(agentState, [], out int port, out string agentId);
        using ChildProcess connect = ChildProcess.Start(
            "doment",
            ["connect", $"127.0.0.1:{port}", "--duration", "120", "--host", agentId, "--state-dir", clientState]
        );
        listen.WaitForLine(
            l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains(" open ", StringComparison.Ordinal),
            Wait
        );
        Thread.Sleep(1000);

        var watch = Stopwatch.StartNew();
        ProcessResult revoke = Agent("devices", "revoke", clientId, "--state-dir", agentState);
        string close = listen.WaitForLine(
            l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains(" close ", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5) - watch.Elapsed
        );
        TimeSpan closedAfter = watch.Elapsed;
        ProcessResult client = connect.Wait(TimeSpan.FromSeconds(5) - watch.Elapsed);
        TimeSpan exitedAfter = watch.Elapsed;

        Assert.True(revoke.ExitCode == 0, Listing(revoke));
        Assert.Matches($"^revoked {clientId} sessions 1 .+\n$", revoke.Output);
        Assert.Contains(" end revoked", close, StringComparison.Ordinal);
        Assert.True(closedAfter < TimeSpan.FromSeconds(5), $"the close line came after {closedAfter}");
        Assert.True(client.ExitCode == 8, Listing(client));
        Assert.True(exitedAfter < TimeSpan.FromSeconds(5), $"connect exited after {exitedAfter}");
        Assert.DoesNotContain(clientId, Agent("devices", "--state-dir", agentState).Output, StringComparison.Ordinal);
    }

    // ---- A23 and A38 -------------------------------------------------------------------------------------------

    [Fact]
    public void a23_a_revoke_with_no_agent_edits_the_file_and_the_next_listen_refuses_the_device_and_logs_it()
    {
        (string agentState, string clientState) = Paired();
        string clientId = ClientIdOf(agentState);

        ProcessResult revoke = Agent("devices", "revoke", clientId, "--state-dir", agentState);

        Assert.True(revoke.ExitCode == 0, Listing(revoke));
        Assert.Matches($"^revoked {clientId} sessions 0 .+\n$", revoke.Output);
        Assert.Equal("", Agent("devices", "--state-dir", agentState).Output);
        using RunningProcess listen = Pairing.StartListen(agentState, [], out int port, out string agentId);

        ProcessResult connect = Cli(
            "connect",
            $"127.0.0.1:{port}",
            "--frames",
            "5",
            "--host",
            agentId,
            "--state-dir",
            clientState
        );

        Assert.True(connect.ExitCode == 8, Listing(connect));
        string refused = listen.WaitForLine(l => l.StartsWith("handshake refused ", StringComparison.Ordinal), Wait);
        Assert.Matches($"^handshake refused peer 127\\.0\\.0\\.1:\\d+ device {clientId} reason not-paired$", refused);
        listen.Signal("TERM");
        listen.WaitForExit(Wait);
        string stop = listen.ErrorLines().Last(l => l.StartsWith("endpoint stop ", StringComparison.Ordinal));
        Assert.Matches(@"^endpoint stop clear \d+ unknownConnection \d+ handshakesDropped \d+$", stop);
        Assert.DoesNotContain(listen.ErrorLines(), l => l.StartsWith("connection ", StringComparison.Ordinal));
    }

    // ---- A26 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a26_a_control_connection_from_another_uid_is_closed_before_any_frame_is_read_and_the_socket_is_0600()
    {
        if (Environment.UserName != "root" || !File.Exists("/usr/bin/setpriv") || !File.Exists("/usr/bin/python3"))
        {
            Assert.Skip("this test needs root, setpriv and python3 to connect from another uid");
        }

        File.SetUnixFileMode(_root, (UnixFileMode)0b111_101_101);
        string outer = Directory.CreateDirectory(Fresh("a26")).FullName;
        File.SetUnixFileMode(
            outer,
            UnixFileMode.UserRead
                | UnixFileMode.UserWrite
                | UnixFileMode.UserExecute
                | UnixFileMode.GroupExecute
                | UnixFileMode.OtherExecute
        );
        string state = Path.Combine(outer, "st");
        using RunningProcess listen = Pairing.StartListen(state, [], out _, out _);
        string socket = Path.Combine(state, "control.sock");
        Assert.Equal(Mode0600, File.GetUnixFileMode(socket));
        Assert.Equal(Mode0700, File.GetUnixFileMode(state));

        // Open the file system permissions so that only the agent's uid check stands between the peer and the socket.
        File.SetUnixFileMode(state, (UnixFileMode)0b111_111_111);
        File.SetUnixFileMode(socket, (UnixFileMode)0b110_110_110);
        const string Script = """
            import socket, sys
            s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            s.settimeout(5)
            s.connect(sys.argv[1])
            try:
                s.sendall(bytes([0, 1, 3]))
                data = s.recv(100)
            except (ConnectionResetError, BrokenPipeError):
                data = b''
            sys.stdout.write(data.hex())
            """;

        ProcessResult root = SimulationBuild.Run("python3", ["-I", "-c", Script, socket], Wait);
        ProcessResult stranger = SimulationBuild.Run(
            "setpriv",
            ["--reuid=65534", "--regid=65534", "--clear-groups", "python3", "-I", "-c", Script, socket],
            Wait
        );

        Assert.True(root.ExitCode == 0, Listing(root));
        Assert.Equal("000114", root.Output);
        Assert.True(stranger.ExitCode == 0, Listing(stranger));
        Assert.Equal("", stranger.Output);
    }

    // ---- A27 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a27_a_second_listen_on_a_state_directory_in_use_exits_3_and_a_second_pair_while_a_window_is_open_exits_5()
    {
        string state = Fresh("agent");
        using RunningProcess listen = Pairing.StartListen(state, [], out _, out _);

        ProcessResult second = Agent("listen", "--port", "0", "--bind", "127.0.0.1", "--state-dir", state);

        Assert.True(second.ExitCode == 3, Listing(second));
        using Held window = Held.Start("doment-agent", "pair", "--state-dir", state);
        window.WaitForOutput("waiting for a device", Wait);
        ProcessResult another = Agent("pair", "--state-dir", state);
        Assert.True(another.ExitCode == 5, Listing(another));
    }

    // ---- A28 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a28_devices_lists_each_paired_device_and_a_revoke_matching_no_device_exits_4()
    {
        (string agentState, _) = Paired();

        ProcessResult devices = Agent("devices", "--state-dir", agentState);
        ProcessResult none = Agent("devices", "revoke", "AAAA-AAAA-AAAA-AAAA", "--state-dir", agentState);

        Assert.Equal(0, devices.ExitCode);
        Assert.Matches($"^{Id} paired {Timestamp} .+\n$", devices.Output);
        Assert.True(none.ExitCode == 4, Listing(none));
        Assert.Matches($"^{Id} paired {Timestamp} .+\n$", Agent("devices", "--state-dir", agentState).Output);
    }

    // ---- A31 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a31_yes_exists_in_simulation_builds_and_a_release_build_prints_its_usage_line_and_exits_2()
    {
        // Simulation builds: the template pairing of the fixture ran both pair commands with --yes.
        (string agentState, string clientState) = Paired();
        Assert.Matches($"^{Id} paired ", Agent("devices", "--state-dir", agentState).Output);
        Assert.Matches($"^{Id} 127\\.0\\.0\\.1:\\d+ paired ", Cli("hosts", "--state-dir", clientState).Output);

        // Release builds: the commands run, and --yes alone is answered with the usage line.
        string output = Directory.CreateDirectory(Fresh("release")).FullName;
        string agent = BuildRelease(output, "src/Doment.Agent/Doment.Agent.csproj", "doment-agent");
        string cli = BuildRelease(output, "src/Doment.Cli/Doment.Cli.csproj", "doment");
        RejectsWithUsage(agent, "doment-agent", ["pair", "--yes"], ["--yes"]);
        RejectsWithUsage(cli, "doment", ["pair", "127.0.0.1:1", "--yes"], ["--yes"]);

        ProcessResult devices = SimulationBuild.Run(agent, ["devices", "--state-dir", Fresh("release-agent")], Wait);
        Assert.True(devices.ExitCode == 0, Listing(devices));
        Assert.Equal(string.Empty, devices.Output);
        ProcessResult hosts = SimulationBuild.Run(cli, ["hosts", "--state-dir", Fresh("release-client")], Wait);
        Assert.True(hosts.ExitCode == 0, Listing(hosts));
        Assert.Equal(string.Empty, hosts.Output);
    }

    private string BuildRelease(string output, string project, string executable)
    {
        string directory = Path.Combine(output, executable);
        ProcessResult built = SimulationBuild.Run(
            "dotnet",
            [
                "build",
                Path.Combine(build.Root, project),
                "-c",
                "Release",
                "-o",
                directory,
                "--disable-build-servers",
                "-nologo",
                "-v",
                "q",
            ],
            TimeSpan.FromSeconds(580)
        );
        Assert.True(built.ExitCode == 0, Listing(built));
        return Path.Combine(directory, executable);
    }

    private static void RejectsWithUsage(string exe, string executable, params string[][] invocations)
    {
        ProcessResult usage = SimulationBuild.Run(exe, ["bogus-argument"], Wait);
        Assert.Equal(2, usage.ExitCode);
        Assert.StartsWith("usage: " + executable, usage.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("--yes", usage.Error, StringComparison.Ordinal);
        foreach (string[] invocation in invocations)
        {
            ProcessResult result = SimulationBuild.Run(exe, invocation, Wait);
            Assert.True(result.ExitCode == 2, $"{executable} {string.Join(' ', invocation)}: {Listing(result)}");
            Assert.Equal(usage.Error, result.Error);
        }
    }

    // ---- A35 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a35_with_a_directory_in_place_of_the_list_a_pairing_fails_and_a_revoke_still_ends_the_session_and_exits_1()
    {
        (string agentState, string clientState) = Paired();
        string clientId = ClientIdOf(agentState);
        string list = Path.Combine(agentState, "paired-devices.json");
        using RunningProcess listen = Pairing.StartListen(agentState, [], out int port, out string agentId);
        File.Delete(list);
        Directory.CreateDirectory(list);

        string newClient = Fresh("newclient");
        using ChildProcess agentPair = ChildProcess.Start("doment-agent", ["pair", "--state-dir", agentState], "y\n");
        agentPair.WaitForOutput("waiting for a device", Wait);
        using ChildProcess newPairing = ChildProcess.Start(
            "doment",
            ["pair", $"127.0.0.1:{port}", "--name", "tablet", "--state-dir", newClient],
            "y\n"
        );
        ProcessResult newPair = newPairing.Wait(Generous);
        ProcessResult agentResult = agentPair.Wait(Generous);
        Assert.Equal(6, agentResult.ExitCode);
        Assert.Contains("paired-devices.json", agentResult.Output + agentResult.Error, StringComparison.Ordinal);
        Assert.True(newPair.ExitCode == 6, Listing(newPair));
        Assert.Equal("", Cli("hosts", "--state-dir", newClient).Output);

        using ChildProcess connect = ChildProcess.Start(
            "doment",
            ["connect", $"127.0.0.1:{port}", "--duration", "120", "--host", agentId, "--state-dir", clientState]
        );
        listen.WaitForLine(
            l => l.StartsWith("session ", StringComparison.Ordinal) && l.Contains(" open ", StringComparison.Ordinal),
            Wait
        );
        ProcessResult revoke = Agent("devices", "revoke", clientId, "--state-dir", agentState);

        Assert.True(revoke.ExitCode == 1, Listing(revoke));
        Assert.Contains("paired-devices.json", revoke.Output + revoke.Error, StringComparison.Ordinal);
        listen.WaitForLine(
            l => l.StartsWith("connection ", StringComparison.Ordinal) && l.Contains(" end revoked", StringComparison.Ordinal),
            Wait
        );
        Assert.True(connect.Wait(Wait).ExitCode == 8);
        ProcessResult again = Cli("connect", $"127.0.0.1:{port}", "--frames", "3", "--host", agentId, "--state-dir", clientState);
        Assert.True(again.ExitCode == 8, Listing(again));
    }

    // ---- A36 and A14 -------------------------------------------------------------------------------------------

    [Fact]
    public void a36_two_concurrent_pairs_leave_both_hosts_listed_and_a_removed_host_is_refused_by_connect()
    {
        string clientState = Fresh("client");
        string state1 = Fresh("host");
        string state2 = Fresh("host");
        using RunningProcess listen1 = Pairing.StartListen(state1, [], out int port1, out string id1);
        using RunningProcess listen2 = Pairing.StartListen(state2, [], out int port2, out string id2);
        using ChildProcess agent1 = ChildProcess.Start("doment-agent", ["pair", "--yes", "--state-dir", state1]);
        using ChildProcess agent2 = ChildProcess.Start("doment-agent", ["pair", "--yes", "--state-dir", state2]);
        agent1.WaitForOutput("waiting for a device", Wait);
        agent2.WaitForOutput("waiting for a device", Wait);
        using ChildProcess client1 = ChildProcess.Start(
            "doment",
            ["pair", $"127.0.0.1:{port1}", "--yes", "--state-dir", clientState]
        );
        using ChildProcess client2 = ChildProcess.Start(
            "doment",
            ["pair", $"127.0.0.1:{port2}", "--yes", "--state-dir", clientState]
        );

        ProcessResult c1 = client1.Wait(Generous);
        ProcessResult c2 = client2.Wait(Generous);
        agent1.Wait(Generous);
        agent2.Wait(Generous);

        Assert.True(c1.ExitCode == 0, Listing(c1));
        Assert.True(c2.ExitCode == 0, Listing(c2));
        ProcessResult hosts = Cli("hosts", "--state-dir", clientState);
        Assert.Equal(0, hosts.ExitCode);
        string[] lines = hosts.Output.TrimEnd('\n').Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.Matches(
            $"^{id1} 127\\.0\\.0\\.1:{port1} paired {Timestamp} studio$",
            lines.Single(l => l.StartsWith(id1, StringComparison.Ordinal))
        );
        Assert.Matches(
            $"^{id2} 127\\.0\\.0\\.1:{port2} paired {Timestamp} studio$",
            lines.Single(l => l.StartsWith(id2, StringComparison.Ordinal))
        );

        ProcessResult removed = Cli("hosts", "remove", id1, "--state-dir", clientState);
        Assert.True(removed.ExitCode == 0, Listing(removed));
        Assert.Matches($"^removed {id1} studio\n$", removed.Output);
        ProcessResult refused = Cli("connect", $"127.0.0.1:{port1}", "--frames", "3", "--state-dir", clientState);
        Assert.True(refused.ExitCode == 7, Listing(refused));
        Assert.Contains($"127.0.0.1:{port1}", refused.Error, StringComparison.Ordinal);
        Assert.Contains(id1, refused.Error, StringComparison.Ordinal);
        ProcessResult kept = Cli("connect", $"127.0.0.1:{port2}", "--frames", "3", "--state-dir", clientState);
        Assert.True(kept.ExitCode == 0, Listing(kept));
        Assert.Equal(4, Cli("hosts", "remove", "AAAA-AAAA-AAAA-AAAA", "--state-dir", clientState).ExitCode);
    }

    [Fact]
    public void a14_connect_exits_7_naming_the_destination_and_key_for_an_unpinned_host_and_pinning_the_second_host_succeeds()
    {
        string clientState = Fresh("client");
        string state1 = Fresh("host");
        string state2 = Fresh("host");
        int shared;
        string id1;
        string id2;
        using (RunningProcess first = Pairing.StartListen(state1, [], out shared, out id1))
        {
            Pairing pairing = PairWith(state1, clientState, shared);
            Assert.Equal(0, pairing.Client.ExitCode);
            ProcessResult unlisted = Cli(
                "connect",
                $"127.0.0.1:{shared}",
                "--frames",
                "3",
                "--state-dir",
                clientState,
                "--host",
                "AAAA-AAAA-AAAA-AAAA"
            );
            Assert.True(unlisted.ExitCode == 7, Listing(unlisted));
            Assert.Contains($"127.0.0.1:{shared}", unlisted.Error, StringComparison.Ordinal);
            Assert.Contains(id1, unlisted.Error, StringComparison.Ordinal);
        }

        using (RunningProcess second = Pairing.StartListen(state2, [], out int port2, out id2))
        {
            Assert.Equal(0, PairWith(state2, clientState, port2).Client.ExitCode);
        }

        // The second host now answers on the address the first host was paired at.
        using RunningProcess impostor = RunningProcess.Start(
            "doment-agent",
            [
                "listen",
                "--port",
                shared.ToString(CultureInfo.InvariantCulture),
                "--bind",
                "127.0.0.1",
                "--name",
                "studio",
                "--state-dir",
                state2,
            ]
        );
        impostor.WaitForLine(l => l.StartsWith("listening ", StringComparison.Ordinal), Wait);
        ProcessResult wrong = Cli("connect", $"127.0.0.1:{shared}", "--frames", "3", "--state-dir", clientState);
        Assert.True(wrong.ExitCode == 7, Listing(wrong));
        Assert.Contains($"127.0.0.1:{shared}", wrong.Error, StringComparison.Ordinal);
        Assert.Contains(id2, wrong.Error, StringComparison.Ordinal);
        ProcessResult right = Cli("connect", $"127.0.0.1:{shared}", "--frames", "3", "--state-dir", clientState, "--host", id2);
        Assert.True(right.ExitCode == 0, Listing(right));
    }

    private static Pairing PairWith(string agentState, string clientState, int port)
    {
        using ChildProcess agent = ChildProcess.Start("doment-agent", ["pair", "--yes", "--state-dir", agentState]);
        agent.WaitForOutput("waiting for a device", Wait);
        ProcessResult client = Cli("pair", $"127.0.0.1:{port}", "--yes", "--state-dir", clientState);
        ProcessResult agentResult = agent.Wait(Generous);
        return new Pairing(agentResult, client, "", port);
    }

    // ---- A37 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a37_a_state_directory_whose_control_socket_path_exceeds_107_bytes_stops_listen_with_exit_3()
    {
        string state = _root;
        while (Path.Combine(state, "control.sock").Length < 108)
        {
            state = Path.Combine(state, new string('d', 40));
        }

        Directory.CreateDirectory(state, Mode0700);
        string control = Path.Combine(state, "control.sock");
        Assert.True(Encoding.UTF8.GetByteCount(control) > 107);

        ProcessResult result = Agent("listen", "--port", "0", "--bind", "127.0.0.1", "--state-dir", state);

        Assert.True(result.ExitCode == 3, Listing(result));
        Assert.Contains($"control socket path {control} is longer than 107 bytes", result.Error, StringComparison.Ordinal);
    }

    // ---- A41 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a41_with_no_host_hello_connect_exits_4_after_25_client_hellos_with_no_common_suite_on_standard_error()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        int hellos = 0;
        using var stop = new CancellationTokenSource();
        var responder = new Thread(() =>
        {
            var from = new IPEndPoint(IPAddress.Any, 0);
            server.Client.ReceiveTimeout = 200;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    byte[] datagram = server.Receive(ref from);
                    if (datagram is [0x44, 0x4D, 1, 20, ..])
                    {
                        Interlocked.Increment(ref hellos);
                        server.Send([0x44, 0x4D, 1, 25, 1], 5, from);
                    }
                }
                catch (SocketException) { }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        })
        {
            IsBackground = true,
        };
        responder.Start();

        ProcessResult result = Cli("connect", $"127.0.0.1:{port}", "--frames", "1", "--state-dir", Fresh("client"));

        stop.Cancel();
        responder.Join(Wait);
        Assert.True(result.ExitCode == 4, Listing(result));
        Assert.Contains("no common suite", result.Error, StringComparison.Ordinal);
        Assert.Equal(25, Volatile.Read(ref hellos));
    }

    // ---- A42 ---------------------------------------------------------------------------------------------------

    [Fact]
    public void a42_pair_exits_4_when_nothing_answers_and_5_when_no_window_is_open_or_another_pairing_is_bound()
    {
        using (var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            int port = ((IPEndPoint)silent.Client.LocalEndPoint!).Port;
            var watch = Stopwatch.StartNew();

            ProcessResult none = Cli("pair", $"127.0.0.1:{port}", "--state-dir", Fresh("client"));

            Assert.True(none.ExitCode == 4, Listing(none));
            Assert.InRange(watch.Elapsed.TotalSeconds, 4.8, 12);
        }

        string state = Fresh("agent");
        using RunningProcess listen = Pairing.StartListen(state, [], out int hostPort, out _);
        ProcessResult noWindow = Cli("pair", $"127.0.0.1:{hostPort}", "--state-dir", Fresh("client"));
        Assert.True(noWindow.ExitCode == 5, Listing(noWindow));

        using Held window = Held.Start("doment-agent", "pair", "--state-dir", state);
        window.WaitForOutput("waiting for a device", Wait);
        using Held first = Held.Start("doment", "pair", $"127.0.0.1:{hostPort}", "--state-dir", Fresh("client"));
        first.WaitForOutput("code:", Wait);
        ProcessResult busy = Cli("pair", $"127.0.0.1:{hostPort}", "--state-dir", Fresh("client"));
        Assert.True(busy.ExitCode == 5, Listing(busy));
    }
}
