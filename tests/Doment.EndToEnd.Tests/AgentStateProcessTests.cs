using System.Globalization;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Doment.Core.Seams;
using Doment.Core.Security;

namespace Doment.EndToEnd.Tests;

public enum AgentStateError
{
    DirectoryMode,
    KeyMode,
    KeyNotPem,
    ListNotParsing,
    ListMode,
    ControlPathTooLong,
    DirectoryInUse,
}

[Collection(EndToEndGroup.Name)]
[UnsupportedOSPlatform("windows")]
public sealed partial class AgentStateProcessTests(SimulationBuild build) : IDisposable
{
    private const UnixFileMode Mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode Mode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode Mode0640 = Mode0600 | UnixFileMode.GroupRead;
    private const UnixFileMode Mode0750 = Mode0700 | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly string _root = Directory.CreateTempSubdirectory("doment-agent-state-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void FirstRunCreatesIdentity()
    {
        string state = Path.Combine(_root, "agent");

        string first = RunUntilListening(state, ["--name", "studio"]);

        Assert.Equal(Mode0700, File.GetUnixFileMode(state));
        Assert.Equal(Mode0600, File.GetUnixFileMode(Path.Combine(state, "device-key.pem")));
        Assert.EndsWith(" studio", first, StringComparison.Ordinal);

        string second = RunUntilListening(state, []);

        Assert.Equal(DisplayId(first), DisplayId(second));
    }

    [Fact]
    public void BadNameIsUsage()
    {
        ProcessResult result = SimulationBuild.Run(
            "doment-agent",
            ["listen", "--port", "0", "--name", "stu\u0001dio", "--state-dir", Path.Combine(_root, "agent")],
            Generous
        );

        Assert.Equal(2, result.ExitCode);
        Assert.StartsWith("usage: doment-agent ", result.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_root, "agent")), "a usage error created the state directory");
    }

    [Theory]
    [InlineData(AgentStateError.DirectoryMode)]
    [InlineData(AgentStateError.KeyMode)]
    [InlineData(AgentStateError.KeyNotPem)]
    [InlineData(AgentStateError.ListNotParsing)]
    [InlineData(AgentStateError.ListMode)]
    [InlineData(AgentStateError.ControlPathTooLong)]
    [InlineData(AgentStateError.DirectoryInUse)]
    public void StateErrors(AgentStateError row)
    {
        string state = row == AgentStateError.ControlPathTooLong ? LongDirectory() : Path.Combine(_root, "agent");
        string key = Path.Combine(state, "device-key.pem");
        string list = Path.Combine(state, "paired-devices.json");
        string expected = Arrange(row, state, key, list);
        using RunningProcess? holder = row == AgentStateError.DirectoryInUse ? StartListening(state, []) : null;
        string before = Snapshot(state);

        ProcessResult result = SimulationBuild.Run("doment-agent", ["listen", "--port", "0", "--state-dir", state], Generous);

        Assert.True(result.ExitCode == 3, $"exit {result.ExitCode}: {result.Error}");
        Assert.Contains(expected, result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("listening", result.Error, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(state));
    }

    // A host that used the relative path would get a new identity in every directory it is started from.
    [Fact]
    public void RelativeDataHomeIsReported()
    {
        string relative = "doment-relative-" + Path.GetFileName(_root);

        ProcessResult result = SimulationBuild.Run(
            "env",
            ["XDG_DATA_HOME=" + relative, "HOME=" + _root, "doment-agent", "devices"],
            Generous
        );

        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}: {result.Error}");
        Assert.Equal($"state directory: ignored XDG_DATA_HOME, which is not an absolute path: {relative}\n", result.Error);
        Assert.True(Directory.Exists(Path.Combine(_root, ".local", "share", "doment", "agent")), "no directory under HOME");
        Assert.False(Directory.Exists(relative), "the relative directory was made");
    }

    // pair and devices trust what listens on control.sock, so they refuse a directory where others could plant it.
    [Theory]
    [InlineData("pair")]
    [InlineData("devices")]
    public void ControlCommandsRefuseAnExposedDirectory(string command)
    {
        string state = Path.Combine(_root, "agent");
        using RunningProcess agent = StartListening(state, []);
        File.SetUnixFileMode(state, Mode0750);

        ProcessResult result = SimulationBuild.Run("doment-agent", [command, "--state-dir", state], Generous);

        Assert.True(result.ExitCode == 3, $"exit {result.ExitCode}: {result.Output} {result.Error}");
        Assert.Contains("group or other permissions", result.Error, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^device ([A-Z2-7]{4}-[A-Z2-7]{4}-[A-Z2-7]{4}-[A-Z2-7]{4}) .+$")]
    private static partial Regex DeviceLine();

    private static string DisplayId(string deviceLine)
    {
        Match match = DeviceLine().Match(deviceLine);
        Assert.True(match.Success, deviceLine);
        return match.Groups[1].Value;
    }

    // Sets up the row's state directory and returns the text standard error must contain.
    private string Arrange(AgentStateError row, string state, string key, string list)
    {
        switch (row)
        {
            case AgentStateError.DirectoryMode:
                Directory.CreateDirectory(state, Mode0750);
                File.SetUnixFileMode(state, Mode0750);
                return state + ": ";

            case AgentStateError.KeyMode:
                CreateKey(state);
                File.SetUnixFileMode(key, Mode0640);
                return key + ": ";

            case AgentStateError.KeyNotPem:
                Directory.CreateDirectory(state, Mode0700);
                File.WriteAllText(key, "x");
                File.SetUnixFileMode(key, Mode0600);
                return key + ": ";

            case AgentStateError.ListNotParsing:
                CreateKey(state);
                File.WriteAllText(list, "{");
                File.SetUnixFileMode(list, Mode0600);
                return list + ": ";

            case AgentStateError.ListMode:
                CreateKey(state);
                WriteList(state);
                File.SetUnixFileMode(list, Mode0640);
                return list + ": ";

            case AgentStateError.ControlPathTooLong:
                CreateKey(state);
                string control = Path.Combine(state, "control.sock");
                Assert.Equal(108, control.Length);
                return $"control socket path {control} is longer than 107 bytes";

            case AgentStateError.DirectoryInUse:
                return Path.Combine(state, "agent.lock") + ": ";

            default:
                throw new ArgumentOutOfRangeException(nameof(row));
        }
    }

    private static void CreateKey(string state)
    {
        KeyStoreResult created = new KeyFileStore(state).Open(out IDeviceKey? key);
        Assert.Equal(KeyStoreStatus.Ok, created.Status);
        key!.Dispose();
    }

    private void WriteList(string state)
    {
        Assert.Equal(KeyStoreStatus.Ok, new KeyFileStore(Path.Combine(_root, "peer")).Open(out IDeviceKey? peer).Status);
        using (peer)
        {
            KeyStoreResult opened = PairedListFile.Open(
                state,
                "paired-devices.json",
                "agent.lock",
                null,
                out PairedListFile? file
            );
            Assert.Equal(KeyStoreStatus.Ok, opened.Status);
            KeyStoreResult put = file!.Put(
                new PairedEntry(peer!.Id, "laptop", peer.PublicKey.ToArray(), DateTimeOffset.UtcNow, null)
            );
            Assert.Equal(KeyStoreStatus.Ok, put.Status);
        }
    }

    // A directory whose control.sock path is 108 bytes: one over sun_path's 107.
    private string LongDirectory()
    {
        int length = 108 - "/control.sock".Length;
        string padding = new('a', length - _root.Length - 1);
        return Path.Combine(_root, padding);
    }

    // Each regular file's name, mode and content, and the directory's mode; the lock files and the socket are left out.
    private static string Snapshot(string state)
    {
        if (!Directory.Exists(state))
        {
            return "absent";
        }

        IEnumerable<string> files = Directory
            .EnumerateFiles(state)
            .Where(f => Path.GetFileName(f) is not ("agent.lock" or "device-key.lock" or "control.sock"))
            .Order(StringComparer.Ordinal)
            .Select(f =>
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{Path.GetFileName(f)} {File.GetUnixFileMode(f)} {Convert.ToHexString(File.ReadAllBytes(f))}"
                )
            );
        return string.Join('\n', files.Prepend(File.GetUnixFileMode(state).ToString()));
    }

    private RunningProcess StartListening(string state, string[] extra)
    {
        Assert.NotNull(build.Directory);
        RunningProcess agent = RunningProcess.Start(
            "doment-agent",
            ["listen", "--port", "0", "--bind", "127.0.0.1", "--state-dir", state, .. extra]
        );
        try
        {
            agent.WaitForLine(l => l.StartsWith("listening ", StringComparison.Ordinal), Wait);
            return agent;
        }
        catch
        {
            agent.Dispose();
            throw;
        }
    }

    // Starts listen, checks the device line comes before the listening line and control.sock is 0600, stops it with
    // SIGTERM and returns the device line.
    private string RunUntilListening(string state, string[] extra)
    {
        using RunningProcess agent = StartListening(state, extra);
        List<string> lines = agent.ErrorLines();
        int device = lines.FindIndex(l => l.StartsWith("device ", StringComparison.Ordinal));
        int listening = lines.FindIndex(l => l.StartsWith("listening ", StringComparison.Ordinal));
        Assert.True(device >= 0 && device < listening, string.Join('\n', lines));
        Assert.Equal(Mode0600, File.GetUnixFileMode(Path.Combine(state, "control.sock")));

        agent.Signal("TERM");

        Assert.Equal(0, agent.WaitForExit(Wait));
        return lines[device];
    }
}
