# Device identity, pairing and encrypted sessions — design

**Execution strategy:** sequential — inline execution
**Depth:** full — risk,new-subsystem

## Decisions

1. **Flow.** Asked: fast mode, fast mode for the session, or the full dforge flow. Answer: **"Full dforge flow
   (Recommended)"**.
2. **Pairing confirmation.** Asked: compare a 6-digit code shown on both devices (numeric comparison with a
   commitment, as Bluetooth LE Secure Connections does), type a host-shown code into the client (needs a
   password-authenticated key exchange, so first-party curve arithmetic), or both. Answer: **"Compare a code
   (Recommended)"**, offered as: "The code is not a secret, so nothing to guess offline; a man-in-the-middle gets one
   1-in-a-million try. Only stock .NET P-256, HKDF, AES-GCM." Section 5 reads R15 this way.
3. **Host administration.** Asked: how `doment-agent pair` and `doment-agent devices revoke` reach the running agent.
   Answer: **"Local control socket (Recommended)"**: a Unix-domain socket in the agent's state directory, reused by
   the systemd unit (M4) and the host UI (M8), its messages parsed in `Doment.Protocol`.
4. **Post-quantum.** Asked: add ML-KEM-768 to the key exchange now, required or optional, or P-256 now with a suite
   identifier. Answer: **"Versioned, P-256 now (Recommended)"**. The critic noted that an ML-KEM-768 key share
   (1,184 bytes) fits neither one-datagram handshake message, so the later suite also needs handshake fragmentation
   (section 14).
5. **Scope.** Asked: wire the work into the walking skeleton's stream, or build libraries and the pairing commands and
   leave the wiring to Media transport. Answer: **"Wire it into the skeleton (Recommended)"**: `connect` refuses an
   unpaired host, every session starts with the handshake, every datagram after it is sealed.
6. **Approach.** **Approach:** advisor - load-bearing (wire format, stored key and paired-list formats). Chosen: an
   ECDSA P-256 identity key per device behind a key-storage seam; numeric-comparison pairing with a host commitment;
   a SIGMA-I handshake (ephemeral P-256 key agreement, identities sealed under handshake keys, signatures over the
   transcript); AES-256-GCM records with a packet-number nonce; one policy decision point and one message router.
   Rejected: TLS 1.3 through `SslStream` with pinned certificates (TCP only, and .NET exposes no TLS exporter to key
   the UDP path); Noise patterns (standard ones need X25519); a password-authenticated exchange (Decision 2); DTLS
   (not in .NET). The `dforge:judge-opus` advisor (`.dforge/approaches-session-security-advisor-report.md`) returned
   `verdict: sound` with four Important findings, each answered here: who may use the control socket (section 10),
   a distinct context string per signature (sections 5 and 6), the key file's place recorded as an architecture
   change (sections 4 and 14), and the `Doment.Protocol` build rule handed to this epic (section 13).
7. **Envelope size** (decided in writing, inline - skip 5: Media transport replaces the inner format). The sealed
   envelope adds 32 bytes to an unchanged wire-format-0 datagram, so a datagram is at most 1,232 bytes, the largest
   UDP payload a 1,280-byte IPv6 minimum-MTU path carries. The M1 fragment payload (1,180 bytes) and the tests that
   pin it stay as they are; R19's 1,200-byte limit is met by the format Media transport builds.
8. **Scripted pairing** (decided in writing; acceptance A31 asks the owner). Bench and harness runs need a paired
   client without a person. Both `pair` commands take `--yes` in simulation builds only: it answers the prompt with
   yes after printing the code, so scripted runs still go through the real pairing exchange. Rejected: a command
   that adds a device without pairing (a back door in any build that has it), and writing the key and list files
   from the test runner (a second writer of the stored formats).
9. **End-to-end time limit** (A32, asked at the spec review). Asked: keep 240 s and test behaviour in-process, raise
   the limit to 300 s by amendment, or move the new process tests to a module of their own. Answer: **"Keep 240 s,
   test in-process (Recommended)"**: process tests pair once per test class, and the plan's first task measures the
   module's time.

Finish: merge

Worktree: in-place

## 1. Goal and scope

Every doment device gets a long-lived identity, two devices pair once with a confirmation the user makes on both,
and every session between paired devices is mutually authenticated and encrypted; the host decides in one place
which device may use which channel and can withdraw a device at any time.

In scope (R14 to R18 and register rows 6 and 7 of `docs/dforge/registers/2026-12-03-device-identity-sessions.md`):

- the device key storage seam, its simulated implementation, its contract suite, and the Unix key file store used by
  the agent and the command-line client on Linux;
- pairing, the session handshake and the record layer, in `Doment.Protocol` (formats and parsers) and
  `Doment.Core.Security` (state machines and keys);
- the paired-device lists, revocation, the policy decision point and the message router in `Doment.Host`;
- the agent's control socket, and the commands `doment-agent pair`, `doment-agent devices`,
  `doment-agent devices revoke` and `doment pair`;
- the walking skeleton's `listen` and `connect` running over the handshake and sealed datagrams;
- the build rule DOMENT034 for `Doment.Protocol`.

Out of scope: the Windows key store (CNG, M7), the transport protocol that replaces wire format 0 (Media transport),
pairing through the server (M3, R32, R33), per-device capabilities and consent (M12, R153, R154), the host pairing UI
(M8, R113), audit logging (M12, R156), and the post-quantum suite (Decision 4).

## 2. Where it stands (checked 2026-12-03)

- Wire format version 0 (`src/Doment.Protocol/Skeleton/`) is unauthenticated: an 8-byte header with a client-chosen
  session id; `HostEndpoint` (`src/Doment.Host/HostEndpoint.cs`) answers any Hello.
- The host sends from two threads: its receive thread (Accept, Busy, ProbeReply, End on close) and the session's
  sender thread (fragments, Timing). The client sends from its main thread and its receive thread
  (`src/Doment.Client/ClientSession.cs`). The host's sender and receive threads and the client's main, receive and
  present threads are tested to allocate nothing at steady state (`SteadyAllocatedBytes`, asserted equal to 0).
- `listen` and `connect` exist in simulation builds only; `docs/architecture.md` hands Media transport the lifting of
  that restriction "once sessions are authenticated".
- `Doment.Cli` is portable and references only `Doment.Client`; `Doment.Agent` is Linux-bound;
  `Doment.Platform.Linux` is listed in `build/Doment.Platform.targets` but does not exist yet.
- DOMENT033 (`build/Doment.PortableCheck.cs`) reads a portable assembly's metadata for native imports,
  `NativeLibrary` and an assembly-level `SupportedOSPlatform`; nothing yet enforces the `Doment.Protocol` rule handed
  to this epic.
- Probes on this host (2026-12-03, .NET SDK 10.0.404, OpenSSL 3.5.6), scratch programs not kept:
  - .NET 10 has no X25519 or Ed25519: `ECCurve.CreateFromFriendlyName("curve25519")` throws
    `PlatformNotSupportedException`. ECDH and ECDSA on P-256, `HKDF`, `AesGcm`, `ChaCha20Poly1305`, `MLKem` and
    `MLDsa` report supported.
  - `AesGcm` with one reused instance, spans and 1,168-byte payloads: 0 bytes allocated over two windows of 100,000
    seal-and-open pairs after a warm-up window (1,464 bytes); about 680,000 to 780,000 pairs per second on one
    thread. A failed tag check throws `AuthenticationTagMismatchException` and allocates 464 bytes.
  - `Socket.GetRawSocketOption(1, 17, buffer)` (SOL_SOCKET, SO_PEERCRED) on an accepted Unix-domain socket returns
    12 bytes: the peer's pid, uid and gid.

## 3. Shape

