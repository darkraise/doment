using System.Globalization;

namespace Doment.Host;

// At most one log line of a kind a second, on one thread.
internal sealed class LineLimit(long frequency)
{
    private long _lineAt;
    private long _heldBack;
    private bool _lineWritten;

    // heldBack is the number of lines held since the last one written.
    public bool Take(long now, out long heldBack)
    {
        if (_lineWritten && now - _lineAt < frequency)
        {
            _heldBack++;
            heldBack = 0;
            return false;
        }

        heldBack = _heldBack;
        _heldBack = 0;
        _lineWritten = true;
        _lineAt = now;
        return true;
    }

    public static string Suffix(long heldBack) =>
        heldBack > 0 ? string.Create(CultureInfo.InvariantCulture, $" ({heldBack} held back)") : "";
}
