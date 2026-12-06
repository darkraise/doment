#if DOMENT_SIMULATION
using System.Net.Sockets;
using System.Text;
using Doment.Protocol.Control;

namespace Doment.Agent;

internal enum ControlReceive
{
    Frame,
    Timeout,
    Closed,
    Malformed,
}

// The command side of the agent's control.sock (spec section 10).
internal sealed class ControlClient : IDisposable
{
    private static readonly TimeSpan ConnectWithin = TimeSpan.FromSeconds(2);

    private readonly Socket _socket;
    private readonly byte[] _in = new byte[ControlLimits.MaxFrameBytes];
    private readonly byte[] _frame = new byte[ControlLimits.MaxFrameBytes];
    private readonly byte[] _out = new byte[ControlLimits.MaxFrameBytes];
    private int _filled;

    private ControlClient(Socket socket) => _socket = socket;

    // Null when no agent answers: no socket file, nobody listening on it, or a path sun_path cannot hold.
    public static ControlClient? Connect(string socketPath)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            using var within = new CancellationTokenSource(ConnectWithin);
            socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), within.Token).AsTask().GetAwaiter().GetResult();
            return new ControlClient(socket);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ArgumentException)
        {
            socket.Dispose();
            return null;
        }
    }

    // The display form of a 52-character id field: its first 16 characters in groups of four.
    public static string Display(ReadOnlySpan<byte> fullId)
    {
        string id = Encoding.ASCII.GetString(fullId[..16]);
        return $"{id[..4]}-{id[4..8]}-{id[8..12]}-{id[12..16]}";
    }

    public static string Text(ReadOnlySpan<byte> utf8) => Encoding.UTF8.GetString(utf8);

    // False when the agent has closed the connection.
    public bool Send(Func<byte[], int> write)
    {
        int length = write(_out);
        try
        {
            _socket.Send(_out.AsSpan(0, length));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    // Waits up to timeout for one whole frame; the message's spans stay valid until the next call.
    public ControlReceive Receive(TimeSpan timeout, out ControlMessage message)
    {
        message = default;
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            if (_filled >= ControlLimits.PrefixBytes)
            {
                int length = ControlParser.FrameLength(_in);
                if (length < 0)
                {
                    return ControlReceive.Malformed;
                }

                int total = ControlLimits.PrefixBytes + length;
                if (_filled >= total)
                {
                    _in.AsSpan(0, total).CopyTo(_frame);
                    _in.AsSpan(total, _filled - total).CopyTo(_in);
                    _filled -= total;
                    return ControlParser.Parse(_frame.AsSpan(0, total), out message) == ControlRejection.None
                        ? ControlReceive.Frame
                        : ControlReceive.Malformed;
                }
            }

            long left = deadline - Environment.TickCount64;
            if (left <= 0)
            {
                return ControlReceive.Timeout;
            }

            try
            {
                if (!_socket.Poll(TimeSpan.FromMilliseconds(left), SelectMode.SelectRead))
                {
                    return ControlReceive.Timeout;
                }

                int read = _socket.Receive(_in.AsSpan(_filled));
                if (read == 0)
                {
                    return ControlReceive.Closed;
                }

                _filled += read;
            }
            catch (SocketException)
            {
                return ControlReceive.Closed;
            }
        }
    }

    public void Dispose() => _socket.Dispose();
}
#endif