| Unit | Project | Does |
|---|---|---|
| `Doment.Protocol.Secure` | Protocol | Formats, writers and parsers of the version-1 messages: handshake, sealed envelope header, pairing, and the inner version-1 messages `Closed` and `Denied` |
| `Doment.Protocol.Control` | Protocol | Formats, writers and parsers of the control socket's frames |
| `Doment.Core.Seams.IDeviceKeyStore`, `IDeviceKey` | Core | The device key storage seam (section 4) |
| `Doment.Core.Security` | Core | `DeviceId`, `KeyFileStore`, `PairedList` (the files of section 8), the pairing initiator and responder, the handshake initiator and responder, the key schedule, `RecordProtection` (seal, open, replay window, epochs) |
| `Doment.Simulation.SimulatedKeyStore` | Simulation | In-memory key store |
| `Doment.Host.PolicyDecisionPoint`, `Channel`, `MessageRouter` | Host | Section 9 |
| `Doment.Host.HostControl` | Host | The control socket's listener and its request queue (section 10) |
| `Doment.Host.HostEndpoint` | Host | Gains pairing, handshakes, connections, sealing and revocation |
| `Doment.Client.ClientSession`, `PairingClient` | Client | The client side of the handshake, sealing, and `doment pair` |
| `Doment.Platform.Linux.PeerCredentials`, `DirectorySync` | Platform.Linux (new, first built here instead of M4) | The peer uid of a Unix-domain socket (SO_PEERCRED through `GetRawSocketOption`), the process's effective uid, and an fsync of a directory |
| `Doment.Agent`, `Doment.Cli` | executables | Composition and the commands of section 11 |

Every parser of the two new `Doment.Protocol` namespaces never throws and returns a rejection identifier, as the
wire-format-0 parser does. `Doment.Core.Security` is the only code that calls .NET cryptography, apart from
`RandomNumberGenerator`, which `ClientSession` already uses for its session id.

**Threads.** The host's receive thread does pairing, handshakes, opening, routing, revocation and the control
requests (drained from a queue at each 20 ms tick); it seals what it sends with its own `AesGcm` instance per
connection and direction. The session's sender thread seals fragments and Timing with its own instance. On the
client, the main thread and the receive thread each hold their own instance. A direction's packet number is taken
with an interlocked increment, so two threads never use one nonce. The control socket has one accept thread and one
thread per open control connection, at most 4; they only parse, queue and write replies.

## 4. Device identity and key storage (R14)

**Seam** (`Doment.Core.Seams`):

```csharp
public interface IDeviceKeyStore
{
    // Loads the device key, creating it on first run.
    KeyStoreResult Open(out IDeviceKey? key);
}

public enum KeyStoreStatus { Ok, Exposed, Corrupt, Unavailable, Failed }

public readonly record struct KeyStoreResult(KeyStoreStatus Status, string? Path, string? Detail);

public interface IDeviceKey : IDisposable
{
    DeviceId Id { get; }
    ReadOnlyMemory<byte> PublicKey { get; }   // SubjectPublicKeyInfo DER, 91 bytes for P-256
    KeyStoreStatus Sign(ReadOnlySpan<byte> content, Span<byte> signature);  // ECDSA P-256 over SHA-256(content), IEEE P1363, 64 bytes
}
```

