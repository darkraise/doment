using System.Runtime.Versioning;
using Doment.Core.Seams;
using Doment.Core.Security;

namespace Doment.Core.Tests;

[UnsupportedOSPlatform("windows")]
public sealed class PairedListFileTests : IDisposable
{
    private const string AgentList = "paired-devices.json";
    private const string ClientList = "paired-hosts.json";
    private const string AgentLock = "agent.lock";
    private const string ClientLock = "client.lock";
    private const string UnpairsEveryDevice = "removing the file un-pairs every device";

    private static readonly DateTimeOffset PairedAt = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    private readonly string root = Directory.CreateTempSubdirectory("doment-paired-").FullName;

    public static TheoryData<string> BadFiles =>
        [
            "does not parse",
            "id not hash",
            "repeated id",
            "not valid text",
            "schema 2",
            "key not on the curve",
            "pairedAt not a time",
            "mode 0640",
        ];

    private string StateDir => Path.Combine(root, "st");

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void UnsyncedChanges()
    {
        SkipOnWindows();
        string path = Path.Combine(StateDir, AgentList);
        PairedListFile list = OpenOk(AgentList, AgentLock, _ => "fsync failed EIO");
        PairedEntry laptop = Entry("laptop", null);

        KeyStoreResult put = list.Put(laptop);

        Assert.Equal(new KeyStoreResult(KeyStoreStatus.Ok, path, "fsync failed EIO"), put);
        AssertEntries([laptop], list.Entries);
        AssertEntries([laptop], OpenOk(AgentList, AgentLock, null).Entries);

        KeyStoreResult removed = list.Remove(laptop.Id);

        Assert.Equal(new KeyStoreResult(KeyStoreStatus.Failed, path, "fsync failed EIO"), removed);
        Assert.Empty(list.Entries);
        Assert.Empty(OpenOk(AgentList, AgentLock, null).Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThrowingSyncIsNotDurable(bool ioFailure)
    {
        SkipOnWindows();
        string path = Path.Combine(StateDir, AgentList);
        PairedListFile list = OpenOk(
            AgentList,
            AgentLock,
            _ => throw (ioFailure ? new IOException("scripted") : new InvalidOperationException("scripted"))
        );
        PairedEntry laptop = Entry("laptop", null);

        Assert.Equal(new KeyStoreResult(KeyStoreStatus.Ok, path, "scripted"), list.Put(laptop));
        AssertEntries([laptop], list.Entries);
        AssertEntries([laptop], OpenOk(AgentList, AgentLock, null).Entries);

        Assert.Equal(new KeyStoreResult(KeyStoreStatus.Failed, path, "scripted"), list.Remove(laptop.Id));
        Assert.Empty(list.Entries);
        Assert.Empty(OpenOk(AgentList, AgentLock, null).Entries);
    }

    [Fact]
    public void PutRefusesAnEntryOpenWouldRefuse()
    {
        SkipOnWindows();

        PairedListFile list = OpenOk(AgentList, AgentLock, null);
        PairedEntry laptop = Entry("laptop", null);
        PairedEntry phone = Entry("phone", null);

        Assert.Throws<ArgumentException>(() => list.Put(phone with { Id = laptop.Id }));
        Assert.Throws<ArgumentException>(() => list.Put(laptop with { Name = "bad\u0007" }));
        Assert.Empty(list.Entries);
    }

    [Fact]
    public void RoundTrips()
    {
        SkipOnWindows();

        var renamed = new List<string>();
        PairedListFile agent = OpenOk(
            AgentList,
            AgentLock,
            d =>
            {
                renamed.Add(d);
                return null;
            }
        );
        Assert.Empty(agent.Entries);

        PairedEntry laptop = Entry("laptop", null);
        PairedEntry phone = Entry("phone", null);
        Assert.Equal(KeyStoreStatus.Ok, agent.Put(laptop).Status);
        Assert.Equal(KeyStoreStatus.Ok, agent.Put(phone).Status);
        Assert.Equal([StateDir, StateDir], renamed);

        string path = Path.Combine(StateDir, AgentList);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        string json = File.ReadAllText(path);
        Assert.StartsWith("{\"schema\":\"doment-paired/1\",\"devices\":[", json, StringComparison.Ordinal);
        Assert.Contains($"\"id\":\"{laptop.Id.Full}\"", json, StringComparison.Ordinal);
        Assert.Contains($"\"publicKey\":\"{Convert.ToBase64String(laptop.PublicKey)}\"", json, StringComparison.Ordinal);
        Assert.Contains("\"pairedAt\":\"2026-12-03T10:00:00Z\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("address", json, StringComparison.Ordinal);

        PairedListFile reopened = OpenOk(AgentList, AgentLock, null);
        AssertEntries([laptop, phone], reopened.Entries);

        PairedEntry renamedLaptop = laptop with { Name = "work laptop", PairedAt = PairedAt.AddDays(1) };
        Assert.Equal(KeyStoreStatus.Ok, agent.Put(renamedLaptop).Status);
        AssertEntries([renamedLaptop, phone], OpenOk(AgentList, AgentLock, null).Entries);

        Assert.Equal(KeyStoreStatus.Ok, agent.Remove(laptop.Id).Status);
        AssertEntries([phone], agent.Entries);
        AssertEntries([phone], OpenOk(AgentList, AgentLock, null).Entries);
        Assert.Equal(4, renamed.Count);

        PairedListFile client = OpenOk(ClientList, ClientLock, null);
        PairedEntry host = Entry("desk", "192.168.1.20:47990");
        Assert.Equal(KeyStoreStatus.Ok, client.Put(host).Status);
        Assert.Contains(
            "\"address\":\"192.168.1.20:47990\"",
            File.ReadAllText(Path.Combine(StateDir, ClientList)),
            StringComparison.Ordinal
        );
        AssertEntries([host], OpenOk(ClientList, ClientLock, null).Entries);
    }

    [Theory]
    [MemberData(nameof(BadFiles))]
    public void RefusesBadFiles(string bad)
    {
        SkipOnWindows();

        Directory.CreateDirectory(StateDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        PairedEntry good = Entry("laptop", null);
        PairedEntry other = Entry("phone", null);
        string json = bad switch
        {
            "does not parse" => "{\"schema\":\"doment-paired/1\",\"devices\":[{\"id\":",
            "id not hash" => ListJson(EntryJson(good), EntryJson(other with { Id = good.Id })),
            "repeated id" => ListJson(EntryJson(good), EntryJson(other), EntryJson(good)),
            "not valid text" => ListJson(EntryJson(good), EntryJson(other with { Name = "\\ud800" })),
            "schema 2" => ListJson(EntryJson(good)).Replace("doment-paired/1", "doment-paired/2", StringComparison.Ordinal),
            "key not on the curve" => ListJson(EntryJson(good), EntryJson(other with { PublicKey = new byte[65] })),
            "pairedAt not a time" => ListJson(EntryJson(good))
                .Replace("2026-12-03T10:00:00Z", "yesterday", StringComparison.Ordinal),
            _ => ListJson(EntryJson(good)),
        };
        string path = Path.Combine(StateDir, AgentList);
        File.WriteAllText(path, json);
        File.SetUnixFileMode(
            path,
            bad == "mode 0640"
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead
                : UnixFileMode.UserRead | UnixFileMode.UserWrite
        );
        byte[] before = File.ReadAllBytes(path);

        KeyStoreResult result = PairedListFile.Open(StateDir, AgentList, AgentLock, null, out PairedListFile? list);

        Assert.Null(list);
        Assert.Equal(bad == "mode 0640" ? KeyStoreStatus.Exposed : KeyStoreStatus.Corrupt, result.Status);
        Assert.Equal(path, result.Path);
        Assert.Contains(UnpairsEveryDevice, result.Detail, StringComparison.Ordinal);
        if (bad is "id not hash")
        {
            Assert.Contains("entry 2", result.Detail, StringComparison.Ordinal);
        }
        else if (bad is "repeated id")
        {
            Assert.Contains("entry 3", result.Detail, StringComparison.Ordinal);
            Assert.Contains(good.Id.Full, result.Detail, StringComparison.Ordinal);
        }
        else if (bad is "schema 2")
        {
            Assert.Contains("the schema is not doment-paired/1", result.Detail, StringComparison.Ordinal);
        }
        else if (bad is "key not on the curve")
        {
            Assert.Contains("entry 2", result.Detail, StringComparison.Ordinal);
            Assert.Contains("does not hold a P-256 public key", result.Detail, StringComparison.Ordinal);
        }
        else if (bad is "pairedAt not a time")
        {
            Assert.Contains("has a pairedAt that is not", result.Detail, StringComparison.Ordinal);
        }

        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void FailedWriteKeepsEntries()
    {
        SkipOnWindows();

        PairedListFile list = OpenOk(AgentList, AgentLock, null);
        PairedEntry first = Entry("laptop", null);
        Assert.Equal(KeyStoreStatus.Ok, list.Put(first).Status);
        string path = Path.Combine(StateDir, AgentList);
        File.Delete(path);
        Directory.CreateDirectory(path);

        KeyStoreResult result = list.Put(Entry("phone", null));

        Assert.Equal(KeyStoreStatus.Failed, result.Status);
        Assert.Equal(path, result.Path);
        Assert.False(string.IsNullOrEmpty(result.Detail));
        AssertEntries([first], list.Entries);
        Assert.False(File.Exists(path + ".tmp"));

        // A directory does not read as an empty list, from which a removal would write nothing and succeed.
        KeyStoreResult removed = list.Remove(first.Id);

        Assert.Equal(KeyStoreStatus.Failed, removed.Status);
        Assert.Equal(path, removed.Path);
        AssertEntries([first], list.Entries);
    }

    [Fact]
    public void ConcurrentWritersKeepBothEntries()
    {
        SkipOnWindows();

        PairedListFile a = OpenOk(AgentList, AgentLock, null);
        PairedListFile b = OpenOk(AgentList, AgentLock, null);
        PairedEntry[] forA = [.. Enumerable.Range(0, 50).Select(i => Entry($"a{i}", null))];
        PairedEntry[] forB = [.. Enumerable.Range(0, 50).Select(i => Entry($"b{i}", null))];

        var failures = new List<KeyStoreResult>();
        void Write(PairedListFile list, PairedEntry[] entries)
        {
            foreach (PairedEntry entry in entries)
            {
                KeyStoreResult result = list.Put(entry);
                if (result.Status != KeyStoreStatus.Ok)
                {
                    lock (failures)
                    {
                        failures.Add(result);
                    }
                }
            }
        }

        var threadA = new Thread(() => Write(a, forA));
        var threadB = new Thread(() => Write(b, forB));
        threadA.Start();
        threadB.Start();
        threadA.Join();
        threadB.Join();

        Assert.Empty(failures);
        HashSet<DeviceId> stored = [.. OpenOk(AgentList, AgentLock, null).Entries.Select(e => e.Id)];
        Assert.Equal(100, stored.Count);
        HashSet<DeviceId> written = [.. forA.Concat(forB).Select(e => e.Id)];
        Assert.Superset(written, stored);
    }

    [Fact]
    public void CallerHeldLock()
    {
        SkipOnWindows();

        Directory.CreateDirectory(StateDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        PairedEntry entry = Entry("laptop", null);
        using (FileStream? held = StateDirectory.Lock(StateDir, AgentLock, TimeSpan.FromSeconds(2)))
        {
            Assert.NotNull(held);
            PairedListFile list = OpenOk(AgentList, null, null);
            Assert.Equal(KeyStoreStatus.Ok, list.Put(entry).Status);
        }

        AssertEntries([entry], OpenOk(AgentList, AgentLock, null).Entries);
    }

    private PairedListFile OpenOk(string fileName, string? lockName, Func<string, string?>? renamed)
    {
        KeyStoreResult result = PairedListFile.Open(StateDir, fileName, lockName, renamed, out PairedListFile? list);
        Assert.Equal(KeyStoreStatus.Ok, result.Status);
        return Assert.IsType<PairedListFile>(list);
    }

    private static PairedEntry Entry(string name, string? address)
    {
        using var key = EcdsaDeviceKey.Generate();
        return new(key.Id, name, key.PublicKey.ToArray(), PairedAt, address);
    }

    private static string EntryJson(PairedEntry e) =>
        $"{{\"id\":\"{e.Id.Full}\",\"name\":\"{e.Name}\",\"publicKey\":\"{Convert.ToBase64String(e.PublicKey)}\",\"pairedAt\":\"2026-12-03T10:00:00Z\"}}";

    private static string ListJson(params string[] entries) =>
        $"{{\"schema\":\"doment-paired/1\",\"devices\":[{string.Join(',', entries)}]}}";

    private static void AssertEntries(PairedEntry[] expected, IReadOnlyList<PairedEntry> actual)
    {
        Assert.Equal(expected.Length, actual.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].Id, actual[i].Id);
            Assert.Equal(expected[i].Name, actual[i].Name);
            Assert.Equal(expected[i].PublicKey, actual[i].PublicKey);
            Assert.Equal(expected[i].PairedAt, actual[i].PairedAt);
            Assert.Equal(expected[i].Address, actual[i].Address);
        }
    }

    private static void SkipOnWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("the paired list needs Unix file modes");
        }
    }
}
