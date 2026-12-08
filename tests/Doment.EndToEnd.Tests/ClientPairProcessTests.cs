using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Doment.Core.Security;

namespace Doment.EndToEnd.Tests;

public enum ClientPairExit
{
    NotAccepting,
    AnsweredNo,
    NameWithControl,
    RemoveUnknown,
}

[Collection(EndToEndGroup.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class ClientPairProcessTests : IDisposable
{
    internal const string Usage =
        "usage: doment [--version | --help] | connect <ipv4>:<port> (--frames <n> | --duration <s>) [--fps <n>] [--size <w>x<h>] [--timeout <s>] [--refresh <hz>] [--deadline-ms <n>] [--decode-ms <n>] [--transport auto|udp|tcp] [--bitrate <kbps>] [--max-bitrate <kbps>] [--fixed-bitrate <kbps>] [--report <path> [--report-frames]] [--host <id>] [--state-dir <dir>]\n"
        + "       | pair <ipv4>:<port> [--name <text>] [--yes] [--state-dir <dir>] | hosts [remove <id>] [--state-dir <dir>]\n";
    private const UnixFileMode Mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode Mode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);

    private readonly string _root = Directory.CreateTempSubdirectory("doment-pair-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void PairsAndLists()
    {
        string state = Path.Combine(_root, "client");
        using var host = new RawPairingHost(Path.Combine(_root, "host"), accepting: true);
        string address = $"127.0.0.1:{host.Port}";

        ProcessResult paired = Doment(["pair", address, "--yes", "--name", "laptop", "--state-dir", state]);

        Assert.True(paired.ExitCode == 0, $"exit {paired.ExitCode}: {paired.Error}");
        Assert.Equal(
            $"host {host.Id.Display} {host.Name}\ncode: {PairingCode.Format(host.Code!.Value)}\naccept? [y/N] \npaired {host.Id.Display} {host.Name}\n",
            paired.Output
        );
        Assert.Equal(Mode0700, File.GetUnixFileMode(state));
        Assert.Equal(Mode0600, File.GetUnixFileMode(Path.Combine(state, "device-key.pem")));
        Assert.Equal("laptop", host.Client!.Name);
        DeviceId first = host.Client.Id;

        ProcessResult again = Doment(["pair", address, "--yes", "--state-dir", state]);

        Assert.True(again.ExitCode == 0, $"exit {again.ExitCode}: {again.Error}");
        Assert.Equal(first, host.Client!.Id);

        ProcessResult hosts = Doment(["hosts", "--state-dir", state]);

        Assert.Equal(0, hosts.ExitCode);
        Assert.Matches(
            $"^{Regex.Escape(host.Id.Display)} {Regex.Escape(address)} paired \\d{{4}}-\\d\\d-\\d\\dT\\d\\d:\\d\\d:\\d\\dZ {Regex.Escape(host.Name)}\n$",
            hosts.Output
        );

        ProcessResult removed = Doment(["hosts", "remove", host.Id.Display, "--state-dir", state]);

        Assert.Equal(0, removed.ExitCode);
        Assert.Equal($"removed {host.Id.Display} {host.Name}\n", removed.Output);
        Assert.Equal(string.Empty, Doment(["hosts", "--state-dir", state]).Output);
    }

    [Theory]
    [InlineData(ClientPairExit.NotAccepting)]
    [InlineData(ClientPairExit.AnsweredNo)]
    [InlineData(ClientPairExit.NameWithControl)]
    [InlineData(ClientPairExit.RemoveUnknown)]
    public void Exits(ClientPairExit row)
    {
        string state = Path.Combine(_root, "client");
        using var host = new RawPairingHost(Path.Combine(_root, "host"), accepting: row != ClientPairExit.NotAccepting);
        string address = $"127.0.0.1:{host.Port}";

        ProcessResult result = row switch
        {
            ClientPairExit.NotAccepting => Doment(["pair", address, "--yes", "--state-dir", state]),
            ClientPairExit.AnsweredNo => Doment(["pair", address, "--state-dir", state], standardInput: "n\n"),
            ClientPairExit.NameWithControl => Doment(["pair", address, "--yes", "--name", "lap\u0001top", "--state-dir", state]),
            ClientPairExit.RemoveUnknown => Doment(["hosts", "remove", "AAAA-AAAA-AAAA-AAAA", "--state-dir", state]),
            _ => throw new ArgumentOutOfRangeException(nameof(row)),
        };

        switch (row)
        {
            case ClientPairExit.NotAccepting:
                Assert.True(result.ExitCode == 5, $"exit {result.ExitCode}: {result.Error}");
                break;

            case ClientPairExit.AnsweredNo:
                Assert.True(result.ExitCode == 3, $"exit {result.ExitCode}: {result.Error}");
                Assert.Contains("accept? [y/N] ", result.Output, StringComparison.Ordinal);
                Assert.Equal(string.Empty, Doment(["hosts", "--state-dir", state]).Output);
                break;

            case ClientPairExit.NameWithControl:
                Assert.Equal(2, result.ExitCode);
                Assert.Equal(Usage, result.Error);
                Assert.Null(host.Code);
                break;

            case ClientPairExit.RemoveUnknown:
                Assert.True(result.ExitCode == 4, $"exit {result.ExitCode}: {result.Error}");
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(row));
        }
    }

    [Fact]
    public async Task ConcurrentPairsKeepBothHosts()
    {
        string state = Path.Combine(_root, "client");
        using var first = new RawPairingHost(Path.Combine(_root, "host1"), accepting: true);
        using var second = new RawPairingHost(Path.Combine(_root, "host2"), accepting: true);

        ProcessResult[] runs = await Task.WhenAll(
            Task.Run(() => Doment(["pair", $"127.0.0.1:{first.Port}", "--yes", "--state-dir", state])),
            Task.Run(() => Doment(["pair", $"127.0.0.1:{second.Port}", "--yes", "--state-dir", state]))
        );

        Assert.All(runs, r => Assert.True(r.ExitCode == 0, $"exit {r.ExitCode}: {r.Error}"));
        string hosts = Doment(["hosts", "--state-dir", state]).Output;
        Assert.Contains($"{first.Id.Display} 127.0.0.1:{first.Port} ", hosts, StringComparison.Ordinal);
        Assert.Contains($"{second.Id.Display} 127.0.0.1:{second.Port} ", hosts, StringComparison.Ordinal);
    }

    [Fact]
    public void InterruptAtThePromptFails()
    {
        string state = Path.Combine(_root, "client");
        using var host = new RawPairingHost(Path.Combine(_root, "host"), accepting: true);
        using RunningProcess client = RunningProcess.Start(
            "doment",
            ["pair", $"127.0.0.1:{host.Port}", "--state-dir", state],
            holdInput: true
        );
        Assert.True(
            SpinWait.SpinUntil(() => client.Output().Contains("\ncode: ", StringComparison.Ordinal), Generous),
            client.Output()
        );
        Thread.Sleep(300);

        client.Signal("INT");

        Assert.Equal(6, client.WaitForExit(TimeSpan.FromSeconds(10)));
        Assert.Contains("pairing failed", client.ErrorLines());
        Assert.Equal(string.Empty, Doment(["hosts", "--state-dir", state]).Output);
    }

    [Fact]
    public void ListWriteFails()
    {
        string state = Path.Combine(_root, "client");
        string list = Path.Combine(state, "paired-hosts.json");
        using var host = new RawPairingHost(Path.Combine(_root, "host"), accepting: true);
        host.BeforeDone = () => Directory.CreateDirectory(list);

        ProcessResult result = Doment(["pair", $"127.0.0.1:{host.Port}", "--yes", "--state-dir", state]);

        Assert.True(result.ExitCode == 6, $"exit {result.ExitCode}: {result.Error}");
        Assert.Contains(list + ": ", result.Error, StringComparison.Ordinal);
        Assert.Contains("the host may list this device", result.Error, StringComparison.Ordinal);
        Assert.Contains("pairing again replaces the entry", result.Error, StringComparison.Ordinal);
    }

    // Runs doment from the simulation build with its own standard input (empty unless given) and, optionally,
    // environment variables added to the test process's.
    internal static ProcessResult Doment(
        IEnumerable<string> arguments,
        string standardInput = "",
        IReadOnlyDictionary<string, string>? environment = null
    )
    {
        var start = new ProcessStartInfo("doment")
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

        foreach ((string name, string value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }

        using Process process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(standardInput);
        process.StandardInput.Close();
        if (!process.WaitForExit(Generous))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new TimeoutException($"doment {string.Join(' ', arguments)} did not exit within {Generous}");
        }

        return new ProcessResult(process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }
}
