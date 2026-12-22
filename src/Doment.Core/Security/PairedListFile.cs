using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Doment.Core.Seams;
using Doment.Protocol.Secure;

namespace Doment.Core.Security;

[UnsupportedOSPlatform("windows")]
public sealed class PairedListFile : IPairedDeviceStore
{
    private const string Schema = "doment-paired/1";
    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";
    private const int MaxFileBytes = 1 << 20;
    private const string Unpairs = "removing the file un-pairs every device";
    private const UnixFileMode FileMode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly TimeSpan LockRetry = TimeSpan.FromSeconds(2);

    private readonly string directory;
    private readonly string path;
    private readonly string? lockName;
    private readonly Func<string, string?>? renamed;
    private PairedEntry[] entries;

    private PairedListFile(
        string directory,
        string fileName,
        string? lockName,
        Func<string, string?>? renamed,
        PairedEntry[] entries
    )
    {
        this.directory = directory;
        path = Path.Combine(directory, fileName);
        this.lockName = lockName;
        this.renamed = renamed;
        this.entries = entries;
    }

    public IReadOnlyList<PairedEntry> Entries => entries;

    // A null lockName means the caller holds the directory's lock for the list's whole lifetime:
    // the lock is an flock, so a second open of it would conflict even within one process.
    public static KeyStoreResult Open(
        string directory,
        string fileName,
        string? lockName,
        // Called after each rename; a non-null result is the cause the change did not become durable.
        Func<string, string?>? renamed,
        out PairedListFile? list
    )
    {
        list = null;
        if (OperatingSystem.IsWindows())
        {
            return new(KeyStoreStatus.Unavailable, directory, "the paired list needs Unix file modes");
        }

        KeyStoreResult prepared = StateDirectory.Prepare(directory);
        if (prepared.Status != KeyStoreStatus.Ok)
        {
            return prepared;
        }

        string path = Path.Combine(directory, fileName);
        try
        {
            KeyStoreResult loaded = Load(path, out PairedEntry[] entries);
            if (loaded.Status == KeyStoreStatus.Ok)
            {
                list = new PairedListFile(directory, fileName, lockName, renamed, entries);
            }

            return loaded;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(KeyStoreStatus.Failed, path, e.Message);
        }
    }

    // An entry the next Open would refuse as corrupt is never written: that refusal unpairs every device.
    public KeyStoreResult Put(PairedEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (
            !P256.IsIdentityKey(entry.PublicKey)
            || DeviceId.FromPublicKey(entry.PublicKey) != entry.Id
            || !DeviceName.IsValid(Encoding.UTF8.GetBytes(entry.Name))
        )
        {
            throw new ArgumentException("the entry's id is not the hash of its key, or its name breaks the rules", nameof(entry));
        }

        return PutChecked(entry);
    }

    private KeyStoreResult PutChecked(PairedEntry entry) =>
        Change(
            failUnsynced: false,
            current =>
            {
                var next = new List<PairedEntry>(current);
                int index = next.FindIndex(e => e.Id == entry.Id);
                if (index >= 0)
                {
                    next[index] = entry;
                }
                else
                {
                    next.Add(entry);
                }

                return [.. next];
            }
        );

    public KeyStoreResult Remove(DeviceId id) =>
        Change(
            failUnsynced: true,
            current => Array.Exists(current, e => e.Id == id) ? Array.FindAll(current, e => e.Id != id) : null
        );

    // apply returns null when nothing changes, and then nothing is written. Spec section 8 promises durability for a
    // revocation only, so an unsynced directory fails a removal; an addition is already on disk and returns Ok with
    // Path and Detail naming the sync failure.
    private KeyStoreResult Change(bool failUnsynced, Func<PairedEntry[], PairedEntry[]?> apply)
    {
        string temporary = path + ".tmp";
        FileStream? held = null;
        try
        {
            if (lockName is not null)
            {
                held = StateDirectory.Lock(directory, lockName, LockRetry);
                if (held is null)
                {
                    return new(KeyStoreStatus.Failed, Path.Combine(directory, lockName), "another process holds the lock");
                }
            }

            KeyStoreResult loaded = Load(path, out PairedEntry[] current);
            if (loaded.Status != KeyStoreStatus.Ok)
            {
                return loaded;
            }

            PairedEntry[]? next = apply(current);
            if (next is null)
            {
                entries = current;
                return new(KeyStoreStatus.Ok, null, null);
            }

            Write(temporary, next);
            File.Move(temporary, path, overwrite: true);
            entries = next;
            return NotDurable() is { } notDurable
                ? new(failUnsynced ? KeyStoreStatus.Failed : KeyStoreStatus.Ok, path, notDurable)
                : new(KeyStoreStatus.Ok, null, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporary);
            return new(KeyStoreStatus.Failed, path, e.Message);
        }
        finally
        {
            held?.Dispose();
        }
    }

    // The list is already in place, so a callback that throws is one more cause for the change not to be durable.
    private string? NotDurable()
    {
        try
        {
            return renamed?.Invoke(directory);
        }
#pragma warning disable CA1031 // Whatever the callback throws, the change is made.
        catch (Exception e)
#pragma warning restore CA1031
        {
            return e.Message;
        }
    }

    private static void Write(string temporary, PairedEntry[] next)
    {
        // A leftover temporary file would keep its old mode under FileMode.Create.
        File.Delete(temporary);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = FileMode0600,
        };
        using var stream = new FileStream(temporary, options);
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", Schema);
            writer.WriteStartArray("devices");
            foreach (PairedEntry entry in next)
            {
                writer.WriteStartObject();
                writer.WriteString("id", entry.Id.Full);
                writer.WriteString("name", entry.Name);
                writer.WriteBase64String("publicKey", entry.PublicKey);
                writer.WriteString("pairedAt", entry.PairedAt.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture));
                if (entry.Address is not null)
                {
                    writer.WriteString("address", entry.Address);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        stream.Flush(flushToDisk: true);
    }