No member of either interface returns or writes private key material, so the private key cannot leave the process
through the seam. `Ok` carries a key; every other status carries none, with the file or directory concerned in
`Path` and the cause in `Detail` (for `Failed`, the operating system's error text), which the caller prints. `Failed`
is an input or output error other than those below.

**Device id.** SHA-256 over the SubjectPublicKeyInfo, written in RFC 4648 base32 without padding: 52 characters. The
display form is the first 16 characters in four groups of four joined by `-` (80 bits). Commands accept the full or
display form, with or without dashes, in either case; a shorter prefix is refused as usage. Ids are printed in upper
case.

**`KeyFileStore`** (`Doment.Core.Security`, `[UnsupportedOSPlatform("windows")]`; every call site is guarded by
`OperatingSystem.IsWindows()`, which reports `Unavailable` there until the M7 CNG store):

- The state directory is created with mode 0700 when absent. An existing one with any group or other permission bit
  set gives `Exposed`.
- First run: a P-256 key is generated and written as PKCS#8 PEM to `device-key.pem.<random>.tmp`, created with mode
  0600 (`UnixCreateMode`), flushed to disk, then moved to `device-key.pem` without overwrite; when the move finds the
  file already there, the temporary file is deleted and the existing key is loaded.
- The PEM text is built and read in byte and character arrays that are cleared after use, never in a `string`. The
  agent fsyncs the state directory after creating the key file (`DirectorySync`), so a power loss after a first
  pairing cannot change the host's identity.
- An existing `device-key.pem` with any group or other permission bit gives `Exposed`; one that is not a PEM P-256
  private key, or holds anything but white space around the key block, gives `Corrupt`. A corrupt or exposed key is
  never replaced: the message says that deleting the file creates a new identity, after which every paired device must
  pair again.
- File ownership is not checked: .NET has no portable API that reports a file's owner, so the 0700 directory is the
  guard. In this epic every command runs as the invoking user; the M4 epic that fixes the Linux service account adds
  an owner check through `Doment.Platform.Linux` (section 14).

**State directory.** Each command takes `--state-dir <dir>`. The default is `$XDG_DATA_HOME/doment/agent` for the
agent and `$XDG_DATA_HOME/doment/client` for the client, with `$HOME/.local/share` when `XDG_DATA_HOME` is unset or not
an absolute path; a relative value is ignored with a line on standard error. With no absolute `XDG_DATA_HOME` and no
`HOME` the command fails with the state error of its command and says to pass `--state-dir`. The mode of the directory
is checked after its creation too, so one that another process made meanwhile with wider access is refused. The agent
and the client on one machine have separate identities. The M4 systemd unit passes its own directory. Every test, bench
scenario and harness node passes a `--state-dir` of its own (section 12), so no test reads or writes the defaults.

**Simulated store.** `SimulatedKeyStore` keeps the key in memory, can be seeded for repeatable keys, can be told to
return any status, and exposes its private scalar on the class (not the interface) for the test of A4.

**Contract suite.** `DeviceKeyStoreContract` runs against `SimulatedKeyStore` and `KeyFileStore`: a second `Open`
gives the same id and public key; `Sign` returns `Ok` and its signature verifies with the public key and fails after
one changed byte; a simulated store told to fail signing returns that status and no signature; every status other
than `Ok` carries a path and a detail; the interfaces' members are exactly those above. A failed `Sign` fails the
handshake or pairing it was part of.

## 5. Pairing (R15)

Pairing is numeric comparison with a commitment. Both devices show the same 6-digit code; each user checks the codes
match and accepts. The code is not a secret: a passive observer who captures a pairing can compute it, and gains
nothing from it, because the stored keys are bound to the exchange by signatures and the exchange to ephemeral key
agreement. An active man in the middle must commit to its host nonce before it sees the client's, so the two codes
match with probability 10^-6 per attempt, and each attempt costs the host operator one pairing window (below).

**Messages** (version 1; the header is `D` `M`, version 1, type; integers big-endian; P-256 ephemeral keys are
65-byte uncompressed points; identity keys are 91-byte SubjectPublicKeyInfo; a name is a 1-byte length and its bytes;
every count, length, suite and reason is 1 byte; padding must be zero, and a parser rejects any other byte there):

| Type | Name | Direction | Body |
|---|---|---|---|
| 30 | PairHello | client to host | pairing id (16 random bytes), client identity key, client ephemeral key, name; zero padding to exactly 1,200 bytes |
| 31 | PairCommit | host to client | pairing id, host identity key, host ephemeral key, name, commitment (32) |
| 32 | PairNonce | client to host | pairing id, client nonce (32) |
| 33 | PairReveal | host to client | pairing id, host nonce (32) |
| 34 | PairConfirm | client to host | pairing id, sealed client signature (64 + 16) |
| 35 | PairDone | host to client | pairing id, sealed host signature (64 + 16) |
| 36 | PairRefused | either | pairing id, reason: 1 not accepting pairings, 2 busy, 3 declined, 4 failed |

A name is 1 to 64 bytes of valid UTF-8 with no C0 or C1 control character, no DEL and no Unicode format character
(category Cf, such as a right-to-left override), because a name is printed to terminals; it may hold spaces, so every
output line that carries a name puts it last. A name that fails these rules is cut nowhere: the parser rejects it.
An identity key is accepted only when its first 26 bytes equal the constant P-256 SubjectPublicKeyInfo prefix and
byte 27 is 0x04, so the device id is a function of the point alone and no DER reader sees a peer's bytes; an
ephemeral or identity key that is not a point on P-256 fails the pairing on the client, and on the host makes the
PairHello invalid (Exchange, step 2).

**Values.** `T1` = SHA-256 of PairHello. Commitment = SHA-256(`"doment v1 pair commit"` ‖ `T1` ‖ host identity key ‖
host ephemeral key ‖ host nonce). `T` = SHA-256(PairHello ‖ PairCommit ‖ PairNonce ‖ PairReveal). Code = the first 4
bytes of SHA-256(`"doment v1 pair code"` ‖ `T`) as an unsigned big-endian integer, modulo 1,000,000, shown as two
groups of three digits (`492 817`). Keys: `Z` = the P-256 key agreement of the two ephemeral keys (32 bytes);
`P` = HKDF-Extract(salt `T`, `Z`); the client-to-host and host-to-client key and IV are HKDF-Expand of `P` with
`"doment v1 pair c2h key"` (32), `"doment v1 pair c2h iv"` (12) and the two `h2c` labels; each direction seals one
message with AES-256-GCM, nonce = its IV, associated data = the 20 bytes before the sealed part. The client signs
the content `"doment v1 pair client"` ‖ `T`; the host signs `"doment v1 pair host"` ‖ `T` (`IDeviceKey.Sign` hashes
its content with SHA-256 itself, here and in section 6).

**Exchange.**

1. The client sends PairHello every 200 ms until PairCommit arrives (5 s with no answer: no answer).
2. The host answers only while a pairing window is open (below). The first valid PairHello binds the window to its
   pairing id and source address; the host draws its nonce once and caches PairCommit, and answers a repeat of that
   PairHello with the cached bytes. Any other PairHello gets PairRefused 2 while the window is bound, PairRefused 1
   while no window is open. A PairHello whose client identity key equals the host's own, or whose identity or
   ephemeral key is not a point on P-256, is not valid: it gets PairRefused 4 and the window stays open and unbound,
   with nothing shown to the operator. While the window is unbound the host checks at most 64 PairHellos a second,
   valid ones included, and drops the rest unanswered.
3. The client takes the first PairCommit that parses for its pairing id; after that, a PairCommit with other bytes
   fails the pairing, so the commitment it acts on is the one fixed before its nonce was sent. It draws one client
   nonce only and sends PairNonce every 200 ms until PairReveal; the host caches PairReveal and resends it for a
   repeat of the same PairNonce; a PairNonce with a different nonce fails the pairing.
4. The client checks the commitment (a mismatch fails the pairing) and shows the code; the host shows the code to
   its operator through the control socket. Each side then asks its user.
5. After its user accepts, the client signs and seals PairConfirm once and sends the identical bytes every 200 ms
   (a signature is randomised, so sealing a new one would reuse the nonce). The host verifies the signature (a bad
   one fails the pairing) and, once its operator has accepted, writes the client to its paired list and sends PairDone, cached
   and resent for repeats. The client verifies the host's signature, writes the host to its paired list, and is done.
6. A user who declines sends or causes PairRefused 3; any failure sends PairRefused 4. Both users have 60 s from the
   code being shown; after that the pairing fails.
7. The host keeps a finished pairing's last message (PairDone or PairRefused) for 60 s after its window closes and
   resends it for repeats, so a lost PairDone does not leave the host paired and the client not.
8. A host list that cannot be written fails the pairing: the host sends PairRefused 4 and its `pair` reports the
   file and the cause; nothing is paired. A client list that cannot be written after PairDone leaves the host's entry
   in place (the host never removes an entry on an unauthenticated PairRefused): the client exits 6, naming the file
   and the cause, and says that the host may list this device and that pairing again replaces the entry.

**Pairing window.** `doment-agent pair` opens it for `--timeout` seconds (10 to 600, default 120). One window at a
time. The window closes on the first outcome (paired, declined, failed) and, while no PairHello has bound it, when
it expires; a bound pairing runs to its outcome under the 60-second rule. A second attempt needs a new `pair`. A
device already in the list that pairs again replaces its entry.

## 6. Session handshake (R16)

A SIGMA-I exchange: ephemeral key agreement, identities sealed under handshake keys, a signature over the transcript
by each identity key with a context string per role. R16's "keys derived from the pinned device keys" is read as:
session keys come from an ephemeral key agreement that each side's pinned identity key signs, so no session key
exists unless both pinned keys took part, and a stolen identity key does not open past sessions.

| Type | Name | Direction | Body |
|---|---|---|---|
| 20 | ClientHello | client to host | suite count (1 to 8), suites, client random (32), client ephemeral key, token length (0 or 32), token; zero padding to exactly 1,200 bytes |
| 21 | HostHello | host to client | connection id (4, non-zero, chosen by the host), chosen suite, host random (32), host ephemeral key; then sealed: host identity key and host signature (91 + 64 + 16) |
| 22 | ClientFinish | client to host | connection id; sealed: client identity key and client signature (91 + 64 + 16) |
| 24 | HandshakeRefused | host to client | connection id; sealed: reason 1 not paired |
| 25 | HelloRefused | host to client | reason: 1 no common suite (not authenticated) |
| 26 | Retry | host to client | token (32); sent only under load (rules below) |

Suite 1 is the only suite: P-256 key agreement, ECDSA P-256 with SHA-256, HKDF-SHA256, AES-256-GCM. The host picks
the first suite in the client's list that it supports; the list is inside the signed transcript, so a later suite
cannot be downgraded by tampering with it.

**Key schedule.** `H0` = HostHello up to its sealed part. `Z` = key agreement of the ephemeral keys.
`S` = HKDF-Extract(salt SHA-256(ClientHello ‖ `H0`), `Z`). Handshake keys and IVs: HKDF-Expand of `S` with
`"doment v1 hs h2c key"` (32), `"doment v1 hs h2c iv"` (12) and the two `c2h` labels. The host's sealed part uses
nonce = h2c IV and associated data `H0`; ClientFinish uses nonce = c2h IV and associated data its first 8 bytes;
HandshakeRefused uses the h2c IV with its last byte XORed with 1. The host signs the content
`"doment v1 session host"` ‖ ClientHello ‖ `H0` ‖ host identity key; the client signs `"doment v1 session client"` ‖
ClientHello ‖ HostHello ‖ client identity key (`Sign` hashes the content). Traffic: `M` = HKDF-Extract(salt SHA-256(ClientHello ‖ HostHello ‖ ClientFinish),
`S`); epoch-0 secrets `c2h` and `h2c` = HKDF-Expand(`M`, `"doment v1 c2h"` or `"doment v1 h2c"`, 32). For an epoch
secret `s`: key = HKDF-Expand(`s`, `"doment v1 key"`, 32), IV = HKDF-Expand(`s`, `"doment v1 iv"`, 12), and the next
epoch's secret = HKDF-Expand(`s`, `"doment v1 update"`, 32).

**Rules.**

- The client pins one host key per connection: the paired-hosts entry named by `connect --host <id>`, or else the one
  entry whose recorded address (the address it was paired at) equals the destination. It accepts a HostHello only
  when its host identity key is that entry's key and the signature verifies; with no such entry, several, or another
  key, it sends nothing more and exits 7, printing the destination and the display id of the key it received. As
  today, the client takes datagrams only from the destination address.
- The host checks the client signature, then asks the policy decision point for the device's `Control` channel;
  refused, it sends HandshakeRefused 1, keeps it for 5 s, and resends it for repeats of that ClientFinish.
- The host caches HostHello and resends the identical bytes for a repeat of the same ClientHello from the same
  address: an ECDSA signature is randomised, so sealing a new one under the same handshake nonce would reuse it.
  The client likewise resends its cached ClientFinish.
- A pending handshake becomes at most one connection. When its ClientFinish is accepted, the pending entry is
  removed; a later repeat of that ClientFinish finds no handshake and is dropped, also after the connection closed,
  and a repeat of that ClientHello starts a new handshake with a new host ephemeral key, which the repeater cannot
  finish without the client's identity key. No traffic key is ever used for a second connection.
- Connection ids are random and unique among pending handshakes and live connections; at most 64 connections are
  live; a ClientFinish that would exceed that gets no answer and is counted as dropped. A media session belongs to
  the connection whose sealed Hello opened it.
- The client sends ClientHello every 200 ms, at most 25 times (no HostHello: no answer, exit 4), as it sends Hello
  today. It ignores HelloRefused until its attempts run out, then exits 4 with `no common suite` on standard error,
  since an unauthenticated refusal must not end a connection early.
- The client acts on the first Retry only and keeps both ClientHello variants (without and with the token); a Retry
  does not reset its 25 attempts. It opens a HostHello against the keys of each variant; a HostHello that opens under
  neither is dropped and counted and does not end the connection. Exit 7 applies only to a HostHello that opened.
  The client accepts the first HostHello that opens and verifies; a later HostHello (a late duplicate ClientHello
  makes the host start a second handshake) is dropped and counted.
- The client sends ClientFinish and then its first sealed message (the wire-format-0 Hello), and resends both every
  200 ms until the first sealed datagram from the host arrives.
- At most 64 handshakes are pending, at most 4 from one source address; a pending one is forgotten 5 s after its
  ClientHello; at most 64 new handshakes start per second (token bucket of 64). While 16 or more are pending, the host
  answers a ClientHello without a valid token with `Retry` (type 26: a 32-byte token, an HMAC-SHA256 under a key the
  host draws at start, over the source address and the current 10-second interval) and does no key work for it; the
  client repeats its ClientHello with the token (a ClientHello carries a token length, 0 or 32, and the token before
  its padding), and the host accepts a token of the current or previous interval, compared in constant time
  (`CryptographicOperations.FixedTimeEquals`). Tokens are checked only while 16 or more handshakes are pending. A
  spoofed source never receives a token. A ClientHello beyond the limits is dropped without an answer and counted.
  "Source address" means the address with its port, here and for the per-address limit.
- A connection belongs to the address its ClientHello came from; a datagram for it from any other address is dropped.
- A connection without a media session closes after 3 s with no opened datagram from the client (`client-lost`). A
  connection with a session closes only when its session does, under the walking skeleton's rules unchanged
  (`client-lost` before the worker ends, then End until Bye or `no-bye`).

## 7. Record layer (R16)

**Sealed** (type 23): `D` `M`, version 1, type 23, connection id (4), packet number (8), then the AES-256-GCM
ciphertext and its 16-byte tag; the 16-byte header is the associated data. The plaintext is one wire-format-0
datagram (at most 1,200 bytes) or an inner version-1 message (below), so a sealed datagram is at most 1,232 bytes.

- Packet numbers count from 0 in each direction. Epoch = packet number >> 22: each direction moves to the next epoch
  secret every 4,194,304 packets, below the 2^23-packet confidentiality limit QUIC sets for AES-GCM (RFC 9001, 6.6).
  A sending thread rebuilds its `AesGcm` instance when its packet number enters a new epoch; the receiver keeps the
  keys of the previous, current and next epochs.
- Nonce = the epoch's IV XOR the packet number, right-aligned in 12 bytes.
- Replay window: 1,024 packet numbers below the highest opened one; a duplicate or an older number is dropped before
  opening.
- A failed open is dropped and counted (`failedOpen`). It throws inside .NET (464 bytes), which is accepted: an attacker
  needs a live connection id and the matching address; the M10 threat model (R142) covers the cost. A datagram for a
  live connection from another address is counted as `wrongPeer`, one for no live connection as `unknownConnection`.
- A datagram that is not version 1 (a version-0 datagram in the clear, or one too short or with another magic) is
  dropped and counted as `clear`. A version-1 datagram its parser rejects is counted under its rejection identifier
  as `rejected`, and the `endpoint stop` line prints one count per identifier, as a session's close line does for
  wire format 0. Wire-format-0 parsing, its rejection counters and every wire-format-0 rule apply to the plaintext of
  a sealed datagram unchanged.
- A resent sealed message (the client's Hello until Accept, an End until Bye) is sealed again with a new packet
  number each time, never resent as the same bytes, which the replay window would drop.

**Inner version-1 messages** (sealed only, host to client): `Closed` (type 40, reason 1 revoked) and `Denied`
(type 41, the channel number of section 9). The host drops an inner version-1 message from a client and counts it
under `rejected`.

## 8. Paired lists and revocation (R17)

The agent keeps `paired-devices.json` and the client `paired-hosts.json` in their state directories, mode 0600,
replaced atomically (written to a temporary file with mode 0600, flushed, renamed over). The format:

```json
{"schema":"doment-paired/1","devices":[{"id":"<52 characters>","name":"laptop","publicKey":"<base64 SPKI>","pairedAt":"2026-12-03T10:00:00Z","address":"192.168.1.20:47990"}]}
```

`address` is present in the client's list only: the address the host was paired at, which section 6 pins against.

Written with `Utf8JsonWriter` and read with `Utf8JsonReader`. A file that does not parse, an id that is not the hash
of its key, or a repeated id is `Corrupt`: the command stops with its state error rather than starting with an empty
list; its message names the file and the failing entry, and says that removing the file un-pairs every device. Group
or other permission bits give `Exposed`. M12 adds capabilities under a new schema version. Every read-modify-write
of a list holds the directory's lock (`agent.lock` or `client.lock`, opened with `FileShare.None`, retried for up to
2 s), so two writers never lose each other's entries. The agent fsyncs the state directory after each rename
(`Doment.Platform.Linux.DirectorySync`), so a revocation survives a power loss; the client does not, and a power loss
just after `doment pair` may lose that pairing.

**Revoke.** `doment-agent devices revoke <id>` removes the device from the list. With the agent running, the request
goes over the control socket; the receive thread writes the list, tells the policy decision point, and for every
connection of that device sends `Closed` 1 three times, closes its session with end `revoked`, and discards its keys.
The reply names the number of sessions ended. If the list cannot be written, the device is still removed from the
policy decision point and its sessions still end, and the reply names the file and the cause; the command exits 1,
since the revocation will not survive a restart. With no agent running, the command edits the file itself under the
agent's lock (section 10).

**Client side.** `doment hosts` lists the paired hosts and `doment hosts remove <id>` removes one (section 11); a
removed host's key is no longer accepted.

The client, on `Closed` 1, ends at once with its refused exit. Should all three be lost, its 3-second stall rule ends
it; either way the session is over within 5 s.

## 9. Policy decision point (R18)

```csharp
public enum Channel : byte { Control = 1, Video, Audio, Input, Clipboard, Files, Terminal, Power }
public enum Decision { Allow, NotPaired, Denied }
```

`PolicyDecisionPoint.Authorize(DeviceId, Channel)` is the only authorisation in the host. Today a paired device is
allowed every channel; its constructor takes the capability source (a function from device and channel to allowed),
which today allows every channel to a paired device and which a test replaces; M12 supplies per-device capabilities
through it. `Denied` is a paired device refused a channel. It answers `Authorize` and is told of changes
through `Add(DeviceId)` and `Remove(DeviceId)`; ending a revoked device's connections is the endpoint's revoke handler
(section 8).

`MessageRouter` holds the one table from each inner message type a client may send to the channel it belongs to:
`Hello` to `Video`; `Keepalive`, `Probe` and `Bye` to `Control`. The endpoint hands every opened client datagram to
the router, which asks the policy decision point before calling the type's handler; the endpoint has no other
dispatch. A refused `Video` entry gets `Denied` with the channel; a refused `Control` entry sends `Closed` 1 and closes
the connection with end `revoked`. The handshake's admission is the `Control` check of section 6.

The table is public as `MessageRouter.EntryPoints`, beside `MessageRouter.HostSent`, the types only the host sends.
The R18 test walks every value of `MessageType` (and of the inner version-1 types) and requires each to be in exactly
one of the two; for every `Channel` value it runs a decision point that refuses only
that channel and checks that every entry point mapped to it is refused without its handler running, and that a
channel with no entry point yet (audio, input, clipboard, files, terminal, power) has none. A later epic that adds a
message type therefore fails the test until the type is in the table.

Pairing and the control socket are not channels of a paired device: pairing is gated by the operator's window, the
control socket by local access (section 10).

## 10. Control socket

`HostControl` listens on `control.sock` in the agent's state directory: the socket file is created with mode 0600
inside the 0700 directory, and an accepted connection is kept only when its peer's uid (SO_PEERCRED, through
`Doment.Platform.Linux.PeerCredentials`) is 0 or the agent's own effective uid; any other is closed at once and
logged. `Doment.Agent` references `Doment.Platform.Linux` and passes that check to `HostControl`.

