using System.Security.Cryptography;
using Doment.Protocol.Secure;

namespace Doment.Core.Security;

public enum OpenStatus
{
    Opened,
    Replayed,
    Failed,
}

public sealed class RecordOpener : IDisposable
{
    private const int WindowBits = 1024;

    private readonly ulong[] window = new ulong[WindowBits / 64];
    private readonly byte[] nextSecret;
    private EpochKey? previous;
    private EpochKey current;
    private EpochKey next;
    private ulong epoch;
    private ulong highest;
    private bool anyOpened;

    public RecordOpener(ReadOnlySpan<byte> epochZeroSecret)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(epochZeroSecret.Length, KeySchedule.SecretBytes, nameof(epochZeroSecret));
        nextSecret = epochZeroSecret.ToArray();
        current = EpochKey.Derive(nextSecret);
        KeySchedule.NextEpoch(nextSecret);
        next = EpochKey.Derive(nextSecret);
    }

    public OpenStatus Open(ReadOnlySpan<byte> datagram, Span<byte> plaintext, out int length)
    {
        length = 0;
        if (SecureParser.Parse(datagram, out SecureMessage message) != SecureRejection.None || message.Type != SecureType.Sealed)
        {
            return OpenStatus.Failed;
        }

        ulong packetNumber = message.PacketNumber;
        if (IsReplay(packetNumber))
        {
            return OpenStatus.Replayed;
        }

        EpochKey? key = KeyFor(packetNumber >> RecordDirection.EpochShift);
        int cipherLength = message.Sealed.Length - SecureLimits.TagBytes;
        if (
            key is null
            || cipherLength > plaintext.Length
            || !key.TryOpen(
                packetNumber,
                message.Sealed[..cipherLength],
                message.Sealed[cipherLength..],
                message.Head,
                plaintext[..cipherLength]
            )
        )
        {
            return OpenStatus.Failed;
        }

        Accept(packetNumber);
        length = cipherLength;
        return OpenStatus.Opened;
    }

    public void Dispose()
    {
        previous?.Dispose();
        current.Dispose();
        next.Dispose();
        CryptographicOperations.ZeroMemory(nextSecret);
    }

    private bool IsReplay(ulong packetNumber)
    {
        if (!anyOpened || packetNumber > highest)
        {
            return false;
        }

        return highest - packetNumber >= WindowBits || IsMarked(packetNumber);
    }

    private EpochKey? KeyFor(ulong packetEpoch)
    {
        if (packetEpoch == epoch)
        {
            return current;
        }

        if (packetEpoch == epoch + 1)
        {
            return next;
        }

        return epoch > 0 && packetEpoch == epoch - 1 ? previous : null;
    }

    private void Accept(ulong packetNumber)
    {
        if (!anyOpened || packetNumber > highest)
        {
            ulong advance = anyOpened ? packetNumber - highest : WindowBits;
            if (advance >= WindowBits)
            {
                Array.Clear(window);
            }
            else
            {
                for (ulong n = highest + 1; n < packetNumber; n++)
                {
                    Unmark(n);
                }
            }

            highest = packetNumber;
            anyOpened = true;
        }

        Mark(packetNumber);
        if (highest >> RecordDirection.EpochShift == epoch + 1)
        {
            Rotate();
        }
    }

    private void Rotate()
    {
        previous?.Dispose();
        previous = current;
        current = next;
        KeySchedule.NextEpoch(nextSecret);
        next = EpochKey.Derive(nextSecret);
        epoch++;
    }

    private bool IsMarked(ulong packetNumber) => (window[Word(packetNumber)] & Bit(packetNumber)) != 0;

    private void Mark(ulong packetNumber) => window[Word(packetNumber)] |= Bit(packetNumber);

    private void Unmark(ulong packetNumber) => window[Word(packetNumber)] &= ~Bit(packetNumber);

    private static int Word(ulong packetNumber) => (int)(packetNumber % WindowBits / 64);

    private static ulong Bit(ulong packetNumber) => 1UL << (int)(packetNumber % 64);
}