    private static KeyStoreResult Load(string path, out PairedEntry[] loaded)
    {
        loaded = [];
        // File.Exists is false for a directory, which would read as an empty list and let a revoke report success.
        if (Directory.Exists(path))
        {
            return new(KeyStoreStatus.Failed, path, "the path is a directory");
        }

        if (!File.Exists(path))
        {
            return new(KeyStoreStatus.Ok, null, null);
        }

        if ((File.GetUnixFileMode(path) & StateDirectory.GroupOrOther) != 0)
        {
            return new(KeyStoreStatus.Exposed, path, $"the paired list has group or other permissions; {Unpairs}");
        }

        byte[] bytes;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length > MaxFileBytes)
            {
                return Corrupt(path, $"the file is larger than {MaxFileBytes} bytes");
            }

            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }

        var parsed = new List<PairedEntry>();
        string? failure;
        try
        {
            failure = Parse(bytes, parsed);
        }
        // GetString throws InvalidOperationException for a string escape that is not valid UTF-16.
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            failure = $"the file does not parse ({e.Message})";
        }

        if (failure is not null)
        {
            return Corrupt(path, failure);
        }

        loaded = [.. parsed];
        return new(KeyStoreStatus.Ok, null, null);
    }

    // Returns null when the file holds a valid list, else why it does not.
    private static string? Parse(ReadOnlySpan<byte> json, List<PairedEntry> parsed)
    {
        var reader = new Utf8JsonReader(json);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return "the file does not parse (no top-level object)";
        }

        bool schemaSeen = false;
        bool devicesSeen = false;
        while (Next(ref reader) == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("schema"u8) && !schemaSeen)
            {
                schemaSeen = true;
                if (Next(ref reader) != JsonTokenType.String || !reader.ValueTextEquals(Schema))
                {
                    return $"the schema is not {Schema}";
                }
            }
            else if (reader.ValueTextEquals("devices"u8) && !devicesSeen)
            {
                devicesSeen = true;
                if (Next(ref reader) != JsonTokenType.StartArray)
                {
                    return "the file does not parse (devices is not an array)";
                }

                while (Next(ref reader) == JsonTokenType.StartObject)
                {
                    string? failure = ParseEntry(ref reader, parsed.Count + 1, out PairedEntry? entry);
                    if (failure is not null)
                    {
                        return failure;
                    }

                    if (parsed.Exists(e => e.Id == entry!.Id))
                    {
                        return $"entry {parsed.Count + 1} repeats the id {entry!.Id.Full}";
                    }

                    parsed.Add(entry!);
                }

                if (reader.TokenType != JsonTokenType.EndArray)
                {
                    return "the file does not parse (a device is not an object)";
                }
            }
            else
            {
                return $"the file does not parse (unexpected member {reader.GetString()})";
            }
        }

        if (reader.TokenType != JsonTokenType.EndObject || !schemaSeen || !devicesSeen)
        {
            return "the file does not parse (schema or devices missing)";
        }

        return reader.Read() ? "the file does not parse (data after the list)" : null;
    }

    private static string? ParseEntry(ref Utf8JsonReader reader, int number, out PairedEntry? entry)
    {
        entry = null;
        string? id = null;
        string? name = null;
        byte[]? publicKey = null;
        string? pairedAt = null;
        string? address = null;
        while (Next(ref reader) == JsonTokenType.PropertyName)
        {
            string member = reader.GetString()!;
            if (Next(ref reader) != JsonTokenType.String)
            {
                return $"entry {number} does not parse ({member} is not a string)";
            }

            switch (member)
            {
                case "id" when id is null:
                    id = reader.GetString();
                    break;
                case "name" when name is null:
                    name = reader.GetString();
                    break;
                case "publicKey" when publicKey is null:
                    if (!reader.TryGetBytesFromBase64(out publicKey))
                    {
                        return $"entry {number} does not parse (publicKey is not base64)";
                    }

                    break;
                case "pairedAt" when pairedAt is null:
                    pairedAt = reader.GetString();
                    break;
                case "address" when address is null:
                    address = reader.GetString();
                    break;
                default:
                    return $"entry {number} does not parse (unexpected or repeated member {member})";
            }
        }

        if (id is null || name is null || publicKey is null || pairedAt is null)
        {
            return $"entry {number} does not parse (id, name, publicKey or pairedAt missing)";
        }

        if (!P256.IsIdentityKey(publicKey))
        {
            return $"entry {number} ({id}) does not hold a P-256 public key";
        }

        DeviceId keyId = DeviceId.FromPublicKey(publicKey);
        if (!string.Equals(keyId.Full, id, StringComparison.Ordinal))
        {
            return $"entry {number} has the id {id}, which is not the hash of its key";
        }

        if (!DeviceName.IsValid(Encoding.UTF8.GetBytes(name)))
        {
            return $"entry {number} ({id}) has a name that is not a valid device name";
        }

        if (
            !DateTimeOffset.TryParseExact(
                pairedAt,
                TimeFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset when
            )
        )
        {
            return $"entry {number} ({id}) has a pairedAt that is not {TimeFormat}";
        }

        entry = new PairedEntry(keyId, name, publicKey, when, address);
        return null;
    }

    private static JsonTokenType Next(ref Utf8JsonReader reader) =>
        reader.Read() ? reader.TokenType : throw new JsonException("the file ends early");

    private static KeyStoreResult Corrupt(string path, string why) => new(KeyStoreStatus.Corrupt, path, $"{why}; {Unpairs}");

    private static void TryDelete(string temporary)
    {
        try
        {
            File.Delete(temporary);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