Frames are a 2-byte length (1 to 4,096), a type and a body, written and parsed in `Doment.Protocol.Control`. The agent
closes a control connection on any malformed frame. Requests: `OpenPairing` (seconds), `PairingAnswer` (accept or
decline), `ListDevices`, `Revoke` (the id as typed; the agent resolves the display or full form). Replies and events:
`PairingWaiting`, `PairingRequest` (name, id, code), `PairingResult` (paired, declined here, declined there, failed,
expired, window already open, or list not written with the path and the cause), one `Device` frame per paired device
followed by `DeviceListEnd`, and `RevokeResult` (revoked with the number of sessions ended, revoked but list not
written with the path and the cause, no such device, or more than one matches). A fifth concurrent control connection
is closed at once. A control connection that closes while
its pairing window is open closes the window, and a pending pairing fails.

The socket path must fit `sun_path`: a `control.sock` path longer than 107 bytes stops `listen` with exit 3 and
`control socket path <path> is longer than 107 bytes`.

`listen` holds `agent.lock` in the state directory, opened with `FileShare.None`, for its whole run; a second `listen`
on the same directory stops with its state error. A stale `control.sock` (none listening) is removed at start.
`devices` and `devices revoke` use the socket when the agent answers; otherwise they take the lock themselves, retry
for up to 2 s while it is held, and read or write the list file directly.

