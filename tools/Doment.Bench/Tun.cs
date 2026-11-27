using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Doment.Bench;

/// <summary>A TUN device without packet information: each read or write is one IP packet.</summary>
internal sealed class Tun : IDisposable
{
    private const nuint TunSetIff = 0x400454ca;
    private const short IffTun = 0x0001;
    private const short IffNoPi = 0x1000;
    private const int IfReqBytes = 40;
    private const int IfNameBytes = 16;

    private Tun(string name, SafeFileHandle handle)
    {
        Name = name;
        Handle = handle;
    }

    public string Name { get; }

    public SafeFileHandle Handle { get; }

    public static unsafe Tun Create(string path, string name)
    {
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite);
        byte* request = stackalloc byte[IfReqBytes];
        new Span<byte>(request, IfReqBytes).Clear();
        byte[] bytes = Encoding.ASCII.GetBytes(name);
        if (bytes.Length >= IfNameBytes)
        {
            handle.Dispose();
            throw new ArgumentException($"TUN name {name} is longer than {IfNameBytes - 1} bytes", nameof(name));
        }
        bytes.CopyTo(new Span<byte>(request, IfNameBytes));
        *(short*)(request + IfNameBytes) = IffTun | IffNoPi;
        if (Native.ioctl((int)handle.DangerousGetHandle(), TunSetIff, request) != 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException($"TUNSETIFF {name} on {path} failed: {new Win32Exception(errno).Message}");
        }
        return new Tun(name, handle);
    }

    public int Read(Span<byte> packet) => RandomAccess.Read(Handle, packet, 0);

    public void Write(ReadOnlySpan<byte> packet) => RandomAccess.Write(Handle, packet, 0);

    public void Dispose() => Handle.Dispose();
}
