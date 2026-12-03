using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Doment.Core.Seams;

namespace Doment.Core.Security;

[UnsupportedOSPlatform("windows")]
public sealed class KeyFileStore(string directory, Action<string>? directoryCreated = null) : IDeviceKeyStore
{
    private const string FileName = "device-key.pem";
    private const string LockName = "device-key.lock";
    private const int MaxFileBytes = 4096;
    private const int PemChars = 1024;
    private static readonly TimeSpan LockRetry = TimeSpan.FromSeconds(2);

    private const UnixFileMode FileMode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private const string NewIdentity =
        "deleting the file creates a new identity, after which every paired device must pair again";

    public KeyStoreResult Open(out IDeviceKey? key)
    {
        key = null;
        if (OperatingSystem.IsWindows())
        {
            return new(KeyStoreStatus.Unavailable, directory, "the key file store needs Unix file modes");
        }

        KeyStoreResult prepared = StateDirectory.Prepare(directory);
        if (prepared.Status != KeyStoreStatus.Ok)
        {
            return prepared;
        }

        string path = Path.Combine(directory, FileName);
        try
        {
            KeyStoreResult result = File.Exists(path) ? Load(path, out EcdsaDeviceKey? loaded) : CreateLocked(path, out loaded);
            key = loaded;
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(KeyStoreStatus.Failed, path, e.Message);
        }
    }

    private static KeyStoreResult Load(string path, out EcdsaDeviceKey? key)
    {
        key = null;
        if ((File.GetUnixFileMode(path) & StateDirectory.GroupOrOther) != 0)
        {
            return new(KeyStoreStatus.Exposed, path, $"the key file has group or other permissions; {NewIdentity}");
        }

        byte[] bytes = [];
        char[] chars = [];
        try
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length > MaxFileBytes)
                {
                    return Corrupt(path);
                }

                bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
            }

            if (!Ascii.IsValid(bytes))
            {
                return Corrupt(path);
            }

            chars = new char[bytes.Length];
            Encoding.ASCII.GetChars(bytes, chars);
            return EcdsaDeviceKey.FromPem(chars, out key) == KeyStoreStatus.Ok
                ? new(KeyStoreStatus.Ok, null, null)
                : Corrupt(path);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(chars.AsSpan()));
        }
    }

    // File.Move without overwrite checks for the destination and then renames in two system calls,
    // so concurrent first runs would each replace the previous winner's key without this lock.
    private KeyStoreResult CreateLocked(string path, out EcdsaDeviceKey? key)
    {
        key = null;
        using FileStream? held = StateDirectory.Lock(directory, LockName, LockRetry);
        if (held is null)
        {
            return new(KeyStoreStatus.Failed, Path.Combine(directory, LockName), "another process is creating the device key");
        }

        return File.Exists(path) ? Load(path, out key) : Create(path, out key);
    }

    private KeyStoreResult Create(string path, out EcdsaDeviceKey? key)
    {
        key = null;
        string temporary = $"{path}.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))}.tmp";
        var generated = EcdsaDeviceKey.Generate();
        var chars = new char[PemChars];
        byte[] bytes = [];
        bool moved = false;
        try
        {
            if (!generated.TryWritePem(chars, out int written))
            {
                return new(KeyStoreStatus.Failed, path, "the key could not be written as PEM");
            }

            bytes = new byte[written];
            Encoding.ASCII.GetBytes(chars.AsSpan(0, written), bytes);
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = FileMode0600,
            };
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(temporary, path, overwrite: false);
                moved = true;
            }
            catch (IOException) when (File.Exists(path))
            {
                return Load(path, out key);
            }

            directoryCreated?.Invoke(directory);
            key = generated;
            return new(KeyStoreStatus.Ok, null, null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(chars.AsSpan()));
            if (!moved)
            {
                File.Delete(temporary);
            }

            if (key != generated)
            {
                generated.Dispose();
            }
        }
    }

    private static KeyStoreResult Corrupt(string path) =>
        new(KeyStoreStatus.Corrupt, path, $"the key file is not a PEM P-256 private key; {NewIdentity}");
}
