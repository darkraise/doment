using System.Buffers;
using System.Globalization;
using System.Text;

namespace Doment.Protocol.Secure;

public static class DeviceName
{
    public static bool IsValid(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length is < 1 or > SecureLimits.MaxNameBytes)
        {
            return false;
        }

        while (!utf8.IsEmpty)
        {
            if (Rune.DecodeFromUtf8(utf8, out Rune rune, out int consumed) != OperationStatus.Done || IsRefused(rune))
            {
                return false;
            }

            utf8 = utf8[consumed..];
        }

        return true;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Style",
        "IDE0301",
        Justification = "Doment.Protocol takes no collection expressions (DOMENT034)."
    )]
    public static byte[] FromText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        ReadOnlySpan<char> rest = text;
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out _, out int consumed) != OperationStatus.Done)
            {
                return Array.Empty<byte>();
            }

            rest = rest[consumed..];
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        return IsValid(utf8) ? utf8 : Array.Empty<byte>();
    }

    public static byte[] FromMachineName(string machineName)
    {
        ArgumentNullException.ThrowIfNull(machineName);
        var name = new byte[SecureLimits.MaxNameBytes];
        int length = 0;
        ReadOnlySpan<char> rest = machineName;
        while (!rest.IsEmpty)
        {
            OperationStatus status = Rune.DecodeFromUtf16(rest, out Rune rune, out int consumed);
            rest = rest[consumed..];
            if (status != OperationStatus.Done || IsRefused(rune))
            {
                continue;
            }

            if (length + rune.Utf8SequenceLength > name.Length)
            {
                break;
            }

            length += rune.EncodeToUtf8(name.AsSpan(length));
        }

        return name[..length];
    }

    private static bool IsRefused(Rune rune) =>
        rune.Value < 0x20 || rune.Value is >= 0x7F and <= 0x9F || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format;
}