## 11. Commands

All of these exist in simulation builds only, like `listen` and `connect`; a release build keeps its usage line and
exit 2. Media transport lifts the restriction for all of them together, except `--yes`. The simulation usage lines
become:

```
usage: doment-agent [--version | --help] | listen --port <n> [--bind <ipv4>] [--encode-ms <n>] [--state-dir <dir>]
       | pair [--timeout <s>] [--yes] [--state-dir <dir>] | devices [revoke <id>] [--state-dir <dir>]
usage: doment [--version | --help] | connect <ipv4>:<port> [options] [--host <id>] [--state-dir <dir>]
       | pair <ipv4>:<port> [--name <text>] [--yes] [--state-dir <dir>] | hosts [remove <id>] [--state-dir <dir>]
```

where `[options]` stands for the existing options of `connect`, written out as today.

**`doment-agent listen`** gains `--state-dir <dir>` and `--name <text>` (default: the machine name). A default name
is cut to at most 64 bytes on a UTF-8 character boundary and has any character the name rules refuse removed; a
`--name` that breaks the rules is a usage error, on `listen` and on `doment pair` alike. Before `listening <addr>:<port>` it prints
`device <display id> <name>` on standard error. New exit 3: the state directory, the device key, the paired list, the
lock or the control socket cannot be used; the message names the path and the cause. Each connection prints one open
line and one close line on standard error:
`connection <id hex> open peer <addr:port> device <display id>` and
`connection <id hex> close peer <addr:port> device <display id> opened <n> failedOpen <n> replayed <n> denied <n> end <bye|no-bye|client-lost|revoked|stopped>`.
A connection closes with its session, taking the session's end value, on revocation, after 3 s without a datagram
from the client (`client-lost`), and when the agent stops. The close line also carries `wrongPeer <n>`, after
`replayed`. A handshake that does not become a connection prints
`handshake <refused|failed|expired> peer <addr:port> device <display id or -> reason <not-paired|bad-signature|open-failed|timeout>`,
at most one line per second per kind with a count of the lines held back; handshakes dropped by the limits are counted
and printed as `handshakes dropped <n>` at most once per second while it rises. When `listen` stops it prints
`endpoint stop clear <n> unknownConnection <n> handshakesDropped <n>`.
The session open and close lines of the walking skeleton are unchanged, with the new end value `revoked`. Pairing
prints `paired <display id> <name>` and revocation `revoked <display id> sessions <n> <name>`.

**`doment-agent pair [--state-dir <dir>] [--timeout <10-600>] [--yes]`** prints on standard output
`waiting for a device (<n> s)`, then `<display id> <name> wants to pair`, `code: <ddd ddd>` and the prompt
`accept? [y/N] `, reading one line from standard input (`y` or `yes` in any case accepts), then
`paired <display id> <name>`. Exit 0 paired, 1 no agent answers on the state directory, 2 usage, 3 declined here,
4 the window expired with no request, 5 another window is open, 6 failed (declined on the other device, commitment or
signature failure, 60 s passed after the code was shown, or the list not written). Exit 1 also covers a state
directory it cannot use.

**`doment-agent devices [--state-dir <dir>]`** prints one line per paired device,
`<display id> paired <yyyy-mm-ddThh:mm:ssZ> <name>`; exit 0, 1 state error, 2 usage.
**`doment-agent devices revoke <id> [--state-dir <dir>]`** prints `revoked <display id> sessions <n> <name>`; exit 0,
1 state error or list not written, 2 usage, 4 no device, or more than one, matches.

**`doment pair <ipv4>:<port> [--name <text>] [--state-dir <dir>] [--yes]`** (name default: the
machine name, under the rules given for `listen`) prints `host <display id> <name>`, `code: <ddd ddd>`, the prompt, then
`paired <display id> <name>`. Exit 0 paired, 2 usage, 9 state error, 4 no answer, 5 the host is not accepting
pairings or is busy with another, 3 declined here, 6 failed.

**`doment connect`** gains `--host <id>`, `--state-dir <dir>` and three exit codes, checked in this order: 2 usage,
9 state error (before anything is sent), 6, 4, 7 the host is not trusted (no single pinned entry for the destination,
another key, or a signature that fails; section 6), 8 refused (HandshakeRefused, `Denied` for video, or `Closed`
revoked, also after frames arrived), 5, 3, 1, 0. The JSON summary line is unchanged.

