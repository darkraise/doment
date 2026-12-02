using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Doment.Bench;

internal static class Probe
{
    internal const int HeaderBytes = 22;
    private const int MaxPayloadBytes = 65507;
    private const int PollMicroseconds = 50_000;
    private const int ReceiveBufferBytes = 4 * 1024 * 1024;
    private static readonly MonotonicClock Clock = new();

    internal static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length == 0)
        {
            return Program.UsageError();
        }
        string[] rest = args[1..].ToArray();
        return args[0] switch
        {
            "send" => Send(rest),
            "recv" => Recv(rest),
            "echo" => Answer(rest, reflect: false),
            "reflect" => Answer(rest, reflect: true),
            _ => Program.UsageError(),
        };
    }

    internal static byte[] BuildPayload(long sequence, long sendUs, byte[] tag, int size)
    {
        byte[] payload = new byte[size];
        "DBP1"u8.CopyTo(payload);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(5), sequence);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(13), sendUs);
        payload[21] = (byte)tag.Length;
        tag.CopyTo(payload, HeaderBytes);
        return payload;
    }

    private static int Send(string[] args)
    {
        var o = Options.Parse(
            args,
            ["--to", "--bind", "--count", "--size", "--interval-us", "--start-after-ms", "--listen-ms", "--out"]
        );
        if (o is null)
        {
            return Program.UsageError();
        }
        List<IPEndPoint> to = [.. o.All("--to").Select(o.Endpoint)];
        int? bind = o.Has("--bind") ? o.Port("--bind") : null;
        int count = o.Int("--count", 1000);
        int size = o.Int("--size", 64);
        int intervalUs = o.Int("--interval-us", 100);
        int startAfterMs = o.Int("--start-after-ms", 0);
        int listenMs = o.Int("--listen-ms", 0);
        string? output = o.One("--out");
        if (to.Count == 0 || output is null)
        {
            return Program.UsageError();
        }
        byte[] tag = Tag();
        if (o.Error is null && (size < HeaderBytes + tag.Length || size > MaxPayloadBytes))
        {
            o.Fail($"--size {size} is outside {HeaderBytes + tag.Length}-{MaxPayloadBytes}, the probe header to the UDP limit");
        }
        if (o.Error is not null)
        {
            return Refuse(o.Error);
        }

        using var stop = new StopSignal();
        using var socket = Udp(bind);
        using var writer = new LineWriter(output);
        using var listening = new CancellationTokenSource();
        Thread? receiver = null;
        void StartReceiver()
        {
            receiver = new Thread(() => ReceiveReplies(socket, writer, listening.Token)) { IsBackground = true };
            receiver.Start();
        }
        if (bind is not null)
        {
            StartReceiver();
        }

        stop.Wait(startAfterMs);
        byte[] payload = BuildPayload(0, 0, tag, size);
        long startUs = Clock.NowMicroseconds;
        for (long seq = 0; seq < count && !stop.IsStopped; seq++)
        {
            WaitUntil(startUs + seq * intervalUs, stop);
            if (stop.IsStopped)
            {
                break;
            }
            IPEndPoint destination = to[(int)(seq % to.Count)];
            BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(5), seq);
            long sendUs = Clock.NowMicroseconds;
            BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(13), sendUs);
            socket.SendTo(payload, destination);
            writer.Line(Invariant($"sent\t{seq}\t{sendUs}\t{destination}"));
            if (receiver is null)
            {
                StartReceiver();
            }
        }

        stop.Wait(listenMs);
        listening.Cancel();
        receiver?.Join();
        return 0;
    }

    private static void ReceiveReplies(Socket socket, LineWriter writer, CancellationToken listening)
    {
        byte[] buffer = new byte[MaxPayloadBytes + 1];
        while (!listening.IsCancellationRequested)
        {
            if (socket.Poll(PollMicroseconds, SelectMode.SelectRead))
            {
                ReceiveReply(socket, writer, buffer);
            }
        }
        while (socket.Poll(0, SelectMode.SelectRead))
        {
            ReceiveReply(socket, writer, buffer);
        }
    }

    private static void ReceiveReply(Socket socket, LineWriter writer, byte[] buffer)
    {
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        int n = socket.ReceiveFrom(buffer, ref from);
        long recvUs = Clock.NowMicroseconds;
        var h = Header.Decode(buffer.AsSpan(0, n));
        writer.Line(
            Invariant($"recv\t{Field(h?.Sequence)}\t{Field(h?.SendUs)}\t{recvUs}\t{from}\t{h?.Reported?.ToString() ?? "-"}")
        );
    }

    private static int Recv(string[] args)
    {
        var o = Options.Parse(args, ["--port", "--out"]);
        if (o is null)
        {
            return Program.UsageError();
        }
        int port = o.Port("--port");
        string? output = o.One("--out");
        if (!o.Has("--port") || output is null)
        {
            return Program.UsageError();
        }
        if (o.Error is not null)
        {
            return Refuse(o.Error);
        }

        using var stop = new StopSignal();
        using var socket = Udp(port);
        using var writer = new LineWriter(output);
        byte[] buffer = new byte[MaxPayloadBytes + 1];
        while (!stop.IsStopped)
        {
            if (socket.Poll(PollMicroseconds, SelectMode.SelectRead))
            {
                Record(socket, writer, buffer);
            }
        }
        while (socket.Poll(0, SelectMode.SelectRead))
        {
            Record(socket, writer, buffer);
        }
        return 0;
    }

    private static void Record(Socket socket, LineWriter writer, byte[] buffer)
    {
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        int n = socket.ReceiveFrom(buffer, ref from);
        long recvUs = Clock.NowMicroseconds;
        var h = Header.Decode(buffer.AsSpan(0, n));
        writer.Line(Invariant($"{from}\t{h?.Tag ?? "-"}\t{Field(h?.Sequence)}\t{Field(h?.SendUs)}\t{recvUs}"));
    }

    private static int Answer(string[] args, bool reflect)
    {
        var o = Options.Parse(args, ["--port"]);
        if (o is null)
        {
            return Program.UsageError();
        }
        List<string> ports = o.All("--port");
        if (ports.Count == 0 || (!reflect && ports.Count > 1))
        {
            return Program.UsageError();
        }
        List<int> numbers = [.. ports.Select(o.PortValue)];
        if (o.Error is not null)
        {
            return Refuse(o.Error);
        }

        using var stop = new StopSignal();
        List<Socket> sockets = [.. numbers.Select(p => Udp(p))];
        try
        {
            byte[] buffer = new byte[MaxPayloadBytes + 1];
            var ready = new List<Socket>(sockets.Count);
            while (!stop.IsStopped)
            {
                ready.Clear();
                ready.AddRange(sockets);
                Socket.Select(ready, null, null, PollMicroseconds);
                foreach (Socket socket in ready)
                {
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int n = socket.ReceiveFrom(buffer, ref from);
                    byte[] reply = reflect ? Reflection(buffer.AsSpan(0, n), (IPEndPoint)from) : buffer[..n];
                    socket.SendTo(reply, from);
                }
            }
        }
        finally
        {
            sockets.ForEach(s => s.Dispose());
        }
        return 0;
    }

    // A request without the probe header gets sequence 0, send time 0 and an empty tag.
    private static byte[] Reflection(ReadOnlySpan<byte> request, IPEndPoint seen)
    {
        var h = Header.Decode(request);
        byte[] tag = h is null ? [] : Encoding.UTF8.GetBytes(h.Value.Tag);
        int size = Math.Max(request.Length, HeaderBytes + tag.Length + 6);
        byte[] reply = BuildPayload(h?.Sequence ?? 0, h?.SendUs ?? 0, tag, size);
        reply[4] = 1;
        seen.Address.TryWriteBytes(reply.AsSpan(HeaderBytes + tag.Length, 4), out _);
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(HeaderBytes + tag.Length + 4), (ushort)seen.Port);
        return reply;
    }

    private static Socket Udp(int? port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        // The default buffer holds a few hundred probe packets, which a process kept off the CPU for some tens of
        // milliseconds loses.
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReceiveBuffer, ReceiveBufferBytes);
        if (port is not null)
        {
            socket.Bind(new IPEndPoint(IPAddress.Any, port.Value));
        }
        return socket;
    }

    private static byte[] Tag()
    {
        string? node = Environment.GetEnvironmentVariable("DOMENT_BENCH_NODE");
        byte[] tag = Encoding.UTF8.GetBytes(string.IsNullOrEmpty(node) ? Dns.GetHostName() : node);
        return tag.Length > byte.MaxValue ? tag[..byte.MaxValue] : tag;
    }

    internal static PortRange EphemeralRange()
    {
        string[] bounds = File.ReadAllText("/proc/sys/net/ipv4/ip_local_port_range")
            .Split((char[])['\t', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return new(int.Parse(bounds[0], CultureInfo.InvariantCulture), int.Parse(bounds[1], CultureInfo.InvariantCulture));
    }

    private static void WaitUntil(long targetUs, StopSignal stop)
    {
        while (!stop.IsStopped)
        {
            long remaining = targetUs - Clock.NowMicroseconds;
            if (remaining <= 0)
            {
                return;
            }
            if (remaining > 2_000)
            {
                stop.Wait((int)((remaining - 1_000) / 1_000));
            }
            else
            {
                Thread.SpinWait(20);
            }
        }
    }

    private static int Refuse(string message)
    {
        Console.Error.WriteLine("doment-bench probe: " + message);
        return 2;
    }

    private static string Field(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "-";

    private static string Invariant(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);

    private readonly record struct Header(long Sequence, long SendUs, string Tag, IPEndPoint? Reported)
    {
        public static Header? Decode(ReadOnlySpan<byte> d)
        {
            if (d.Length < HeaderBytes || !d[..4].SequenceEqual("DBP1"u8) || d.Length < HeaderBytes + d[21])
            {
                return null;
            }
            int tagEnd = HeaderBytes + d[21];
            IPEndPoint? reported =
                d[4] == 1 && d.Length >= tagEnd + 6
                    ? new IPEndPoint(
                        new IPAddress(d.Slice(tagEnd, 4)),
                        BinaryPrimitives.ReadUInt16BigEndian(d.Slice(tagEnd + 4, 2))
                    )
                    : null;
            return new Header(
                BinaryPrimitives.ReadInt64BigEndian(d.Slice(5, 8)),
                BinaryPrimitives.ReadInt64BigEndian(d.Slice(13, 8)),
                Encoding.UTF8.GetString(d[HeaderBytes..tagEnd]),
                reported
            );
        }
    }

    private sealed class Options
    {
        private readonly Dictionary<string, List<string>> _values = [];

        public string? Error { get; private set; }

        public static Options? Parse(string[] args, string[] allowed)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i += 2)
            {
                if (!allowed.Contains(args[i]) || i + 1 >= args.Length)
                {
                    return null;
                }
                if (!o._values.TryGetValue(args[i], out var list))
                {
                    o._values[args[i]] = list = [];
                }
                list.Add(args[i + 1]);
            }
            return o;
        }

        public void Fail(string message) => Error ??= message;

        public bool Has(string name) => _values.ContainsKey(name);

        public List<string> All(string name) => _values.TryGetValue(name, out var list) ? list : [];

        public string? One(string name)
        {
            var all = All(name);
            if (all.Count > 1)
            {
                Fail($"{name} is given more than once");
            }
            return all.Count == 0 ? null : all[0];
        }

        public int Int(string name, int fallback)
        {
            string? value = One(name);
            if (value is null)
            {
                return fallback;
            }
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n))
            {
                Fail($"{name} {value} is not a non-negative integer");
            }
            return n;
        }

        public int Port(string name)
        {
            string? value = One(name);
            return value is null ? 0 : PortValue(value, name);
        }

        public int PortValue(string value) => PortValue(value, "--port");

        private int PortValue(string value, string name)
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
            {
                Fail($"{name} {value} is not a port number");
                return 0;
            }
            PortRange ephemeral = EphemeralRange();
            if (ephemeral.Contains(port))
            {
                Fail($"{name} {port} is inside the ephemeral range {ephemeral}; pick a port outside it");
            }
            return port;
        }

        public IPEndPoint Endpoint(string value)
        {
            if (
                !IPEndPoint.TryParse(value, out var endpoint)
                || endpoint.AddressFamily != AddressFamily.InterNetwork
                || endpoint.Port == 0
            )
            {
                Fail($"--to {value} is not an IPv4 address and port");
                return new IPEndPoint(IPAddress.Any, 0);
            }
            return endpoint;
        }
    }

    private sealed class StopSignal : IDisposable
    {
        private readonly ManualResetEventSlim _stopped = new();
        private readonly PosixSignalRegistration _registration;

        public StopSignal()
        {
            _registration = PosixSignalRegistration.Create(
                PosixSignal.SIGTERM,
                context =>
                {
                    context.Cancel = true;
                    _stopped.Set();
                }
            );
        }

        public bool IsStopped => _stopped.IsSet;

        public bool Wait(int milliseconds) => _stopped.Wait(milliseconds);

        public void Dispose()
        {
            _registration.Dispose();
            _stopped.Dispose();
        }
    }

    private sealed class LineWriter(string path) : IDisposable
    {
        private readonly StreamWriter _writer = new(path, append: false, new UTF8Encoding(false)) { NewLine = "\n" };

        public void Line(string line)
        {
            lock (_writer)
            {
                _writer.WriteLine(line);
            }
        }

        public void Dispose()
        {
            lock (_writer)
            {
                _writer.Dispose();
            }
        }
    }
}
