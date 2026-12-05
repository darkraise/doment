using Doment.Core.Seams;

namespace Doment.Client;

// An empty HostKey pins no host: a HostHello that opens and verifies then ends the connection with exit 7.
public sealed record ClientSecurity(IDeviceKey Key, ReadOnlyMemory<byte> HostKey);