**`doment hosts [--state-dir <dir>]`** prints one line per paired host,
`<display id> <address> paired <yyyy-mm-ddThh:mm:ssZ> <name>`; exit 0, 2 usage, 9 state error.
**`doment hosts remove <id> [--state-dir <dir>]`** prints `removed <display id> <name>`; exit 0, 2 usage, 9 state
error, 4 no host, or more than one, matches.

**`--yes`** answers the prompt with yes after printing the code and the prompt.

## 12. The walking skeleton, the bench and the harness

- Host and client run every session through the handshake and seal every datagram after it. The M1 suites pass after
  exactly these changes: a test that plays a raw host or raw client performs a real handshake with simulated keys and
  seals and opens through `Doment.Core.Security`; a process test pairs first; the usage-line assertions in
  `tests/Doment.EndToEnd.Tests/AgentProcessTests.cs`, `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs` and
  `tests/build/walking-skeleton.acceptance.sh` take the lines of section 11; every process test and scenario passes
  a `--state-dir` of its own. No assertion about frames, fragments, timing, reports, rejection counters or the
  existing exit codes changes. These files change, and no other M1 test file:
  - `tests/build/repository-build.acceptance.sh` and `tests/build/repository-build-nativeaot.acceptance.sh`: their
    pinned project set, references and linux project list gain `Doment.Platform.Linux` (referenced by
    `Doment.Agent`) and `Doment.Platform.Linux.Tests`;
  - `tests/build/measurement-harness.acceptance.sh`: its inline scenario's agent passes `--state-dir st`;
  - `tests/build/walking-skeleton.acceptance.sh` and `tests/build/walking-skeleton.qa.acceptance.sh`: usage lines,
    and pairing before their `connect`;
  - `tests/build/measurement-harness.qa.acceptance.sh`, where it starts an agent or a client: `--state-dir` and
    pairing;
  - `tests/Doment.EndToEnd.Tests/HarnessScenarioTests.cs`: the scenario it builds in code (Attribution) pairs first
    as `clean.json` does;
  - the C# suites that play a raw peer (`HostEndpointTests`, `ClientSessionTests`, `SessionPairTests` and the
    measurement-harness and walking-skeleton acceptance classes of the Host, Client and Protocol test projects), as
    the first sentence says.
- State directories: each process test uses a fresh directory under the test's temporary directory, and each bench
  node a short relative one in its working directory (`--state-dir st`), so concurrent jobs of one user never share
  `agent.lock` and the `control.sock` path stays under 108 bytes. The end-to-end module checks that a run leaves
  `$HOME/.local/share/doment` and `$XDG_DATA_HOME/doment` as they were.
- `tools/harness/clean.json` and `offset.json`: the agent node starts a retrying `doment-agent pair --yes` in the
  background and then execs `listen`; the client node waits for the agent's `waiting for a device` line, runs `doment pair --yes` and
  then `doment connect` as before; both nodes pass `--state-dir st`. `HarnessScenarioTests` and
  `tests/build/measurement-harness.acceptance.sh` load these files as before.

## 13. Build rule DOMENT034

