using System.Runtime.Versioning;
using System.Security.Cryptography;
using Doment.Core.Seams;
using Doment.Core.Security;

namespace Doment.Core.Tests;

[UnsupportedOSPlatform("windows")]
[Collection(TimedGroup.Name)]
public sealed class KeyFileStoreTests : DeviceKeyStoreContract, IDisposable
{
    private const UnixFileMode Mode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode Mode0700 = Mode0600 | UnixFileMode.UserExecute;

    private readonly string root = Directory.CreateTempSubdirectory("doment-keys-").FullName;

    public static TheoryData<string> Refusals => ["directory 0750", "file 0640", "file 0604", "not a key", "P-384 key"];

    private string StateDir => Path.Combine(root, "st");

    private string KeyPath => Path.Combine(StateDir, "device-key.pem");

    public void Dispose() => Directory.Delete(root, recursive: true);

    protected override IDeviceKeyStore CreateStore()
    {
        SkipOnWindows();
        return new KeyFileStore(StateDir);
    }

    protected override IEnumerable<IDeviceKeyStore> FailingStores()
    {
        SkipOnWindows();

        foreach (string refusal in Refusals.Select(row => (string)row.Data))
        {
            string directory = Path.Combine(root, refusal.Replace(' ', '-'));
            Assert.Equal(KeyStoreStatus.Ok, new KeyFileStore(directory).Open(out IDeviceKey? key).Status);
            key!.Dispose();
            Spoil(directory, refusal);
            yield return new KeyFileStore(directory);
        }

        string notADirectory = Path.Combine(root, "plain-file");
        File.WriteAllText(notADirectory, "");
        yield return new KeyFileStore(notADirectory);
    }

    [Fact]
    public void FirstRun()
    {
        SkipOnWindows();

        var created = new List<string>();

        KeyStoreResult first = new KeyFileStore(StateDir, created.Add).Open(out IDeviceKey? a);
        KeyStoreResult second = new KeyFileStore(StateDir, created.Add).Open(out IDeviceKey? b);

        using (a)
        using (b)
        {
            Assert.Equal(KeyStoreStatus.Ok, first.Status);
            Assert.Equal(KeyStoreStatus.Ok, second.Status);
            Assert.Equal(Mode0700, File.GetUnixFileMode(StateDir));
            Assert.Equal(Mode0600, File.GetUnixFileMode(KeyPath));
            Assert.Equal([StateDir], created);
            AssertOneKeyFileAndNoTemporary();
            Assert.Equal(a!.Id, b!.Id);
            Assert.Equal(a.PublicKey.ToArray(), b.PublicKey.ToArray());
        }
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public void RefusesExposedOrCorrupt(string refusal)
    {
        SkipOnWindows();

        Assert.Equal(KeyStoreStatus.Ok, new KeyFileStore(StateDir).Open(out IDeviceKey? original).Status);
        original!.Dispose();
        Spoil(StateDir, refusal);
        byte[] bytes = File.ReadAllBytes(KeyPath);
        UnixFileMode mode = File.GetUnixFileMode(KeyPath);
        UnixFileMode directoryMode = File.GetUnixFileMode(StateDir);

        KeyStoreResult result = new KeyFileStore(StateDir).Open(out IDeviceKey? key);

        Assert.Null(key);
        if (refusal.StartsWith("directory", StringComparison.Ordinal))
        {
            Assert.Equal(KeyStoreStatus.Exposed, result.Status);
            Assert.Equal(StateDir, result.Path);
            Assert.Contains("0700", result.Detail, StringComparison.Ordinal);
        }
        else
        {
            KeyStoreStatus expected = refusal.StartsWith("file", StringComparison.Ordinal)
                ? KeyStoreStatus.Exposed
                : KeyStoreStatus.Corrupt;
            Assert.Equal(expected, result.Status);
            Assert.Equal(KeyPath, result.Path);
            Assert.Contains("deleting the file creates a new identity", result.Detail, StringComparison.Ordinal);
        }

        Assert.Equal(bytes, File.ReadAllBytes(KeyPath));
        Assert.Equal(mode, File.GetUnixFileMode(KeyPath));
        Assert.Equal(directoryMode, File.GetUnixFileMode(StateDir));
        AssertOneKeyFileAndNoTemporary();
    }

    [Fact]
    public void ConcurrentFirstRunsAgree()
    {
        SkipOnWindows();

        const int Threads = 8;
        var results = new KeyStoreResult[Threads];
        var keys = new IDeviceKey?[Threads];
        using var barrier = new Barrier(Threads);
        Thread[] threads =
        [
            .. Enumerable
                .Range(0, Threads)
                .Select(i => new Thread(() =>
                {
                    var store = new KeyFileStore(StateDir);
                    barrier.SignalAndWait();
                    results[i] = store.Open(out keys[i]);
                })),
        ];

        foreach (Thread thread in threads)
        {
            thread.Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        try
        {
            Assert.All(results, r => Assert.Equal(KeyStoreStatus.Ok, r.Status));
            Assert.Single(keys.Select(k => k!.Id).Distinct());
            AssertOneKeyFileAndNoTemporary();
        }
        finally
        {
            foreach (IDeviceKey? key in keys)
            {
                key?.Dispose();
            }
        }
    }

    private void AssertOneKeyFileAndNoTemporary()
    {
        Assert.Single(Directory.GetFiles(StateDir, "device-key.pem"));
        Assert.Empty(Directory.GetFiles(StateDir, "*.tmp"));
    }

    private static void SkipOnWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("the key file store needs Unix file modes");
        }
    }

    private static void Spoil(string directory, string refusal)
    {
        string path = Path.Combine(directory, "device-key.pem");
        switch (refusal)
        {
            case "directory 0750":
                File.SetUnixFileMode(directory, Mode0700 | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
                break;
            case "file 0640":
                File.SetUnixFileMode(path, Mode0600 | UnixFileMode.GroupRead);
                break;
            case "file 0604":
                File.SetUnixFileMode(path, Mode0600 | UnixFileMode.OtherRead);
                break;
            case "not a key":
                File.WriteAllText(path, "not a key");
                break;
            case "P-384 key":
                using (var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384))
                {
                    File.WriteAllText(path, p384.ExportPkcs8PrivateKeyPem());
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(refusal), refusal, null);
        }
    }
}
