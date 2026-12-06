using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Doment.Platform.Linux;

public static partial class PeerCredentials
{
    private const int SolSocket = 1;
    private const int SoPeerCred = 17;
    private const int UcredBytes = 12;

    public static uint EffectiveUid => GetEffectiveUid();

    // Spec section 10: a control connection is kept only for root or the agent's own effective uid.
    public static bool IsAllowedPeer(uint peerUid, uint effectiveUid) => peerUid == 0 || peerUid == effectiveUid;

    // struct ucred { pid_t pid; uid_t uid; gid_t gid; }. A socket with no peer reports uid 0xFFFFFFFF.
    public static bool TryGetUid(Socket socket, out uint uid)
    {
        ArgumentNullException.ThrowIfNull(socket);
        uid = 0;
        if (socket.AddressFamily != AddressFamily.Unix)
        {
            return false;
        }

        Span<byte> buffer = stackalloc byte[UcredBytes];
        int length;
        try
        {
            length = socket.GetRawSocketOption(SolSocket, SoPeerCred, buffer);
        }
        catch (SocketException)
        {
            return false;
        }

        if (length < UcredBytes)
        {
            return false;
        }

        // struct ucred is in the host's byte order.
        uint value = BitConverter.ToUInt32(buffer[4..]);
        if (value == uint.MaxValue)
        {
            return false;
        }

        uid = value;
        return true;
    }

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEffectiveUid();
}