The handed rule: the build rejects, inside `Doment.Protocol`, the pointer-arithmetic library calls that need no
`unsafe` keyword, with no analyzer package and no build-only project reference. `DomentPortableAssemblyCheck` gains a
finding for the assembly of `Doment.Protocol` only: a TypeRef to `System.Runtime.CompilerServices.Unsafe`,
`System.Runtime.InteropServices.MemoryMarshal`, `Marshal`, `NativeMemory` or `CollectionsMarshal`, or a MemberRef
to a member named `LoadUnsafe`, `StoreUnsafe`, `LoadAligned`, `StoreAligned`, `LoadAlignedNonTemporal` or
`StoreAlignedNonTemporal` on `System.Numerics.Vector`, `Vector<T>` or `System.Runtime.Intrinsics.Vector64`,
`Vector128`, `Vector256` or `Vector512`, fails with
`DOMENT034 Doment.Protocol references <type or member> (directly, or through code the compiler generates for a
collection expression or a params span call); code that parses unauthenticated input stays safe`. Compiler-generated
references count: a collection expression assigned to a `List<T>` emits `CollectionsMarshal`, and one of non-constant
elements assigned to a span, or a call that binds to a `params ReadOnlySpan<T>` overload, can emit `Unsafe` or
`MemoryMarshal` (known compiler behaviour, not run here; the plan's DOMENT034 task confirms which constructs do). Such
code in `Doment.Protocol` is written another way (an array, an explicit loop), and the check stays strict. A target
gives the same error when the project sets `AllowUnsafeBlocks` to true. The assembly also fails when its module carries
`System.Security.UnverifiableCodeAttribute`, which the compiler emits when unsafe code is allowed; the plan's DOMENT034
task looks for a project setting other than `AllowUnsafeBlocks` that turns unsafe code on, and a fixture uses it to
reach the attribute check; if there is none, the attribute check is dropped, since code no fixture can reach is not
kept, and the plan records why. `tests/build/run.sh` gains a fixture for each banned type, one for a banned
`Vector128` member, one for a collection expression that emits a banned type, and one for `AllowUnsafeBlocks`.

## 14. Tests, gates and the architecture record

Tests sit in the existing test projects, plus `tests/Doment.Platform.Linux.Tests` (linux) for `PeerCredentials` and
`DirectorySync`; the new parsers get parser tests and a seeded random run; the key file store gets Linux tests in
`Doment.Core.Tests`; the handshake, pairing, record layer and policy point get in-process tests over
`SimulatedDatagramNetwork`; the commands get process tests in `Doment.EndToEnd.Tests`, whose raw peers use
`KeyFileStore` in the test's temporary directory (that module references `Doment.Core` already). Behaviour is
tested in-process where it can be; process tests cover the command surface (A32). The gates of
`docs/dforge/gates.md` apply unchanged; this change touches build files (`build/`, `tools/harness/`), so gate 5 runs.

**`docs/architecture.md`** changes in the same change:

- Module map and Solution: `Doment.Core` holds device identity, the key schedule, pairing, the handshake, the record
  layer and the Unix key file store; `Doment.Platform.Linux` is first built in M2 and holds socket peer credentials
  and directory sync (the key file moves to Core); `Doment.Agent` references `Doment.Platform.Linux` from M2; the
  solution gains `Doment.Platform.Linux` and `tests/Doment.Platform.Linux.Tests`.
- Walking skeleton: "Nothing is authenticated" and "no datagram exceeds 1,200" are replaced by the handshake and the
  1,232-byte sealed datagram; its commands' options and exit codes take section 11's.
- The diagnostics table gains DOMENT034.
- Platform seams and build order: a row for device key storage (`IDeviceKeyStore`; host service and client; declared
  in M2 here; first implementations the Unix key file store, M2, and a non-exportable CNG key, M7), and an exception
  to "portable projects call no operating-system-specific API": .NET's Unix file-mode APIs, at call sites guarded by
  `OperatingSystem.IsWindows()`, for the key file store and the paired lists.
- Process model: the control socket and its access rule.
- A section "Device identity, pairing and encrypted sessions" recording sections 4 to 11 in brief.
- Rules handed to later epics: the rule this epic met is removed, and these are added:
  - *Media transport:* its format carries the sealed envelope (connection id, packet number, tag) within 1,200 bytes
    in all (R19); it lifts the simulation-only restriction on `pair` and `devices` with `listen` and `connect`, while
    `--yes` stays simulation-only.
  - *The epic that adds a post-quantum suite:* the client lists every suite it supports in ClientHello, and never
    retries with fewer suites after an unauthenticated refusal. An ML-KEM-768 key share (1,184 bytes) and ciphertext
    (1,088 bytes) fit neither one-datagram handshake message, so that epic adds handshake fragmentation and limits the
    host's reply to a multiple of the bytes the client sent.
  - *Self-hosted server and Encrypted relay (M3):* the relay routes on the connection id and never sees keys; pairing
    through the server keeps the code confirmation on a device that is already trusted (R33).
  - *Host service and session agent (M7):* a non-exportable CNG key behind `IDeviceKeyStore`, and the control
    endpoint as a named pipe whose access control admits SYSTEM and administrators only.
  - *Linux headless agent (M4):* once the service account is fixed, the key file store and the paired lists also
    check that the state directory and its files are owned by that account, through `Doment.Platform.Linux`.
  - *Statistics and diagnostics (R30):* a diagnostic bundle never includes `device-key.pem` or a paired list's keys.
  - *Permissions, consent and audit (M12):* capabilities are the policy decision point's input and the paired list's
    next schema version.

## Acceptance

A1. [test, high] On first run with an empty state directory, `listen` and `doment pair` each create `device-key.pem` with mode 0600 inside a directory with mode 0700, and a second run reports the same device id.
A2. [test, neg, high] A state directory or `device-key.pem` with any group or other permission bit, or a `device-key.pem` that is not a PEM P-256 private key, stops `listen` with exit 3 and `doment connect` with exit 9, names the path, and leaves the file unchanged.
A3. [test, high] `DeviceKeyStoreContract` passes against `SimulatedKeyStore` and `KeyFileStore`: the same id and key on a second `Open`, signatures that verify and fail after a changed byte, and interfaces with exactly the members of section 4.
A4. [test, neg, high] No datagram sent by either side during a pairing and a 10-second session, and no control-socket frame, contains the 32-byte private scalar of either device key.
A5. [test, high] `doment-agent pair` and `doment pair`, both answered `y`, both print the same `code:` line and exit 0, and each device then appears in the other's paired list with its name and id.
A6. [test, neg, high] When either user declines, neither side adds the other: the decliner exits 3, the other side exits 6, and both lists are unchanged.
A7. [test, neg, high] In 1,000 seeded runs of a simulated man in the middle that substitutes its own identity and ephemeral keys in both directions, the two codes shown never match; a host nonce that does not match its commitment fails the pairing on the client; and a man in the middle that sends the client a second PairCommit after seeing its PairNonce fails the pairing on the client. An identical PairCommit delivered twice still pairs.
A8. [test, neg, high] A replay of every datagram of a captured completed pairing to the host, with a pairing window open, pairs nothing.
A9. [test, neg, high] A PairHello sent while no pairing window is open gets PairRefused 1 and adds nothing; a second client's PairHello while a window is bound gets PairRefused 2; after any outcome the window is closed.
A10. [test, neg, high] A PairHello whose client identity key equals the host's own key gets PairRefused 4, adds nothing and leaves the window open for another client; a pairing whose PairConfirm signature does not verify fails and adds nothing.
A11. [test, neg, high] A name with a control character, a Unicode format character or invalid UTF-8, a name over 64 bytes, an identity key without the P-256 SubjectPublicKeyInfo prefix, and an ephemeral key that is not a point on P-256 are each refused in pairing, and an invalid point or identity key in ClientHello, HostHello or ClientFinish fails that handshake, each without an exception escaping; a `--name` that breaks the rules is a usage error.
A12. [test, high] Every parser of `Doment.Protocol.Secure` and `Doment.Protocol.Control` returns a rejection identifier, never throws, on a seeded run of 1,000,000 random and mutated inputs per parser, and accepts every message its writer produces.
A13. [test, high] After a paired client connects, every datagram either side sends, captured on the network, is a ClientHello, HostHello, ClientFinish or Sealed datagram; no wire-format-0 message type appears in the clear.
A14. [test, neg, high] `doment connect` exits 7, prints the destination and the received key's display id, and sends no datagram after HostHello when: the host's key is not in its paired-hosts list; a second paired host answers on the first host's recorded address; `--host` names an id with no entry; or the HostHello signature does not verify. With `--host` naming the second host, the same connection succeeds.
A15. [test, neg, high] A client unknown to the host, or revoked, gets HandshakeRefused and `doment connect` exits 8 without receiving a frame.
A16. [test, neg, high] A sealed datagram with one changed byte, a replayed sealed datagram, a sealed datagram from another source address, one for no live connection, and a wire-format-0 datagram in the clear are each dropped and counted in its own counter (`failedOpen`, `replayed`, `wrongPeer`, `unknownConnection`, `clear`), and the session continues.
A17. [test, high] A record stream started 10 packets before an epoch boundary crosses it in both directions with every packet opened once, also when two threads seal in one direction across the boundary, and both sides then use the next epoch's key.
A18. [test, high] Two threads sealing in one direction never produce the same packet number in 1,000,000 seals.
A19. [test, high] With the handshake and sealing in place, the host's sender and receive threads and the client's main, receive and present threads still allocate 0 bytes at steady state (the existing `SteadyAllocatedBytes` tests).
A20. [test, high] The host resends byte-identical HostHello, HandshakeRefused, PairCommit, PairReveal and PairDone for a repeated request, and the client byte-identical ClientFinish and PairConfirm.
A21. [test, neg, high] More than 64 ClientHello datagrams within one second, from distinct addresses, start at most 64 handshakes and the rest are counted as dropped; with 16 or more pending, a ClientHello without a token gets `Retry` and no key work, the same client's repeat with the token completes, and a token for another address or older than the previous 10-second interval is refused; a fifth pending ClientHello from one address is dropped.
A22. [test, high] `doment-agent devices revoke <id>` during a streaming session makes the agent print the session's close line with end `revoked` and `doment connect` exit 8, both within 5 s of the revoke command starting; the device is no longer listed.
A23. [test, high] `devices revoke` with no agent running removes the device from the file; the next `listen` refuses that device's handshake.
A24. [test, high] `MessageRouter.EntryPoints` holds every wire-format-0 type a client sends exactly once; for each `Channel` value a decision point refusing only that channel refuses every entry point mapped to it without running its handler; audio, input, clipboard, files, terminal and power have no entry point.
A25. [test, neg, high] Over `SimulatedDatagramNetwork`, a `HostEndpoint` whose decision point refuses `Video` answers a paired client's Hello with `Denied`, its Hello handler does not run, no frame is sent, and `ClientSession` returns exit code 8.
A26. [test, neg, high] A control-socket connection whose peer uid is neither 0 nor the agent's effective uid is closed before any frame is read; `control.sock` has mode 0600.
A27. [test, high] A second `listen` on a state directory in use exits 3; a second `doment-agent pair` while a window is open exits 5.
A28. [test, high] `doment-agent devices` lists each paired device as `<display id> paired <timestamp> <name>`; a revoke with an id matching no device exits 4; a unit test of the id matcher shows a prefix matching two entries is refused.
A29. [test, high] The build fails with DOMENT034 for a `Doment.Protocol` that references each of `Unsafe`, `MemoryMarshal`, `Marshal`, `NativeMemory` and `CollectionsMarshal`, one that calls `Vector128.LoadUnsafe`, and one that sets `AllowUnsafeBlocks` to true; the repository builds clean.
A30. [test, high] The M1 suites pass with only the changes section 12 lists, and `tools/harness.sh run clean` exits 0 with a report whose delivery meets the bar it met before this epic.
A31. [test, high] `--yes` exists on both `pair` commands in simulation builds only; a release build of either executable prints its usage line and exits 2 for `pair`, `devices`, `hosts` and `--yes`.
A32. [demo, high] `dotnet test --project tests/Doment.EndToEnd.Tests -c Release` stays within 240 s on this host, and CI's one-module test step within `build/check.sh`'s 1,500 s stop: new behaviour is tested in-process, the process tests pair once per test class, and the plan's first task measures the module's time (Decision 9).
A33. [demo, high] `docs/architecture.md` records the changes section 14 lists, and the register rows R14 to R18 cite the statements above.
A34. [test, high] When the HandshakeRefused for a revoked client is dropped once, the client's repeated ClientFinish gets it again and `doment connect` exits 8, not 4; when the PairDone is dropped after the host's window closed, the client's repeated PairConfirm gets it again and both sides end paired.
A35. [test, neg, high] With a directory standing in the place of `paired-devices.json` (so the rename fails for any user, root included), a pairing ends with PairRefused 4 on both sides and nothing in the host's list; a revoke still ends the device's sessions and refuses its next handshake, prints the file and the cause, and exits 1.
A36. [test, high] `doment hosts` lists each paired host with its address; after `doment hosts remove <id>`, `connect` to that host exits 7; two `doment pair` runs at once against two hosts leave both hosts in the list.
A37. [test, neg, high] A test run of `Doment.EndToEnd.Tests` leaves `$HOME/.local/share/doment` and `$XDG_DATA_HOME/doment` as they were, and a state directory whose `control.sock` path exceeds 107 bytes stops `listen` with exit 3 and the message of section 10.
A38. [test, high] `listen` prints a `handshake refused` line naming a refused device's display id and `not-paired`, and its stop line carries the `clear`, `unknownConnection` and `handshakesDropped` counts.
A39. [test, neg, high] Replaying every datagram a client sent in a captured session, both while that connection is live and after it closed, opens no connection and no media session, and the host seals nothing under that session's keys again.
A40. [test, neg, high] A paired list that does not parse, holds an id that is not the hash of its key, repeats an id, or has group or other permission bits stops `listen` with exit 3 and `doment connect` with exit 9, naming the file.
A41. [test, neg, high] An injected HelloRefused does not end `doment connect` while the host answers; with no HostHello, `connect` exits 4 after 25 ClientHello with `no common suite` on standard error.
A42. [test, high] `doment pair` exits 4 when nothing answers within 5 s, and 5 on PairRefused 1 (no window) and on PairRefused 2 (another pairing bound).

## Riskiest assumption

That sealing every datagram keeps the steady-state media path free of allocations and within its time budget. Evidence:
the 2026-12-03 probe (section 2) measured 0 bytes allocated by `AesGcm` encrypt and decrypt with a reused instance and
spans over two 100,000-pair windows after warm-up, at 680,000 to 780,000 pairs per second on one thread, far above the
roughly 10,000 to 20,000 datagrams per second of a 1440p 120 Hz stream. What the probe does not cover, epoch changes
and two threads sealing, allocates once per 4,194,304 packets by design. A19 verifies it in the real paths.

## Critic findings

From `dforge:judge-opus`, report `.dforge/critic-2026-12-03-device-identity-sessions-design-report.md`: 0 Blocker,
2 High, 11 Medium, 5 Nit; all fixed in the spec.

- [High, fixed] The client accepted any paired host at any address. Section 6 now pins one entry per connection
  (`--host <id>` or the address recorded at pairing), the client list records `address`, A14 tests a second paired
  host answering on the first's address.
- [High, fixed] Tests and scenarios shared the default state directory. Section 12 gives every process test and bench
  node its own `--state-dir`; A37 checks the home directory is untouched.
- [Medium, fixed] Lost HandshakeRefused, lost PairDone after the window closed, HelloRefused and the ClientHello
  cadence: sections 5 and 6; A34.
- [Medium, fixed] Failed list writes and power loss after a revoke: sections 5 and 8 (agent fsyncs the directory);
  A35.
- [Medium, fixed] Spoofed ClientHello floods: per-address limit and a `Retry` token under load (section 6); A21.
- [Medium, fixed] Unlogged handshake outcomes and missing counters: section 11's `handshake` and `endpoint stop`
  lines, `wrongPeer`, `unknownConnection`; A16, A38.
- [Medium, fixed] `Open` returned only a status: `KeyStoreResult` carries the path and the cause (section 4).
- [Medium, fixed] M1 usage-line assertions must change: listed in section 12, new lines in section 11.
- [Medium, fixed] The 108-byte `sun_path` limit: section 10; A37.
- [Medium, fixed] `Vector*.LoadUnsafe` and similar escaped DOMENT034: banned members added (section 13); A29.
- [Medium, fixed] No lock on the client's list: `client.lock` around every read-modify-write (section 8); A36.
- [Medium, fixed] A post-quantum share does not fit one datagram: Decision 4 and the handed rule (section 14).
- [Medium, fixed] The client could not withdraw a host: `doment hosts` and `doment hosts remove` (section 11); A36.
- [Nit, fixed] `RandomNumberGenerator` in `ClientSession` exempted (section 3).
- [Nit, fixed] The revocation event replaced by `Add` and `Remove` on the policy decision point (section 9).
- [Nit, fixed] R16's reading stated (section 6).
- [Nit, fixed] DOMENT034 also checks `UnverifiableCodeAttribute` (section 13).
- [Nit, fixed] A corrupt list's message names the entry and the recovery (section 8).

## Review rulings

From `dforge:judge-fable`, round 1, report `.dforge/spec-review-2026-12-03-device-identity-sessions-design-1-report.md`
(34 rulings, 1 undecided, 2 High open before this revision). Applied:

- R14-R18 and register rows 6 and 7 met once F1, F2, F9 and F15 are applied — applied.
- Decisions 1-8 not contradicted; the 1,232-byte datagram is arithmetically right — stands.
- Recorded architecture changes stand; F5, F8 and F21 applied.
- Cryptography that stands (commitment order, context strings, transcript binding, sealed identities, suite list, per-thread `AesGcm`, epochs, caches, Retry) — stands.
- Critic answers hold except High 2 outside the end-to-end module — fixed by F13.
- A31 — stands; `Q:` removed, rated high.
- F1 the client binds to the first PairCommit — section 5 step 3; A7.
- F2 one connection per handshake — section 6; A39.
- F3 PairConfirm sealed once and resent — section 5 step 5; A20.
- F4 Retry and a HostHello that does not open — section 6.
- F5 connection idle rule — section 6, last rule.
- F6 field widths and zero padding — section 5 Messages, applying to section 6.
- F7 identity key prefix check — section 5; A11.
- F8 `Sign` returns a status — section 4.
- F9 `Denied`, the capability source, `HostSent` and the walk over `MessageType` — section 9.
- F10 A25 in-process — A25.
- F11 client list write failure keeps the host's entry — section 5 step 8; A35.
- F12 control frames — section 10.
- F13 the pinned suites named — section 12.
- F14 compiler-generated references count — section 13.
- F15 owner check handed to M4 — sections 4 and 14.
- F16 `clear` and `rejected` — section 7.
- F17 acceptance gaps — A11, A17, A40, A41, A42.
- F18 A22 timed from the command's start — A22.
- F19 A28's ambiguity via a matcher unit test — A28.
- F20 unwritable list made with a directory — A35.
- F21 architecture record edits — section 14.
- F22 test homes — section 14.
- F23 host name source — section 11.
- F24 small definitions — sections 4, 6, 7, 10, 11.
- F25 key hygiene — section 4.
- F26 names: format characters refused, name printed last — sections 5 and 11.
- F27 attribute-check fixture or removal — section 13.
- F28 A32 as a demo measured on CI's one-module step — A32.
- A32 undecided — asked at the spec review; answered "Keep 240 s, test in-process" (Decision 9).

Round 2, report `.dforge/spec-review-2026-12-03-device-identity-sessions-design-2-report.md` (2 rulings, 0 undecided,
0 open):

- F1 — closed.
- F2 — closed.
- Medium, a second valid HostHello — the client accepts the first and drops later ones (section 6).
- Nit, an identical PairCommit twice — added to A7.
