# Device identity, pairing and encrypted sessions Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: dforge:executing-plans. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Every doment device gets a P-256 identity kept behind a key storage seam, two devices pair once by comparing a 6-digit code, every walking-skeleton session runs over a mutually authenticated SIGMA-I handshake with AES-256-GCM sealed datagrams, and the host authorises every channel in one policy decision point and can revoke a device at any time.

**Architecture:** `Doment.Protocol.Secure` and `Doment.Protocol.Control` hold the version-1 and control-socket formats (safe code, parsers never throw; DOMENT034 enforces it). `Doment.Core.Security` holds every cryptographic step: device ids, the Unix key file store, paired lists, the pairing and handshake state machines, and the record layer. `Doment.Host` gains the policy decision point, the message router, handshakes, connections, sealing, the pairing window, revocation and the control socket; `Doment.Client` gains the client handshake, sealing and `PairingClient`. `Doment.Platform.Linux` (new) supplies peer credentials and directory fsync to the agent. Until Task 22 the host's sessions may still run in the clear behind a transitional flag, so every task leaves the C# suites green; Task 22 removes it. The build suites' usage lines move with the commands (Tasks 18 and 19); the build suites that run `connect` (`walking-skeleton` and `measurement-harness`) are red only between Task 22, which makes `connect` require pairing, and Task 23, which follows it at once.

**Tech Stack:** C# on .NET 10 (SDK 10.0.404), `System.Security.Cryptography` (`ECDiffieHellman`, `ECDsa` on P-256, `HKDF`, `AesGcm`, `HMACSHA256`, `RandomNumberGenerator`, `CryptographicOperations`), `System.Text.Json` `Utf8JsonWriter`/`Utf8JsonReader`, Unix-domain sockets (`System.Net.Sockets`), `LibraryImport` in `Doment.Platform.Linux`, xUnit v3 on Microsoft Testing Platform, bash, the network test bench and the measurement harness.

**Spec:** docs/dforge/specs/2026-12-03-device-identity-sessions-design.md

**Execution:** inline — `claude --model opus --effort high` — the highest task total is 8 (risk-3 tasks), and the floor row for 6 to 8 is opus/high

**Parallelism:** sequential — inline execution

**Task check:** none — full suite every 3 tasks

**Integration check:** `bash build/check.sh && bash build/ci.sh acceptance`

**CI:** `.github/workflows/ci.yml` — platforms: self-hosted doment-linux — local: `bash build/ci.sh check`; `bash build/ci.sh acceptance` — uncovered: none

**Worktree setup:** `bash tools/framework.sh sync && dotnet tool restore`

**Plan review:** 2026-12-03 — dforge:judge-opus — executability 15 / coherence 12 / coverage 17 / assumptions 13 (round 2)

## Global Constraints

- Every project targets `net10.0`, inherits `build/Doment.Conventions.props` (warnings as errors, `latest-recommended` analysis, code style in the build) and passes the CSharpier format check (`dotnet csharpier format <files>` before committing). No new package; no new row in `docs/third-party-exceptions.md`.
- No `ProjectReference` beyond these additions: `Doment.Agent` references `Doment.Platform.Linux` (Task 6); `Doment.Platform.Linux` references `Doment.Core`; `tests/Doment.Platform.Linux.Tests` references `Doment.Platform.Linux`; `tests/Doment.Core.Tests` references `Doment.Simulation` (Task 6, for `SimulatedKeyStore` and `ManualClock` in the Core security tests). Test projects copy `tests/Doment.Core.Tests/Doment.Core.Tests.csproj`.
- `Doment.Protocol` is safe code: no `unsafe`, no native calls, no `Unsafe`, `MemoryMarshal`, `Marshal`, `NativeMemory`, `CollectionsMarshal` or `Vector*` load/store members, also none emitted by the compiler for a collection expression or a `params` span call (write an array or an explicit loop instead). Its parsers never throw on input and return a rejection identifier (spec section 3).
- `Doment.Core.Security` is the only code that calls .NET cryptography, apart from `RandomNumberGenerator` in `ClientSession` (spec section 3); `Doment.Simulation` reaches keys only through `EcdsaDeviceKey`. Test projects may call it to check results. Secrets and PEM text live in byte and char arrays that are cleared (`CryptographicOperations.ZeroMemory`) after use, never in a `string` (spec section 4).
- No member of `IDeviceKeyStore` or `IDeviceKey` returns or writes private key material (spec section 4).
- Steady state allocates nothing on the host's sender and receive threads and the client's main, receive and present threads (A19): every seal and open uses spans and a reused `AesGcm`; allocation is allowed at connection open, epoch change and on failed opens (spec section 7).
- Threads (spec section 3): the host's receive thread does pairing, handshakes, opening, routing, revocation and the queued control requests; it seals with its own `AesGcm` per connection and direction; the session's sender thread seals with its own instance; on the client the main and receive threads each hold their own; a direction's packet number is taken with `Interlocked.Increment`.
- Portable projects call no operating-system-specific API (DOMENT033, CA1416), except .NET's Unix file-mode APIs (`UnixCreateMode`, `File.GetUnixFileMode`, `File.SetUnixFileMode`) at call sites guarded by `OperatingSystem.IsWindows()`, in `KeyFileStore`, `StateDirectory` and `PairedListFile` (spec section 14). Native calls live only in `Doment.Platform.Linux`.
- Every command of spec section 11 exists only under `#if DOMENT_SIMULATION`; a release build keeps `StandardOptions.Run`'s usage line and exit 2 (A31). `--yes` is simulation-only too.
- Every process test, bench scenario and harness node passes its own `--state-dir` (from Task 22 and Task 23; until then, from Task 18, every runner that starts `doment` or `doment-agent` sets `XDG_DATA_HOME` to a temporary directory: the `HomeUntouched` fixture for the end-to-end module, whose child processes and bench nodes inherit it (`tools/Doment.Bench/Native.cs:231-232` copies the runner's environment), and an `export XDG_DATA_HOME="$(mktemp -d)"` at the top of the four build suites Task 19 names; both stay as a safety net): process tests a fresh directory under the test's temporary directory, bench and harness nodes `--state-dir st` (spec section 12). No test reads or writes `$HOME/.local/share/doment` or `$XDG_DATA_HOME/doment`.
- Process tests pair once per test class (a class fixture pairs a template agent and client directory; each test copies them to fresh directories, keeping modes 0700 and 0600), and new behaviour is tested in-process wherever it can be; `dotnet test --project tests/Doment.EndToEnd.Tests -c Release` stays within 240 s on this host (A32, Decision 9).
- The M1 suites change only as spec section 12 lists: no assertion about frames, fragments, timing, reports, rejection counters or the existing exit codes changes.
- Timed tests never run in parallel with another test of their project: a project holding one keeps all its tests in one xUnit collection with `DisableParallelization = true`, as the M1 test projects already do.
- Every interval in `HostEndpoint`, `ClientSession` and `PairingClient` is measured on the injected `IMonotonicClock`.
- Every test, build and network command run during execution has an explicit timeout (`timeout <s> ...`); run `dotnet build-server shutdown` after local builds; never kill processes by a pattern your own shell's command line contains.
- Commits: `<type>(<scope>): <subject>`, subject at most 50 characters, imperative, no attribution lines. Never commit `.dforge/`.

## Contracts

**Version-1 wire formats:** spec sections 5, 6 and 7 verbatim: the header `D` `M`, version 1, type (4 bytes), every type number and body, field widths, zero padding, the 1,200-byte ClientHello and PairHello, the 16-byte sealed header, every reason byte, the context strings, labels and key schedule. Integers big-endian.

**`Doment.Protocol.Secure`** (namespace, public; Tasks 1 and 2):

- `enum SecureType : byte { ClientHello = 20, HostHello = 21, ClientFinish = 22, Sealed = 23, HandshakeRefused = 24, HelloRefused = 25, Retry = 26, PairHello = 30, PairCommit = 31, PairNonce = 32, PairReveal = 33, PairConfirm = 34, PairDone = 35, PairRefused = 36, Closed = 40, Denied = 41 }`.
- `static class SecureLimits`: `HeaderBytes = 4`, `SealedHeaderBytes = 16`, `TagBytes = 16`, `MaxDatagram = 1232`, `PaddedBytes = 1200`, `EphemeralKeyBytes = 65`, `IdentityKeyBytes = 91`, `SignatureBytes = 64`, `RandomBytes = 32`, `TokenBytes = 32`, `PairingIdBytes = 16`, `NonceBytes = 32`, `CommitmentBytes = 32`, `MaxSuites = 8`, `MaxNameBytes = 64`, `ConnectionIdBytes = 4`; `ReadOnlySpan<byte> SpkiPrefix` (the 26-byte P-256 SubjectPublicKeyInfo prefix).
- `enum SecureRejection { None, Short, Magic, Version, Type, Length, Padding, SuiteCount, TokenLength, ConnectionId, IdentityKey, Name, Reason }` with `static string Identifier(this SecureRejection r)` returning `short`, `magic`, `version`, `type`, `length`, `padding`, `suite-count`, `token-length`, `connection-id`, `identity-key`, `name`, `reason`. `IdentityKey` is a key whose first 26 bytes are not `SpkiPrefix` or whose byte 27 is not 0x04 (point validity is `Doment.Core.Security`'s check). `Version` covers a datagram whose third byte is not 1, so a wire-format-0 datagram parses as `Version`.
- `readonly ref struct SecureMessage` with `Type` and span fields named after the spec's bodies: `ConnectionId` (uint), `Suites`, `Random`, `EphemeralKey`, `Token`, `Suite` (byte), `IdentityKey`, `Name` (UTF-8 bytes), `Commitment`, `Nonce`, `PairingId`, `Reason` (byte), `Channel` (byte), `PacketNumber` (ulong), `Sealed` (the sealed part including its tag), `Head` (the bytes before `Sealed`, the associated data where the spec says so).
- `static class SecureParser { static SecureRejection Parse(ReadOnlySpan<byte> datagram, out SecureMessage message); }` — parses every type above, including the inner `Closed` (reason must be 1) and `Denied` (channel 1 to 8).
- `static class SecureWriter` with, each returning the bytes written: `WriteClientHello(Span<byte> d, ReadOnlySpan<byte> suites, ReadOnlySpan<byte> random, ReadOnlySpan<byte> ephemeralKey, ReadOnlySpan<byte> token)`, `WriteHostHelloHead(d, uint connectionId, byte suite, random, ephemeralKey)`, `WriteConnectionHead(d, SecureType type, uint connectionId)` (ClientFinish and HandshakeRefused heads), `WriteHelloRefused(d, byte reason)`, `WriteRetry(d, ReadOnlySpan<byte> token)`, `WriteSealedHeader(d, uint connectionId, ulong packetNumber)`, `WriteClosed(d, byte reason)`, `WriteDenied(d, byte channel)`, `WritePairHello(d, pairingId, identityKey, ephemeralKey, ReadOnlySpan<byte> name)`, `WritePairCommit(d, pairingId, identityKey, ephemeralKey, name, commitment)`, `WritePairNonce(d, pairingId, nonce)`, `WritePairReveal(d, pairingId, nonce)`, `WritePairHead(d, SecureType type, pairingId)` (PairConfirm and PairDone heads, 20 bytes), `WritePairRefused(d, pairingId, byte reason)`. A head writer writes everything before the sealed part; `Doment.Core.Security` appends the sealed part.
- `static class DeviceName { static bool IsValid(ReadOnlySpan<byte> utf8); static byte[] FromText(string text); static byte[] FromMachineName(string machineName); }` — rules of spec section 5 (1 to 64 bytes, valid UTF-8, no C0, C1, DEL or category Cf); `FromText` returns an empty array for text that breaks them; `FromMachineName` removes refused characters and cuts to 64 bytes on a character boundary.

**`Doment.Protocol.Control`** (namespace, public; Task 3): a frame is a 2-byte length (1 to 4,096, counting type and body), a type byte and a body; a text field is a 2-byte length and UTF-8 bytes; a device id field is 52 ASCII bytes.

- `enum ControlType : byte { OpenPairing = 1, PairingAnswer = 2, ListDevices = 3, Revoke = 4, PairingWaiting = 16, PairingRequest = 17, PairingResult = 18, Device = 19, DeviceListEnd = 20, RevokeResult = 21 }`. Bodies: `OpenPairing` seconds (u16); `PairingAnswer` 1 accept or 0 decline; `ListDevices` none; `Revoke` the id as typed (text); `PairingWaiting` seconds (u16); `PairingRequest` device id, code (u32), name (text); `PairingResult` outcome (u8), path (text), cause (text); `Device` device id, paired-at Unix seconds (i64), name (text); `DeviceListEnd` none; `RevokeResult` outcome (u8), sessions (u16), device id or 52 zero bytes, name (text), path (text), cause (text).
- `enum PairingOutcome : byte { Paired = 1, DeclinedHere, DeclinedThere, Failed, Expired, WindowOpen, ListNotWritten }`; `enum RevokeOutcome : byte { Revoked = 1, ListNotWritten, NoDevice, Ambiguous }`.
- `enum ControlRejection { None, Short, Length, Type, Body, Text, Outcome }` with `Identifier()` (`short`, `length`, `type`, `body`, `text`, `outcome`).
- `static class ControlParser { static ControlRejection Parse(ReadOnlySpan<byte> frame, out ControlMessage message); static int FrameLength(ReadOnlySpan<byte> prefix); }` (`FrameLength` reads the 2-byte prefix, or returns -1 when it is 0 or above 4,096); `readonly ref struct ControlMessage` with `Type`, `Seconds`, `Accept`, `Text`, `DeviceId`, `Code`, `Name`, `Outcome`, `Sessions`, `PairedAt`, `Path`, `Cause`.
- `static class ControlWriter` with one `Write<Type>(Span<byte> frame, ...)` per type, each returning the frame's total bytes.

**`Doment.Core.Seams`** (Task 4): `IDeviceKeyStore`, `IDeviceKey`, `KeyStoreStatus`, `KeyStoreResult` exactly as spec section 4's code block.

**`Doment.Core.Security`** (namespace, public):

- `readonly record struct DeviceId` (Task 4): `static DeviceId FromPublicKey(ReadOnlySpan<byte> spki)`; `static DeviceId FromHash(ReadOnlySpan<byte> sha256)` (the 32-byte hash as given; tests use it to build ids that share a display form); `string Full` (52 characters, RFC 4648 base32 upper case, no padding); `string Display` (first 16 in groups of four joined by `-`); `static IdMatch Match(string typed, IReadOnlyList<DeviceId> candidates, out int index)` with `enum IdMatch { One, None, Many, Malformed }` (accepts the full or display form, with or without dashes, either case; anything shorter is `Malformed`).
- `static class P256` (Task 4): `bool IsIdentityKey(ReadOnlySpan<byte> spki)` (prefix, 0x04 and point on the curve), `bool IsPoint(ReadOnlySpan<byte> uncompressed65)`, `bool Verify(ReadOnlySpan<byte> spki, ReadOnlySpan<byte> content, ReadOnlySpan<byte> signature)` (ECDSA P-256 over SHA-256(content), P1363).
- `sealed class EcdsaDeviceKey : IDeviceKey` (Task 4): `static EcdsaDeviceKey Generate()`; `static EcdsaDeviceKey? FromScalar(ReadOnlySpan<byte> d)` (null for a 32-byte scalar outside [1, n-1]); `static KeyStoreStatus FromPem(ReadOnlySpan<char> pem, out EcdsaDeviceKey? key)` (`Ok`, or `Corrupt` for text that is not a P-256 PKCS#8 key); `bool TryWritePem(Span<char> destination, out int written)` (PKCS#8 PEM); `void ExportScalar(Span<byte> d)` (32 bytes); `Sign` signs SHA-256(content) in P1363 form and returns `Failed` on `CryptographicException`. `KeyFileStore` hands out these keys; `SimulatedKeyStore` hands out a `Doment.Simulation` wrapper `IDeviceKey` that delegates to one; these members are not on `IDeviceKey`.
- `static class StateDirectory` (Task 5): `string? Resolve(string? option, string leaf, Func<string, string?> environment)` (`leaf` is `agent` or `client`; spec section 4's defaults; null when neither `XDG_DATA_HOME` nor `HOME` is set); `KeyStoreResult Prepare(string directory)` (creates it with 0700, `Exposed` when an existing one has a group or other bit); `FileStream? Lock(string directory, string fileName, TimeSpan retry)` (opens with `FileShare.None`, retrying every 50 ms; null when still held).
- `sealed class KeyFileStore(string directory, Action<string>? directoryCreated = null) : IDeviceKeyStore` (Task 5): spec section 4; `directoryCreated` is called with the directory after the key file is first moved into place (the agent passes `DirectorySync`).
- `sealed record PairedEntry(DeviceId Id, string Name, byte[] PublicKey, DateTimeOffset PairedAt, string? Address)` and `interface IPairedDeviceStore { IReadOnlyList<PairedEntry> Entries { get; } KeyStoreResult Put(PairedEntry entry); KeyStoreResult Remove(DeviceId id); }` (Task 10; `Put` replaces an entry with the same id; on a failed write `Entries` is unchanged).
- `sealed class PairedListFile : IPairedDeviceStore` (Task 10): `static KeyStoreResult Open(string directory, string fileName, string lockName, Action<string>? renamed, out PairedListFile? list)` (`paired-devices.json` with `agent.lock`, or `paired-hosts.json` with `client.lock`; `renamed` is called with the directory after each rename); every `Put` and `Remove` reloads, changes and writes under the lock; the JSON of spec section 8.
- Record layer (Task 7): `static class KeySchedule` (HKDF helpers for every label of spec sections 5 and 6); `sealed class RecordDirection` — `static RecordDirection Create(ReadOnlySpan<byte> epochZeroSecret, ulong firstPacketNumber = 0)`, `RecordSealer NewSealer()`; `sealed class RecordSealer : IDisposable` — `int Seal(uint connectionId, ReadOnlySpan<byte> plaintext, Span<byte> datagram)` (takes the direction's next packet number, rebuilds its `AesGcm` on a new epoch); `sealed class RecordOpener : IDisposable` — `RecordOpener(ReadOnlySpan<byte> epochZeroSecret)`, `OpenStatus Open(ReadOnlySpan<byte> datagram, Span<byte> plaintext, out int length)` with `enum OpenStatus { Opened, Replayed, Failed }`; `RecordDirection.Discard()` and `RecordOpener.Dispose()` clear their secrets.
- `sealed class SessionKeys : IDisposable` (Task 8): `uint ConnectionId`, `DeviceId Peer`, `byte[] PeerKey`, `RecordDirection Send`, `RecordOpener Receive`.
- Handshake (Task 8): `sealed class ClientHandshake(IDeviceKey key, ReadOnlyMemory<byte> pinnedHostKey)` (an empty `pinnedHostKey` means no pin: `OnHostHello` returns `Untrusted` for every HostHello that opens and verifies, with `received` set) — `int WriteClientHello(Span<byte> datagram, ReadOnlySpan<byte> token)` (one ephemeral key and random for both variants), `HostHelloResult OnHostHello(ReadOnlySpan<byte> datagram, Span<byte> clientFinish, out int finishLength, out DeviceId received)` with `enum HostHelloResult { Accepted, NotOpened, Untrusted, BadSignature, Duplicate, SignFailed }`, `SessionKeys Keys` (after `Accepted`), `bool OpenRefused(ReadOnlySpan<byte> datagram, out byte reason)`; `sealed class HostHandshake : IDisposable` — `static HandshakeStatus Start(IDeviceKey hostKey, ReadOnlySpan<byte> clientHello, uint connectionId, Span<byte> hostHello, out int length, out HostHandshake? pending)`, `HandshakeStatus Finish(ReadOnlySpan<byte> clientFinish, out DeviceId client)`, `int WriteRefused(byte reason, Span<byte> datagram)`, `SessionKeys TakeKeys()`; `enum HandshakeStatus { Ok, NoCommonSuite, InvalidKey, OpenFailed, BadSignature, SignFailed }`; `const byte SuiteP256 = 1`.
- `sealed class RetryTokens(IMonotonicClock clock)` (Task 8): `void Write(SocketAddress from, Span<byte> token)`, `bool Check(SocketAddress from, ReadOnlySpan<byte> token)` (current or previous 10-second interval, `FixedTimeEquals`).
- Pairing (Task 9): `sealed record PairedPeer(DeviceId Id, byte[] PublicKey, string Name)`; `enum PairStep { Continue, Repeat, Failed, Done }`; `static class PairingCode { static string Format(int code); }` (`492 817`); `sealed class PairingInitiator(IDeviceKey key, byte[] name)` — `int WriteHello(Span<byte> d)`, `PairStep OnCommit(ReadOnlySpan<byte> datagram, Span<byte> nonce, out int length)`, `PairStep OnReveal(ReadOnlySpan<byte> datagram, out int code)`, `PairStep Confirm(Span<byte> d, out int length)` (signs and seals once, then returns the same bytes), `PairStep OnDone(ReadOnlySpan<byte> datagram, out PairedPeer? host)`, `PairedPeer? Host` (known after `OnCommit`); `sealed class PairingResponder(IDeviceKey key, byte[] name)` — `PairStep OnHello(ReadOnlySpan<byte> datagram, Span<byte> commit, out int length)` (a repeat of the bound hello returns `Repeat` and the cached bytes), `PairStep OnNonce(ReadOnlySpan<byte> datagram, Span<byte> reveal, out int length, out int code)`, `PairStep OnConfirm(ReadOnlySpan<byte> datagram, out PairedPeer? client)`, `int WriteDone(Span<byte> d)` (cached), `ReadOnlySpan<byte> PairingId`, `PairedPeer? Client` (after `OnHello`).

**`Doment.Simulation`** (Tasks 4 and 10): `sealed class SimulatedKeyStore(int? seed = null) : IDeviceKeyStore` with settable `KeyStoreStatus OpenStatus` and `KeyStoreStatus SignStatus`, and `byte[] PrivateScalar` on the class; it holds an `EcdsaDeviceKey` (`FromScalar` for a seeded store, `Generate` otherwise) and hands out a private wrapper `IDeviceKey` that delegates `Id`, `PublicKey` and `Sign` to it, except that its `Sign` returns `SignStatus` without signing, leaving the signature span all zeros, when that is not `Ok`; `sealed class SimulatedPairedDevices : IPairedDeviceStore` with settable `KeyStoreResult? FailWrites`.

**`Doment.Host`** (public):

- `enum Channel : byte { Control = 1, Video, Audio, Input, Clipboard, Files, Terminal, Power }`; `enum Decision { Allow, NotPaired, Denied }`; `sealed class PolicyDecisionPoint(Func<DeviceId, Channel, bool> capabilities, IEnumerable<DeviceId> paired)` with `Decision Authorize(DeviceId device, Channel channel)`, `void Add(DeviceId)`, `void Remove(DeviceId)`, `static Func<DeviceId, Channel, bool> AllChannels` (Task 11).
- `delegate void SkeletonHandler(in SkeletonMessage message, HostConnection connection)`; `sealed class MessageRouter(PolicyDecisionPoint policy)` with `static IReadOnlyDictionary<MessageType, Channel> EntryPoints` (`Hello` → `Video`; `Keepalive`, `Probe`, `Bye` → `Control`), `static IReadOnlyList<MessageType> HostSent`, `static IReadOnlyList<SecureType> HostSentInner` (`Closed`, `Denied`), `void Register(MessageType type, SkeletonHandler handler)` (throws for a type not in `EntryPoints`), `RouteOutcome Route(in SkeletonMessage message, HostConnection connection, out Channel channel)` with `enum RouteOutcome { Handled, Denied, Revoked }` (Task 11; `HostConnection` is a public sealed class whose members Task 12 adds; Task 11 creates it with `DeviceId Device` only).
- `sealed class HostSecurity(IDeviceKey key, byte[] name, IPairedDeviceStore devices, Func<DeviceId, Channel, bool>? capabilities = null)` with `bool ClearSessions { get; init; }` — transitional: when true the endpoint runs sessions in wire format 0 in the clear as in M1 while still answering pairing; Task 22 deletes it (Task 12).
- `HostEndpoint(IDatagramSocket socket, Func<IMediaLink> links, IMonotonicClock clock, TextWriter log, HostSecurity security)`; `HostRequests Requests { get; }`; `long? SenderSteadyAllocatedBytes`, `long? ReceiveSteadyAllocatedBytes` as today (Task 12).
- `sealed class HostRequests` (Task 14): thread-safe queue drained by the receive thread at each 20 ms tick: `void OpenPairing(TimeSpan duration, IPairingObserver observer)`, `void AnswerPairing(IPairingObserver observer, bool accept)`, `void ClosePairing(IPairingObserver observer)`, `void ListDevices(Action<IReadOnlyList<PairedEntry>> reply)`, `void Revoke(string typedId, Action<RevokeReply> reply)`; `interface IPairingObserver { void Waiting(int seconds); void Request(PairedPeer peer, int code); void Result(PairingOutcome outcome, string? path, string? cause); }`; `sealed record RevokeReply(RevokeOutcome Outcome, int Sessions, PairedEntry? Device, string? Path, string? Cause)`.
- `sealed class HostControl(string socketPath, HostRequests requests, Func<Socket, bool> admit, Action<string> restrictSocketFile, TextWriter log) : IDisposable` with `ControlStart Start()`, `enum ControlStart { Listening, PathTooLong, Failed }`, `string? FailureDetail` (Task 15). `Start` calls `restrictSocketFile` with the socket path after bind and before listen; an exception from it gives `Failed` with its message as `FailureDetail`. The agent passes `FileModes.OwnerOnly`.

**`Doment.Client`** (public):

- `sealed record ClientSecurity(IDeviceKey Key, ReadOnlyMemory<byte> HostKey)` (an empty `HostKey` means no pin and ends in exit 7 with `UntrustedKey` set; Task 22's `connect` passes it when no entry or several match); `ClientSession` gains a last constructor parameter `ClientSecurity? security` (null runs wire format 0 in the clear until Task 22 makes it required) (Task 16). `ClientResult` gains `string? UntrustedKey` (display id received, exit 7) and `bool NoCommonSuite`; exit codes in spec section 11's order: 2, 9, 6, 4, 7, 8, 5, 3, 1, 0 (9 is the command's).
- `sealed class PairingClient(IDatagramSocket socket, IPEndPoint host, IDeviceKey key, byte[] name, IMonotonicClock clock)` with `PairingClientResult Run(Func<PairedPeer, int, bool> confirm, CancellationToken interrupt)`; `sealed record PairingClientResult(PairingClientOutcome Outcome, PairedPeer? Host)`; `enum PairingClientOutcome { Paired, NoAnswer, NotAccepting, Busy, DeclinedHere, Failed }` (Task 17).

**`Doment.Platform.Linux`** (namespace, public; Task 6): `static class PeerCredentials { static bool TryGetUid(Socket socket, out uint uid); static uint EffectiveUid { get; } }`; `static class DirectorySync { static bool TrySync(string directory, out string? error); }`; `static class FileModes { static void OwnerOnly(string path); }` (sets mode 0600 with `File.SetUnixFileMode`; exceptions propagate).

**Commands:** spec section 11 verbatim: usage lines, output lines, exit codes and their order. State files: `device-key.pem`, `paired-devices.json`, `paired-hosts.json`, `agent.lock`, `client.lock`, `control.sock`. Agent command files: `src/Doment.Agent/AgentState.cs` (Task 19), `ListenCommand.cs`, `PairCommand.cs`, `DevicesCommand.cs`, `ControlClient.cs` (Task 20); client: `src/Doment.Cli/ClientState.cs`, `PairCommand.cs`, `HostsCommand.cs` (Task 18), `ConnectCommand.cs`. When `listen` stops it prints spec section 11's `endpoint stop clear <n> unknownConnection <n> handshakesDropped <n>` line, then one line `rejected <identifier> <n>` per `SecureRejection` identifier whose count is not zero, in enum order, as the session close line does for wire format 0 (Task 12).

**Test helpers:** `tests/Doment.Host.Tests/SecureRawClient.cs` (Task 12: a raw client over `IDatagramSocket` that runs `ClientHandshake` with a `SimulatedKeyStore` key and seals and opens through `Doment.Core.Security`; `Send(ReadOnlySpan<byte> plaintext)`, `TryReceive(Span<byte> plaintext, TimeSpan timeout, out int length)`); `tests/Doment.Client.Tests/SecureRawHost.cs` (Task 16: the host-side counterpart over `HostHandshake`); `tests/Doment.EndToEnd.Tests/RawPairingHost.cs` (Task 18: a pairing host inside the test process over `UdpDatagramSocket` on loopback, a `PairingResponder` and a `KeyFileStore` key, using `Doment.Core` types only; `RawPairingHost(string stateDirectory, bool accepting)`, `int Port`, `DeviceId Id`, `string Name`, `int? Code`, `PairedPeer? Client`, settable `Action? BeforeDone` run before PairDone is sent; not accepting answers every PairHello with PairRefused 1); `tests/Doment.EndToEnd.Tests/PairedState.cs` (Task 20: the class fixture that pairs a template agent and client directory once and copies them per test).

**Project registration** (Task 6, as the walking-skeleton plan's Contracts did): `doment.slnx` lines for `src/Doment.Platform.Linux` and `tests/Doment.Platform.Linux.Tests`; `build/Doment.Platform.targets` lists `Doment.Platform.Linux.Tests` as `linux`; `tests/build/repository-build.acceptance.sh` (`A3_ROWS` rows, `A19_NAMES`, the linux list in t_A28 and its DESC line, the module-map rule's test-project exception) and `tests/build/repository-build-nativeaot.acceptance.sh` (`projects_all`, `proj_path`, `want`, project counts, linux count).

## Assumptions (evidence)

- .NET 10 on this host has P-256 ECDH and ECDSA, HKDF, `AesGcm` and `HMACSHA256`, and no X25519: probe 2026-12-03, SDK 10.0.404, OpenSSL 3.5.6 (spec section 2).
- `AesGcm` with a reused instance and spans allocates 0 bytes per seal and open: same probe (spec section 2, Riskiest assumption); A19 verifies it in the real paths (Tasks 12 and 16).
- `Socket.GetRawSocketOption(1, 17, buffer)` returns the peer's pid, uid and gid on an accepted Unix-domain socket: same probe; Task 6 tests it.
- `ECDiffieHellman.ImportParameters` with a point that is not on P-256 throws `CryptographicException` on Linux: unverified — Task 4 verifies it; if it does not, `P256.IsPoint` checks y² = x³ − 3x + b mod p with `BigInteger` (the check runs once per handshake, off the media path).
- `ECDsa.ImportParameters` accepts a private scalar without its public point (`Q` left empty), which `EcdsaDeviceKey.FromScalar` needs: unverified — Task 4 verifies it; if refused, `FromScalar` derives the scalar from the seed and computes the point with `ECDiffieHellman` over a generated key whose `D` it replaces, or, failing that, draws keys from a seeded list of PKCS#8 test vectors generated once in the test project.
- A collection expression or `params` span call can make the compiler emit `Unsafe`, `MemoryMarshal` or `CollectionsMarshal` references: known compiler behaviour, not run here; Task 24 confirms which constructs do (spec section 13).
- The end-to-end module ran in 207 s against 240 s on 2026-11-29 (spec A32); Task 1 measures it again before any test is added, and Tasks 18 to 20 and 22 time it after adding process tests.
- The `clean` harness scenario's delivery before this epic is not recorded anywhere: Task 1 Step 0 records `requested`, `shown` and `onTime` from its report (`src/Doment.Core/Timing/HarnessReport.cs` writes them), and Task 23 compares against them.
- On Linux, `SO_PEERCRED` on a Unix-domain socket with no peer returns 12 bytes with uid 0xFFFFFFFF and no error (inference from the kernel's `sock_getsockopt`, not run): unverified — Task 6 verifies it. `TryGetUid` checks `AddressFamily.Unix` first and treats uid 0xFFFFFFFF as no peer, so its false cases hold either way.
- The `LibraryImport` source generator emits unsafe code and needs `AllowUnsafeBlocks`: known generator behaviour; `Doment.Platform.Linux` sets it to true and Task 6's build confirms it.
- `tests/Doment.Protocol.Tests/walking-skeleton.acceptance.cs` and `measurement-harness.acceptance.cs` only write and parse wire-format-0 messages and play no raw peer over a socket (`tests/Doment.Protocol.Tests/measurement-harness.acceptance.cs:72-111`), so Task 21 leaves them unchanged.
- Deviation from spec section 12's list of changed M1 test files, recorded here: Task 22 also changes `tests/Doment.EndToEnd.Tests/walking-skeleton.acceptance.cs`, `measurement-harness.acceptance.cs` and `BenchScenarioTests.cs`, because they start `listen` and `connect` processes that must now pair; Task 6 changes `tests/Doment.Core.Tests/Doment.Core.Tests.csproj` and its rows in the two repository-build suites, so the Core security tests can use `SimulatedKeyStore` and `ManualClock`. Neither changes an assertion about frames, fragments, timing, reports, rejection counters or exit codes.
- Spec section 11 gives `listen` a `--name <text>` option but its usage line does not show it; the plan follows the spec literally: `--name` is accepted and the usage line is printed exactly as section 11 gives it.
- The walking-skeleton build suite's release case `t_A16` is the place A31's release-build check extends (`tests/build/walking-skeleton.acceptance.sh:50`, DESC "a release build answers listen and connect with its usage line").
- `tests/build/architecture-decisions.acceptance.sh` may read `docs/architecture.md`; Task 25 runs it after editing the record.
- Plan review round 2 scored coherence 12 and assumptions 13 (borderline): decision — proceed. Its one Critical (Task 19's M1 process tests reaching `$HOME`) and three Minors were fixed after the round by the `XDG_DATA_HOME` safety net, the `SimulatedKeyStore` wrapper key, the separate `PerAddressLimit` test and the guarded test delegate; the remaining unverified assumptions each name the task that verifies them.

## Task index

1. Secure handshake and record message formats
2. Pairing message formats and device names
3. Control socket frames
4. Device identity and the key storage seam
5. Unix key file store and state directory
6. Doment.Platform.Linux
7. Record layer
8. Handshake state machines and retry tokens
9. Pairing state machines
10. Paired lists
11. Policy decision point and message router
12. Host connections and sealed sessions
13. Host handshake admission
14. Host pairing window and revocation
15. Host control socket
16. Client handshake and sealed session
17. Pairing client
18. Client commands: pair and hosts
19. Agent state and listen
20. Agent commands: pair, devices and revoke
21. In-process M1 suites over the handshake
22. Secure listen and connect cut-over
23. Build suites follow the commands
24. Build rule DOMENT034
25. Architecture record, test time and register

---

### Task 1: Secure handshake and record message formats

**Files:**
- Create: `src/Doment.Protocol/Secure/SecureMessages.cs` (`SecureType`, `SecureLimits`, `SecureRejection`, `SecureMessage`), `src/Doment.Protocol/Secure/SecureParser.cs`, `src/Doment.Protocol/Secure/SecureWriter.cs`
- Create: `tests/Doment.Protocol.Tests/SecureParserTests.cs`, `tests/Doment.Protocol.Tests/SecureWriterTests.cs`

**Interfaces:**
- Consumes: none
- Produces: Contracts "`Doment.Protocol.Secure`" for types 20 to 26, 23 and 40, 41 (Task 2 adds the pairing types to the same files)

**Items:** 3

**Depends on:** none

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 0: Measure the end-to-end module (A32 baseline)**

Run: `timeout 900 bash -c 'time dotnet test --project tests/Doment.EndToEnd.Tests -c Release'` twice, then `timeout 900 tools/harness.sh run clean --out "$(mktemp -d)"` and read `requested`, `shown` and `onTime` from the report whose path it prints. Record them with `bash /root/.claude-alt2/plugins/cache/darkraise/dforge/5.4.0/scripts/register set docs/dforge/registers/2026-12-03-device-identity-sessions.md 3 planned --note "A32 baseline <date>: <t1> s, <t2> s of 240 s; A30 clean baseline: requested <r> shown <s> onTime <o>"`. Expected: both test runs pass; the harness exits 0.

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Protocol.Tests/SecureWriterTests.cs::WrittenMessagesParse` (unit, theory over ClientHello with no token and with a 32-byte token, HostHello head plus 171 sealed bytes, ClientFinish head plus 171, Sealed header plus 1,216 bytes, HandshakeRefused head plus 17, HelloRefused, Retry, Closed 1, Denied 2): each written message parses with `SecureRejection.None`, the same type and fields, ClientHello is exactly 1,200 bytes, a sealed datagram over a 1,200-byte plaintext is 1,232 bytes; fails today because `SecureWriter` does not exist.
- `tests/Doment.Protocol.Tests/SecureParserTests.cs::Rejections` (unit, theory): a 3-byte datagram is `short`; bad magic `magic`; a wire-format-0 Hello `version`; type 27 `type`; a ClientHello of 1,199 bytes `length`; a ClientHello with a non-zero padding byte `padding`; suite count 0 and 9 `suite-count`; token length 16 `token-length`; a HostHello with connection id 0 `connection-id`; a Closed with reason 2 and a Denied with channel 9 `reason`; fails today because `SecureParser` does not exist.
- `tests/Doment.Protocol.Tests/SecureParserTests.cs::NeverThrowsOnSeededInput` (unit): seed 1, 1,000,000 inputs mixing random bytes (lengths 0 to 1,300) and single-byte, truncation and extension mutations of every message the writer test produces; `Parse` returns for each without an exception (A12); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. The types of Contracts "`Doment.Protocol.Secure`" for types 20 to 26 and 40, 41, with layouts from spec sections 6 and 7; fields read with `BinaryPrimitives` over spans, no allocation in `Parse`.
2. Check order in `Parse`: length below 4 (`short`), magic, version, type, then the type's exact or minimum length, then field rules (suite count 1 to 8, token length 0 or 32, padding zero, non-zero connection id in HostHello, ClientFinish, HandshakeRefused and Sealed, reason and channel ranges). A Sealed datagram is 32 to 1,232 bytes.
3. No collection expressions or `params` span calls in `Doment.Protocol` (Global Constraints).

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Protocol/Secure tests/Doment.Protocol.Tests
git commit -m "feat(protocol): add handshake and record formats"
```

### Task 2: Pairing message formats and device names

**Files:**
- Modify: `src/Doment.Protocol/Secure/SecureMessages.cs`, `src/Doment.Protocol/Secure/SecureParser.cs`, `src/Doment.Protocol/Secure/SecureWriter.cs`
- Create: `src/Doment.Protocol/Secure/DeviceName.cs`, `tests/Doment.Protocol.Tests/PairingFormatTests.cs`, `tests/Doment.Protocol.Tests/DeviceNameTests.cs`

**Interfaces:**
- Consumes: Task 1's types
- Produces: Contracts "`Doment.Protocol.Secure`" types 30 to 36, `DeviceName`, `SecureLimits.SpkiPrefix`

**Items:** 2

**Depends on:** Task 1

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Protocol.Tests/PairingFormatTests.cs::WrittenPairingMessagesParse` (unit, theory over PairHello, PairCommit, PairNonce, PairReveal, PairConfirm head plus 80, PairDone head plus 80, PairRefused 1 to 4): each parses with `None` and the same fields; PairHello is exactly 1,200 bytes; fails today because `WritePairHello` does not exist.
- `tests/Doment.Protocol.Tests/PairingFormatTests.cs::PairingRejections` (unit, theory): an identity key whose first byte differs from `SpkiPrefix`, and one whose byte 27 is 0x02, give `identity-key`; a name of length 0, of 65 bytes, with byte 0x07, with 0x7F, with U+0085 (C1), with U+202E (Cf), and with the invalid UTF-8 `C3 28` give `name`; a PairRefused with reason 5 gives `reason`; a PairHello with a non-zero padding byte gives `padding` (A11); fails today for the same reason.
- `tests/Doment.Protocol.Tests/PairingFormatTests.cs::NeverThrowsOnSeededPairingInput` (unit): as Task 1's seeded test, 1,000,000 inputs built from the pairing messages (A12); fails today for the same reason.
- `tests/Doment.Protocol.Tests/DeviceNameTests.cs::Rules` (unit, theory): `IsValid` accepts `laptop`, `my laptop` and a 64-byte name of `é` characters cut to whole characters, and refuses the inputs of `PairingRejections`; `FromText("bad‮name")` returns an empty array; `FromMachineName` of a 70-byte name ending in a 2-byte character returns at most 64 bytes ending on a character boundary, and of `"host\u0007name"` returns `hostname`; fails today because `DeviceName` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. Pairing types 30 to 36 per spec section 5's table: a name is a 1-byte length and its bytes, checked by `DeviceName.IsValid`; identity keys checked against `SpkiPrefix` and the 0x04 byte; PairHello padded with zeros to exactly 1,200 bytes.
2. `DeviceName.IsValid` decodes UTF-8 with `Utf8.ToUtf16`-free rune enumeration (`Rune.DecodeFromUtf8`), refusing invalid sequences and the categories of spec section 5.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Protocol/Secure tests/Doment.Protocol.Tests
git commit -m "feat(protocol): add pairing formats and names"
```

### Task 3: Control socket frames

**Files:**
- Create: `src/Doment.Protocol/Control/ControlMessages.cs`, `src/Doment.Protocol/Control/ControlParser.cs`, `src/Doment.Protocol/Control/ControlWriter.cs`
- Create: `tests/Doment.Protocol.Tests/ControlFrameTests.cs`

**Interfaces:**
- Consumes: `DeviceName` (Task 2)
- Produces: Contracts "`Doment.Protocol.Control`"

**Items:** 3

**Depends on:** Task 2

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 1 = 6

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Protocol.Tests/ControlFrameTests.cs::WrittenFramesParse` (unit, theory over every `ControlType`, each `PairingOutcome` and each `RevokeOutcome`): each written frame parses with `None` and the same fields; `FrameLength` of its first two bytes equals its length minus 2; fails today because `ControlWriter` does not exist.
- `tests/Doment.Protocol.Tests/ControlFrameTests.cs::FrameRejections` (unit, theory): length prefix 0 and 4,097 make `FrameLength` return -1; a 1-byte frame is `short`; type 5 `type`; an `OpenPairing` with 3 body bytes `body`; a `PairingRequest` whose name breaks `DeviceName` rules `text`; a `PairingResult` with outcome 8 `outcome`; fails today because `ControlParser` does not exist.
- `tests/Doment.Protocol.Tests/ControlFrameTests.cs::NeverThrowsOnSeededFrames` (unit): seed 1, 1,000,000 random and mutated frames; `Parse` returns for each without an exception (A12); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. Frame layout and bodies of Contracts "`Doment.Protocol.Control`"; text fields are validated as UTF-8, names by `DeviceName.IsValid`, device ids as 52 characters of the base32 alphabet `A`-`Z`, `2`-`7` (or 52 zero bytes in `RevokeResult` when there is no device).

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Protocol/Control tests/Doment.Protocol.Tests
git commit -m "feat(protocol): add control socket frames"
```

### Task 4: Device identity and the key storage seam

**Files:**
- Create: `src/Doment.Core/Seams/IDeviceKeyStore.cs`, `src/Doment.Core/Security/DeviceId.cs`, `src/Doment.Core/Security/P256.cs`, `src/Doment.Core/Security/EcdsaDeviceKey.cs`, `src/Doment.Simulation/SimulatedKeyStore.cs`
- Create: `tests/Doment.Core.Tests/DeviceKeyStoreContract.cs` (abstract), `tests/Doment.Core.Tests/DeviceIdTests.cs`, `tests/Doment.Core.Tests/EcdsaDeviceKeyTests.cs`, `tests/Doment.Simulation.Tests/SimulatedKeyStoreTests.cs`
- Modify: `tests/Doment.Simulation.Tests/Doment.Simulation.Tests.csproj` (link `../Doment.Core.Tests/DeviceKeyStoreContract.cs`, as `FrameCaptureContract.cs` is linked)

**Interfaces:**
- Consumes: `SecureLimits.SpkiPrefix` (Task 2)
- Produces: Contracts "`Doment.Core.Seams`", `DeviceId` (with `FromHash`), `IdMatch`, `P256`, `EcdsaDeviceKey`, `SimulatedKeyStore`

**Items:** 1, 6

**Depends on:** Task 2

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/DeviceKeyStoreContract.cs` (abstract, run by `SimulatedKeyStoreTests` here and `KeyFileStoreTests` in Task 5; its abstract members are `protected abstract IDeviceKeyStore CreateStore()` and `protected abstract IEnumerable<IDeviceKeyStore> FailingStores()`, each failing store made to fail in one way: `SimulatedKeyStore` with `OpenStatus` set to each status other than `Ok`, `KeyFileStore` on an exposed directory, an exposed file and a corrupt file), cases (A3): `SecondOpenGivesSameKey` — two `Open` calls give `Ok`, equal `Id` and equal 91-byte `PublicKey`; `SignatureVerifies` — `Sign` returns `Ok`, `P256.Verify` accepts the 64-byte signature and refuses it after one changed byte of content or signature; `FailuresCarryPathAndDetail` — `Open` on every store of `FailingStores()` returns a status other than `Ok` with non-null `Path` and `Detail` and a null key; `SeamMembers` — reflection finds exactly `Open` on `IDeviceKeyStore` and exactly `Id`, `PublicKey`, `Sign` and `Dispose` on `IDeviceKey`, and no member of either returns or takes a type outside `DeviceId`, `ReadOnlyMemory<byte>`, `ReadOnlySpan<byte>`, `Span<byte>`, `KeyStoreStatus`, `KeyStoreResult` and `IDeviceKey`.
- `tests/Doment.Simulation.Tests/SimulatedKeyStoreTests.cs::RunsTheContract` plus `SignFailure` (unit): with `SignStatus = Failed`, `Sign` returns `Failed` and leaves the signature span all zeros; two stores with seed 7 give equal ids, seeds 7 and 8 different ones; fails today because `SimulatedKeyStore` does not exist.
- `tests/Doment.Core.Tests/DeviceIdTests.cs::Forms` (unit): the id of a fixed SPKI is 52 upper-case base32 characters equal to an expected value computed in the test from `SHA256.HashData` and an RFC 4648 table; `Display` is the first 16 in four dash-joined groups; fails today because `DeviceId` does not exist.
- `tests/Doment.Core.Tests/DeviceIdTests.cs::Match` (unit, theory): the full form, the display form, either without dashes and in lower case give `One` with the right index; a 15-character prefix and the text `xyz` give `Malformed`; an unknown full id gives `None`; two candidates built with `DeviceId.FromHash` from hashes equal in their first 10 bytes and different after, matched by their shared display form, give `Many` (A28 matcher); fails today for the same reason.
- `tests/Doment.Core.Tests/EcdsaDeviceKeyTests.cs::PemAndScalarRoundTrip` (unit): a generated key written with `TryWritePem` and read back with `FromPem` gives `Ok` and the same `PublicKey`; `FromScalar` of the 32 bytes `ExportScalar` wrote gives the same `PublicKey`, and of 32 zero bytes and of the curve order n gives null; `FromPem` of a P-384 PKCS#8 PEM and of `not a key` gives `Corrupt`; fails today because `EcdsaDeviceKey` does not exist.
- `tests/Doment.Core.Tests/DeviceIdTests.cs::IdentityKeyChecks` (unit): `P256.IsIdentityKey` accepts a generated key's SPKI and refuses one with a changed prefix byte, with byte 27 = 0x02, and with a point whose y is changed by one (off the curve); `P256.IsPoint` refuses the same changed point (A11); fails today because `P256` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release; timeout 600 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. The seam types exactly as spec section 4's code block, in `Doment.Core.Seams`.
2. `DeviceId` holds the 32-byte hash; base32 without padding; `Match` normalises (strip dashes, upper-case) and compares prefixes of 16 or all 52 characters.
3. `P256.IsPoint` imports the point into an `ECDiffieHellman` and treats `CryptographicException` as off-curve; first verify the Assumption about off-curve imports with a test row, and fall back as it says if needed.
4. `EcdsaDeviceKey` holds an `ECDsa` per Contracts; PEM text only in char spans the caller clears; `FromScalar` imports `D` alone: verify the D-only import Assumption first with a test row and fall back as it says.
5. `SimulatedKeyStore` wraps an `EcdsaDeviceKey`: a seeded store draws 32 bytes from `new Random(seed)` until `FromScalar` returns a key; `PrivateScalar` comes from `ExportScalar`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release; timeout 600 dotnet test --project tests/Doment.Simulation.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core src/Doment.Simulation tests/Doment.Core.Tests tests/Doment.Simulation.Tests
git commit -m "feat(core): add device identity and key seam"
```

### Task 5: Unix key file store and state directory

**Files:**
- Create: `src/Doment.Core/Security/KeyFileStore.cs`, `src/Doment.Core/Security/StateDirectory.cs`
- Create: `tests/Doment.Core.Tests/KeyFileStoreTests.cs`, `tests/Doment.Core.Tests/StateDirectoryTests.cs`

**Interfaces:**
- Consumes: Contracts "`Doment.Core.Seams`", `DeviceId`, `EcdsaDeviceKey` (Task 4)
- Produces: `KeyFileStore`, `StateDirectory`

**Items:** 1

**Depends on:** Task 4

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 3 = 7
**Lenses:** security

- [ ] **Step 1: Write the failing test**

All Linux-only (skipped elsewhere with `Assert.Skip` when `OperatingSystem.IsWindows()`), each in a fresh temporary directory:

- `tests/Doment.Core.Tests/KeyFileStoreTests.cs` runs `DeviceKeyStoreContract` against `KeyFileStore`, its `CreateStore` on a fresh directory and its `FailingStores` as the contract names them (A3); fails today because `KeyFileStore` does not exist.
- `tests/Doment.Core.Tests/KeyFileStoreTests.cs::FirstRun` (unit): `Open` on an absent `<tmp>/st` creates it with mode 0700 and `device-key.pem` with mode 0600, calls `directoryCreated` once with the directory, leaves no `*.tmp` file, and a second store on the directory reports the same id (A1); fails today for the same reason.
- `tests/Doment.Core.Tests/KeyFileStoreTests.cs::RefusesExposedOrCorrupt` (unit, theory): directory mode 0750, file mode 0640, file mode 0604, a file holding `not a key`, and a PEM holding a P-384 key each give `Exposed` or `Corrupt` as spec section 4 says, with `Path` naming the directory or file, a `Detail` that says deleting the file creates a new identity (for the file cases), and the file's bytes and mode unchanged (A2); fails today for the same reason.
- `tests/Doment.Core.Tests/KeyFileStoreTests.cs::ConcurrentFirstRunsAgree` (unit): 8 threads open stores on one empty directory at once; all report `Ok` and one id, and one `device-key.pem` exists; fails today for the same reason.
- `tests/Doment.Core.Tests/StateDirectoryTests.cs::Resolve` (unit, theory): an option wins; else `XDG_DATA_HOME=/x` gives `/x/doment/agent`; else `HOME=/h` gives `/h/.local/share/doment/client`; neither gives null; fails today because `StateDirectory` does not exist.
- `tests/Doment.Core.Tests/StateDirectoryTests.cs::Lock` (unit): a second `Lock` on the same file returns null after its 200 ms retry while the first is held, and a stream once the first is disposed; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `StateDirectory.Prepare`: `Directory.CreateDirectory(path, UnixFileMode.UserRead | UserWrite | UserExecute)` when absent; else `File.GetUnixFileMode` and `Exposed` on any group or other bit; all under `if (!OperatingSystem.IsWindows())`, `Unavailable` otherwise.
2. `KeyFileStore.Open`: Prepare; read an existing `device-key.pem` into a byte array, decode into a char array, `EcdsaDeviceKey.FromPem` over the span, clear both arrays; mode check first; P-256 only. First run: `EcdsaDeviceKey.Generate`, `TryWritePem` into a char array, write to `device-key.pem.<random>.tmp` opened with `FileStreamOptions { UnixCreateMode = 0600, Mode = CreateNew }`, `Flush(true)`, `File.Move(tmp, final, overwrite: false)`; on `IOException` because the file exists, delete the temporary file and load the existing one. Every `IOException` or `UnauthorizedAccessException` becomes `Failed` with the path and the message.
3. The keys it hands out are `EcdsaDeviceKey` instances (Task 4); no `ECDsa` call in `KeyFileStore` itself.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Security tests/Doment.Core.Tests
git commit -m "feat(core): add the unix key file store"
```

### Task 6: Doment.Platform.Linux

**Files:**
- Create: `src/Doment.Platform.Linux/Doment.Platform.Linux.csproj` (references `Doment.Core`; `AllowUnsafeBlocks` true, which `LibraryImport` needs), `src/Doment.Platform.Linux/PeerCredentials.cs`, `src/Doment.Platform.Linux/DirectorySync.cs`, `src/Doment.Platform.Linux/FileModes.cs`
- Create: `tests/Doment.Platform.Linux.Tests/Doment.Platform.Linux.Tests.csproj`, `tests/Doment.Platform.Linux.Tests/PeerCredentialsTests.cs`, `tests/Doment.Platform.Linux.Tests/DirectorySyncTests.cs`
- Modify: `src/Doment.Agent/Doment.Agent.csproj` (reference `Doment.Platform.Linux`), `tests/Doment.Core.Tests/Doment.Core.Tests.csproj` (reference `../../src/Doment.Simulation/Doment.Simulation.csproj`), `doment.slnx`, `build/Doment.Platform.targets`, `tests/build/repository-build.acceptance.sh` (also the `A3_ROWS` row `"tests/Doment.Core.Tests/Doment.Core.Tests.csproj|Doment.Core.csproj Doment.Simulation.csproj"`), `tests/build/repository-build-nativeaot.acceptance.sh` (also `want[Core.Tests]="Doment.Core Doment.Simulation"`) (Contracts "Project registration")

**Interfaces:**
- Consumes: none
- Produces: Contracts "`Doment.Platform.Linux`"

**Items:** 3, 5

**Depends on:** none

**Evaluation:** files 2 - spec 2 - coupling 1 - risk 2 = 7

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Platform.Linux.Tests/PeerCredentialsTests.cs::ReportsPeerUid` (integration): a Unix-domain listener in a temporary directory accepts a connection from the same process; `TryGetUid` on the accepted socket returns true and `uid` equal to `EffectiveUid`, which equals the uid `id -u` prints; on a UDP socket, and on a Unix-domain stream socket that was never connected, it returns false (A26's mechanism; the second row verifies the `SO_PEERCRED` Assumption); fails today because the project does not exist.
- `tests/Doment.Platform.Linux.Tests/DirectorySyncTests.cs::SyncsOrReports` (integration): `TrySync` of an existing directory returns true with a null error; of a missing path returns false with an error naming the path; `FileModes.OwnerOnly` on a file created with mode 0644 leaves it 0600; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Platform.Linux.Tests -c Release`
Expected: FAIL (project missing).

- [ ] **Step 3: Implement**

1. `PeerCredentials.TryGetUid`: `socket.GetRawSocketOption(1, 17, buffer)` into a 12-byte stack buffer, uid at offset 4 (little-endian `uint`); false when `socket.AddressFamily` is not `Unix`, on `SocketException`, on fewer than 12 bytes, and on uid 0xFFFFFFFF. `EffectiveUid` through `[LibraryImport("libc")] geteuid`.
2. `DirectorySync.TrySync`: `open(path, O_RDONLY | O_DIRECTORY)`, `fsync`, `close` through `LibraryImport`; the error text from `Marshal.GetLastPInvokeErrorMessage()` prefixed with the path.
3. `FileModes.OwnerOnly`: `File.SetUnixFileMode(path, UserRead | UserWrite)`.
4. Register both projects as Contracts "Project registration" says; `Doment.Agent` gains the reference now (used from Task 19); `tests/Doment.Core.Tests` gains its `Doment.Simulation` reference and both repository-build suites their updated rows.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Platform.Linux.Tests -c Release && timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release && timeout 1500 bash build/check.sh build portable`
Expected: PASS; `check: 2 steps run, 0 failed`.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Platform.Linux src/Doment.Agent/Doment.Agent.csproj tests/Doment.Platform.Linux.Tests tests/Doment.Core.Tests/Doment.Core.Tests.csproj doment.slnx build/Doment.Platform.targets tests/build/repository-build.acceptance.sh tests/build/repository-build-nativeaot.acceptance.sh
git commit -m "feat(platform): add Doment.Platform.Linux"
```

### Task 7: Record layer

**Files:**
- Create: `src/Doment.Core/Security/KeySchedule.cs`, `src/Doment.Core/Security/RecordDirection.cs` (with `RecordSealer`), `src/Doment.Core/Security/RecordOpener.cs`
- Create: `tests/Doment.Core.Tests/RecordLayerTests.cs`

**Interfaces:**
- Consumes: `SecureWriter.WriteSealedHeader`, `SecureParser` (Task 1)
- Produces: `KeySchedule`, `RecordDirection`, `RecordSealer`, `RecordOpener`, `OpenStatus`

**Items:** 3

**Depends on:** Task 1

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/RecordLayerTests.cs::SealsAndOpens` (unit): a 1,200-byte plaintext seals to a 1,232-byte datagram whose header parses as Sealed with connection id 7 and packet number 0; the opener returns `Opened` and the same bytes; the nonce of packet n is the epoch IV XOR n right-aligned (checked against `AesGcm` driven directly in the test with `KeySchedule`'s key and IV); fails today because `RecordDirection` does not exist.
- `tests/Doment.Core.Tests/RecordLayerTests.cs::DropsTamperedAndReplayed` (unit, theory): one changed byte in header, ciphertext or tag gives `Failed`; the same datagram opened twice gives `Replayed` the second time; packet 2,000 opened, then 975 gives `Replayed` (older than the 1,024 window) and 977 `Opened` (A16, crypto part); fails today for the same reason.
- `tests/Doment.Core.Tests/RecordLayerTests.cs::CrossesEpochs` (unit): a direction created with `firstPacketNumber = 4,194,294` seals 20 packets with one sealer and 20 more split over two threads; the opener opens all 40 exactly once; the test derives the epoch-1 secret from the epoch-0 secret with `KeySchedule` (`"doment v1 update"`), then its key and IV, and decrypts with `AesGcm` directly: packet 4,194,304 opens under the epoch-1 key and packet 4,194,303 does not (A17); fails today for the same reason.
- `tests/Doment.Core.Tests/RecordLayerTests.cs::TwoThreadsNeverShareAPacketNumber` (unit): two threads each seal 500,000 datagrams on sealers of one direction; the 1,000,000 packet numbers read from the headers are distinct (A18); fails today for the same reason.
- `tests/Doment.Core.Tests/RecordLayerTests.cs::SteadyStateAllocatesNothing` (unit): after 1,000 warm-up seal-and-open pairs, `GC.GetAllocatedBytesForCurrentThread` grows by 0 over 100,000 more on one thread (A19, layer part); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `KeySchedule`: HKDF-SHA256 `Extract` and `Expand` with the labels of spec sections 5 and 6 (`"doment v1 key"`, `"doment v1 iv"`, `"doment v1 update"`, and the handshake and pairing labels used by Tasks 8 and 9), writing into caller spans.
2. `RecordDirection`: epoch-0 secret and an `Interlocked.Increment` packet counter starting at `firstPacketNumber`. `RecordSealer`: its own `AesGcm`, rebuilt when `packetNumber >> 22` changes (derive forward from its current secret); header via `SecureWriter.WriteSealedHeader`, the 16-byte header as associated data.
3. `RecordOpener`: keys of the previous, current and next epoch (derived when the highest opened packet enters a new epoch); a 1,024-bit replay window checked before decrypting; a failed tag (`AuthenticationTagMismatchException`) gives `Failed` and leaves the window unchanged.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Security tests/Doment.Core.Tests
git commit -m "feat(core): add the sealed record layer"
```

### Task 8: Handshake state machines and retry tokens

**Files:**
- Create: `src/Doment.Core/Security/ClientHandshake.cs`, `src/Doment.Core/Security/HostHandshake.cs`, `src/Doment.Core/Security/SessionKeys.cs`, `src/Doment.Core/Security/RetryTokens.cs`
- Create: `tests/Doment.Core.Tests/HandshakeTests.cs`, `tests/Doment.Core.Tests/RetryTokenTests.cs`

**Interfaces:**
- Consumes: `IDeviceKey`, `DeviceId`, `P256` (Task 4), `KeySchedule`, `RecordDirection`, `RecordOpener` (Task 7), `SecureWriter`/`SecureParser` (Task 1)
- Produces: `ClientHandshake`, `HostHandshake`, `HandshakeStatus`, `HostHelloResult`, `SessionKeys`, `RetryTokens`

**Items:** 3

**Depends on:** Task 4, Task 6, Task 7

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

All with `SimulatedKeyStore` keys (`tests/Doment.Core.Tests` references `Doment.Simulation` from Task 6):

- `tests/Doment.Core.Tests/HandshakeTests.cs::CompletesWithMatchingKeys` (unit): ClientHello → `HostHandshake.Start` `Ok` → HostHello of 277 bytes → `OnHostHello` `Accepted` with `received` the host's id → ClientFinish → `Finish` `Ok` with the client's id; both sides' `SessionKeys` seal and open each other's datagrams in both directions, and the host's `Send` cannot open the client's `Send` output; fails today because the classes do not exist.
- `tests/Doment.Core.Tests/HandshakeTests.cs::ClientRefusesUntrustedHost` (unit, theory): a host whose key is not the pinned one gives `Untrusted` with its id in `received`; a HostHello with one changed byte in the sealed part gives `NotOpened`; a host whose signature is computed over another ClientHello gives `BadSignature`; a second valid HostHello after `Accepted` gives `Duplicate` (A14, crypto part); fails today for the same reason.
- `tests/Doment.Core.Tests/HandshakeTests.cs::HostRefusesBadClients` (unit, theory): a ClientHello listing only suite 9 gives `NoCommonSuite`; an ephemeral key off the curve gives `InvalidKey` (A11); a ClientFinish with a changed sealed byte gives `OpenFailed`; one whose identity key is off the curve gives `InvalidKey`; one whose signature covers another HostHello gives `BadSignature`; a client key told to fail signing makes `OnHostHello` return `SignFailed`; fails today for the same reason.
- `tests/Doment.Core.Tests/HandshakeTests.cs::RefusalOpensOnlyForTheClient` (unit): `WriteRefused(1)` produces a HandshakeRefused that `ClientHandshake.OpenRefused` opens with reason 1, and that fails to open with one changed byte; fails today for the same reason.
- `tests/Doment.Core.Tests/HandshakeTests.cs::TokenVariantsShareKeys` (unit): the client writes ClientHello without and with a token; a HostHello made from either variant is `Accepted`; fails today for the same reason.
- `tests/Doment.Core.Tests/RetryTokenTests.cs::Intervals` (unit, `ManualClock`): a token written at t = 0 checks true for the same address at t = 9 s and t = 19 s, false at t = 20.1 s, false for another port of the same address; fails today because `RetryTokens` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. Spec section 6 "Key schedule" exactly: `H0`, `Z`, `S`, handshake keys and IVs, the two signed contents, `M`, epoch-0 `c2h` and `h2c`; the HandshakeRefused nonce is the h2c IV with its last byte XORed with 1.
2. Every peer key is checked with `P256.IsIdentityKey` or `P256.IsPoint` before use; no exception escapes `Start`, `Finish` or `OnHostHello` (catch `CryptographicException` into a status).
3. `ClientHandshake` keeps both ClientHello variants and opens a HostHello against the transcript of each; secrets are cleared after `SessionKeys` are built; `SessionKeys.Dispose` discards them.
4. `RetryTokens`: an `HMACSHA256` key drawn at construction; token = HMAC(address bytes ‖ interval number), interval = `clock.Now / (10 * clock.Frequency)`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Security tests/Doment.Core.Tests
git commit -m "feat(core): add the session handshake"
```

### Task 9: Pairing state machines

**Files:**
- Create: `src/Doment.Core/Security/PairingInitiator.cs`, `src/Doment.Core/Security/PairingResponder.cs`, `src/Doment.Core/Security/PairingCode.cs`
- Create: `tests/Doment.Core.Tests/PairingTests.cs`

**Interfaces:**
- Consumes: `IDeviceKey`, `DeviceId`, `P256` (Task 4), `KeySchedule` (Task 7), pairing formats (Task 2)
- Produces: `PairingInitiator`, `PairingResponder`, `PairStep`, `PairedPeer`, `PairingCode`

**Items:** 2

**Depends on:** Task 2, Task 4, Task 6, Task 7

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Core.Tests/PairingTests.cs::PairsWithEqualCodes` (unit): a full exchange between initiator and responder gives `Done` on both, equal codes in 0 to 999,999, each side's `PairedPeer` holding the other's id, key and name; `PairingCode.Format(492817)` is `492 817` and `Format(5)` is `000 005`; fails today because the classes do not exist.
- `tests/Doment.Core.Tests/PairingTests.cs::ManInTheMiddleCodesDiffer` (unit): 1,000 seeded runs (seeds 1 to 1,000, `SimulatedKeyStore` seeded per run) of a middle that runs its own responder toward the client and its own initiator toward the host, substituting its identity and ephemeral keys both ways; in every run the two codes differ (A7); fails today for the same reason.
- `tests/Doment.Core.Tests/PairingTests.cs::CommitmentAndBinding` (unit, theory): a PairReveal whose nonce does not match the commitment makes `OnReveal` return `Failed`; a different PairCommit after the client's PairNonce makes `OnCommit` return `Failed`; the identical PairCommit again returns `Repeat` and the same PairNonce bytes, and the pairing still completes (A7); a responder given a repeated PairHello returns `Repeat` with byte-identical PairCommit, and a PairNonce with a different nonce returns `Failed` (A20 for PairCommit); fails today for the same reason.
- `tests/Doment.Core.Tests/PairingTests.cs::RefusesBadPeers` (unit, theory): a PairHello whose client identity key equals the responder's own key gives `Failed` (A10); a PairConfirm with a changed sealed byte, and one whose signature covers another transcript, give `Failed` (A10); a PairHello with an off-curve ephemeral key gives `Failed` without an exception (A11); a client key told to fail signing makes `Confirm` return `Failed`; fails today for the same reason.
- `tests/Doment.Core.Tests/PairingTests.cs::ConfirmSealedOnce` (unit): two `Confirm` calls return byte-identical PairConfirm (A20); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. Spec section 5 "Values" and "Exchange" steps 2 to 5 as state machines, with no clocks or sockets (Tasks 14 and 17 add timing and retries): `T1`, the commitment, `T`, the code, `Z`, `P`, the four direction labels, one seal per direction with nonce = its IV and associated data = the 20-byte head, the two signed contents.
2. The initiator binds to the first PairCommit that parses for its pairing id and compares later ones byte for byte; it draws its nonce once. The responder draws its nonce once and caches PairCommit, PairReveal and PairDone.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Security tests/Doment.Core.Tests
git commit -m "feat(core): add numeric comparison pairing"
```

### Task 10: Paired lists

**Files:**
- Create: `src/Doment.Core/Security/PairedEntry.cs` (with `IPairedDeviceStore`), `src/Doment.Core/Security/PairedListFile.cs`, `src/Doment.Simulation/SimulatedPairedDevices.cs`
- Create: `tests/Doment.Core.Tests/PairedListFileTests.cs`

**Interfaces:**
- Consumes: `StateDirectory` (Task 5), `DeviceId` (Task 4)
- Produces: `PairedEntry`, `IPairedDeviceStore`, `PairedListFile`, `SimulatedPairedDevices`

**Items:** 4

**Depends on:** Task 5

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

All Linux-only, in fresh temporary directories:

- `tests/Doment.Core.Tests/PairedListFileTests.cs::RoundTrips` (unit): `Put` of two entries writes `paired-devices.json` with mode 0600 in the schema of spec section 8 (`"schema":"doment-paired/1"`, no `address` member in the agent's list, `address` in the client's), calls `renamed` once per write, and a new `Open` reads both entries back; `Put` of the same id replaces the entry; `Remove` drops it; fails today because `PairedListFile` does not exist.
- `tests/Doment.Core.Tests/PairedListFileTests.cs::RefusesBadFiles` (unit, theory): a file that does not parse, an entry whose id is not the hash of its key, a repeated id, and mode 0640 give `Corrupt`, `Corrupt`, `Corrupt` and `Exposed`; each `Detail` names the failing entry (for the entry cases) and says that removing the file un-pairs every device; the file is unchanged (A40); fails today for the same reason.
- `tests/Doment.Core.Tests/PairedListFileTests.cs::FailedWriteKeepsEntries` (unit): with a directory standing at `paired-devices.json.tmp`'s rename target (a directory named `paired-devices.json` created after `Open`), `Put` returns `Failed` with that path, and `Entries` is unchanged (A35, file part); fails today for the same reason.
- `tests/Doment.Core.Tests/PairedListFileTests.cs::ConcurrentWritersKeepBothEntries` (unit): two lists opened on one directory `Put` different entries from two threads 50 times each; a fresh `Open` holds all 100 ids (A36, lock part); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `Utf8JsonWriter` and `Utf8JsonReader` only (no reflection serialisation; NativeAOT). `pairedAt` written as `yyyy-MM-ddTHH:mm:ssZ`.
2. Each `Put` or `Remove`: take the lock (`StateDirectory.Lock`, 2 s), reload the file, apply, write a `.tmp` with mode 0600, `Flush(true)`, `File.Move(tmp, path, overwrite: true)`, call `renamed`; any failure leaves the in-memory entries as they were and returns `Failed` with the path and the message.
3. `SimulatedPairedDevices`: an in-memory list; `FailWrites` makes `Put` and `Remove` return it without changing anything.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Core.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Core/Security src/Doment.Simulation tests/Doment.Core.Tests
git commit -m "feat(core): add paired device lists"
```

### Task 11: Policy decision point and message router

**Files:**
- Create: `src/Doment.Host/PolicyDecisionPoint.cs` (with `Channel`, `Decision`), `src/Doment.Host/MessageRouter.cs`, `src/Doment.Host/HostConnection.cs`
- Create: `tests/Doment.Host.Tests/PolicyTests.cs`

**Interfaces:**
- Consumes: `DeviceId` (Task 4), `SecureType` (Task 1), `MessageType`, `SkeletonMessage` (M1)
- Produces: `Channel`, `Decision`, `PolicyDecisionPoint`, `MessageRouter`, `RouteOutcome`, `SkeletonHandler`, `HostConnection`

**Items:** 5

**Depends on:** Task 4

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

- `tests/Doment.Host.Tests/PolicyTests.cs::EveryTypeIsRoutedOrHostSent` (unit): every value of `MessageType` is in exactly one of `MessageRouter.EntryPoints` and `MessageRouter.HostSent`; every inner type of `SecureType` (`Closed`, `Denied`) is in `HostSentInner`; every type a client sends in wire format 0 (`Hello`, `Keepalive`, `Probe`, `Bye`) is an entry point exactly once (A24); fails today because `MessageRouter` does not exist.
- `tests/Doment.Host.Tests/PolicyTests.cs::RefusedChannelRunsNoHandler` (unit, theory over every `Channel`): a decision point whose capability source refuses only that channel; for every entry point mapped to it, `Route` returns `Denied` (for `Video`) or `Revoked` (for `Control`) with that channel and its registered handler does not run; every other entry point's handler runs; `Audio`, `Input`, `Clipboard`, `Files`, `Terminal` and `Power` have no entry point (A24); fails today for the same reason.
- `tests/Doment.Host.Tests/PolicyTests.cs::PairedSetDecides` (unit): an unknown device gets `NotPaired`; after `Add` it gets `Allow` for every channel under `AllChannels`; after `Remove` `NotPaired`; `Register` of `Accept` throws `ArgumentException`; fails today because `PolicyDecisionPoint` does not exist.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `PolicyDecisionPoint`: a `HashSet<DeviceId>` of paired devices plus the capability source; `NotPaired`, else `Denied` when the source refuses, else `Allow`. Used only from the receive thread.
2. `MessageRouter`: the static tables, a handler array indexed by `MessageType`, `Route` asking `Authorize(connection.Device, channel)` before calling the handler; no allocation per call.
3. `HostConnection`: public sealed, `DeviceId Device` for now (Task 12 adds the rest).

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Host tests/Doment.Host.Tests
git commit -m "feat(host): add policy decision point and router"
```

### Task 12: Host connections and sealed sessions

**Files:**
- Create: `src/Doment.Host/HostSecurity.cs`
- Modify: `src/Doment.Host/HostEndpoint.cs`, `src/Doment.Host/HostSession.cs` (sender seals with its own `RecordSealer`), `src/Doment.Host/HostConnection.cs`, `src/Doment.Agent/ListenCommand.cs` (passes a `HostSecurity` over a `SimulatedKeyStore` and an empty `SimulatedPairedDevices` with `ClearSessions = true` until Task 19), every M1 `new HostEndpoint(...)` call site in tests (`tests/Doment.Host.Tests/*.cs`, `tests/Doment.Client.Tests/*.cs`; `tests/Doment.EndToEnd.Tests` builds none) gains a `ClearSessions = true` security until Task 21
- Create: `tests/Doment.Host.Tests/SecureRawClient.cs`, `tests/Doment.Host.Tests/SecureEndpointTests.cs`

**Interfaces:**
- Consumes: `HostHandshake`, `SessionKeys`, `RecordSealer`, `RecordOpener` (Tasks 7, 8), `PolicyDecisionPoint`, `MessageRouter` (Task 11), `IPairedDeviceStore` (Task 10)
- Produces: `HostSecurity`, the new `HostEndpoint` constructor, `HostConnection`'s members, `SecureRawClient`, the log lines of spec section 11

**Items:** 3, 5

**Depends on:** Task 8, Task 10, Task 11

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

All over `SimulatedDatagramNetwork` and `SystemClock` unless named, with a `HostSecurity` whose `SimulatedPairedDevices` holds the raw client's key, in the project's non-parallel collection:

- `tests/Doment.Host.Tests/SecureEndpointTests.cs::StreamsOverTheHandshake` (unit): a `SecureRawClient` completes the handshake and sends a sealed Hello for 30 frames 64 x 64 at 60; it opens one Accept, the frames' fragments and End `Done`; every datagram the host sent, captured with a pass-through `Drop` rule, parses as HostHello or Sealed (A13, host side); the log holds `connection <id hex> open peer <addr:port> device <display id>` and, after Bye, the session close line unchanged and `connection <id hex> close peer <addr:port> device <display id> opened <n> failedOpen 0 replayed 0 wrongPeer 0 denied 0 end bye`; fails today because `HostSecurity` does not exist.
- `tests/Doment.Host.Tests/SecureEndpointTests.cs::DropsAndCounts` (unit, theory): mid-session, a sealed datagram with one changed byte, a replay of the client's last sealed datagram, the same datagram from another address, a sealed datagram for connection id 0x0BADF00D, a wire-format-0 Keepalive in the clear, and a version-1 datagram of type 27 are each dropped; the stream continues; the close line counts `failedOpen 1`, `replayed 1`, `wrongPeer 1`, and when `Run` stops the line `endpoint stop clear 1 unknownConnection 1 handshakesDropped 0` is printed followed by exactly one line `rejected type 1` (A16, A38 stop line); fails today for the same reason.
- `tests/Doment.Host.Tests/SecureEndpointTests.cs::RefusesUnpairedAndRepeats` (unit): a client whose key is not in the list gets HandshakeRefused 1 and no session, the log holds `handshake refused peer <addr:port> device <display id> reason not-paired` (A15, A38); a repeat of that ClientFinish within 5 s gets byte-identical HandshakeRefused; a repeat of a ClientHello from the same address gets byte-identical HostHello (A20); fails today for the same reason.
- `tests/Doment.Host.Tests/SecureEndpointTests.cs::DeniedVideoRunsNoHandler` (unit): with a capability source refusing `Video`, a paired client's sealed Hello gets an inner `Denied` 2, no Accept and no fragment, and the media link factory is never called (A25, host side); fails today for the same reason.
- `tests/Doment.Host.Tests/SecureEndpointTests.cs::ReplayedSessionOpensNothing` (unit): every datagram a client sent in a completed 1-second session is replayed from the same address while the connection is live and again after it closed; no second connection or session opens, the link factory is called once, and no sealed datagram from the host after the replay opens under the old session's keys (A39); fails today for the same reason.
- `tests/Doment.Host.Tests/SecureEndpointTests.cs::IdleConnectionCloses` (unit): a connection with no Hello and no datagram for 3 s closes with `end client-lost`; fails today for the same reason.
- `tests/Doment.Host.Tests/SecureEndpointTests.cs::CapAndHandshakeLines` (unit, `ManualClock`): with 64 live connections, a 65th client's ClientFinish gets no answer and the stop line counts `handshakesDropped 1`; a ClientHello with no ClientFinish, after the clock passes 5 s, logs `handshake expired peer <addr:port> device - reason timeout`; a paired client's ClientFinish whose signature covers another HostHello logs `handshake failed peer <addr:port> device <display id> reason bad-signature` and gets no connection (A38); fails today for the same reason.
- `tests/Doment.Host.Tests/SecureEndpointTests.cs::SecureThreadsDoNotAllocate` (integration, `UdpDatagramSocket` on loopback, `InProcessWorkerLink`, 1,500 frames at 120 fps of 64 x 64): `SenderSteadyAllocatedBytes` and `ReceiveSteadyAllocatedBytes` are 0 (A19, host); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `HostSecurity` per Contracts; the endpoint builds a `PolicyDecisionPoint` from `Devices.Entries` and a `MessageRouter` registering today's `Hello`, `Keepalive`, `Probe` and `Bye` handlers, which become the endpoint's only dispatch.
2. `Handle`: a version-1 datagram goes to `SecureParser`; a rejection is counted under its identifier (`rejected`); a wire-format-0 datagram is counted `clear` unless `ClearSessions`; ClientHello starts a `HostHandshake` (connection ids random, non-zero, unique among pending and live; pending forgotten 5 s after its ClientHello; cached HostHello resent for a repeat from the same address); ClientFinish completes it: `Control` authorised, else HandshakeRefused 1 kept 5 s; a pending handshake becomes at most one connection; at most 64 live connections.
3. `HostConnection`: id, peer address, device, `SessionKeys`, the receive thread's `RecordSealer`, the `RecordOpener`, counters (`opened`, `failedOpen`, `replayed`, `wrongPeer`, `denied`), its session. A Sealed datagram: no live connection → `unknownConnection`; other address → `wrongPeer`; opened plaintext goes through `SkeletonParser` and then the router; an inner version-1 message from a client is counted under `rejected`. A media session belongs to the connection whose Hello opened it.
4. `HostSession` gets the connection's `RecordDirection` and makes its own sealer on the sender thread; every send in `HostSession` and the endpoint (Accept, Busy, ProbeReply, End, fragments, Timing) seals into a preallocated 1,232-byte buffer; resent End is sealed again each time.
5. Log lines of spec section 11: connection open and close (close takes the session's end value; `client-lost` for the idle rule; `stopped` when the agent stops), `handshake <refused|failed|expired> ... reason <not-paired|bad-signature|open-failed|timeout>`, and the `endpoint stop` line followed by its `rejected <identifier> <n>` lines (Contracts "Commands"). A ClientFinish beyond the 64 live connections is counted in `handshakesDropped`.
6. With `ClearSessions` the M1 path runs unchanged (wire format 0, no handshake); every M1 call site passes `new HostSecurity(...) { ClearSessions = true }`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS, three runs of Host.Tests in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Host src/Doment.Agent tests/Doment.Host.Tests tests/Doment.Client.Tests
git commit -m "feat(host): run sessions over sealed connections"
```

### Task 13: Host handshake admission

**Files:**
- Create: `src/Doment.Host/HandshakeAdmission.cs`
- Modify: `src/Doment.Host/HostEndpoint.cs`
- Create: `tests/Doment.Host.Tests/AdmissionTests.cs`

**Interfaces:**
- Consumes: `RetryTokens` (Task 8), the endpoint of Task 12
- Produces: the admission limits and the rate-limited log lines

**Items:** 3

**Depends on:** Task 12

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 3 = 7
**Lenses:** security

- [ ] **Step 1: Write the failing test**

All with `ManualClock` driven by the test (one waiting thread: the endpoint's), datagrams injected through `SimulatedDatagramNetwork` from many addresses:

- `tests/Doment.Host.Tests/AdmissionTests.cs::RateAndPendingLimits` (unit): with the clock held still, 100 clients at 100 addresses each send a ClientHello without a token; the first 16 get HostHello and the other 84 `Retry`; each of the 84 then sends its ClientHello with its token; the host sends exactly 64 HostHellos in all and the stop line counts `handshakesDropped 36`; the log holds `handshakes dropped <n>` at most once per second (A21); fails today because the limits do not exist.
- `tests/Doment.Host.Tests/AdmissionTests.cs::PerAddressLimit` (unit): on a fresh endpoint, 5 ClientHellos without a token from one address and port (fewer than 16 pending, so no `Retry`): 4 get HostHello, the fifth gets no answer, and the stop line counts `handshakesDropped 1` (A21); fails today for the same reason.
- `tests/Doment.Host.Tests/AdmissionTests.cs::RetryUnderLoad` (unit): with 16 handshakes pending, a ClientHello without a token gets `Retry` and no HostHello (no `HostHandshake` started); the same client's ClientHello with that token gets HostHello and completes; a token written for another address, and one from two intervals ago, are refused (A21); fails today for the same reason.
- `tests/Doment.Host.Tests/AdmissionTests.cs::HandshakeLinesAreRateLimited` (unit): 10 refused handshakes in one second print one `handshake refused` line, and the next line carries a count of the 9 held back; fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. `HandshakeAdmission`: pending count total (64) and per source address with port (4); a 64-per-second token bucket; tokens checked only while 16 or more are pending, compared in constant time by `RetryTokens.Check`; a `Retry` answer takes no bucket token and no pending slot; a dropped ClientHello is counted, never answered.
2. Handshake log lines at most one per second per kind, with `(<n> held back)` appended to the next line of that kind when lines were held; `handshakes dropped <n>` at most once per second while the count rises.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Host tests/Doment.Host.Tests
git commit -m "feat(host): limit and retry handshakes under load"
```

### Task 14: Host pairing window and revocation

**Files:**
- Create: `src/Doment.Host/HostRequests.cs` (with `IPairingObserver`, `RevokeReply`), `src/Doment.Host/HostPairing.cs`
- Modify: `src/Doment.Host/HostEndpoint.cs`
- Create: `tests/Doment.Host.Tests/HostPairingTests.cs`, `tests/Doment.Host.Tests/RevokeTests.cs`

**Interfaces:**
- Consumes: `PairingResponder` (Task 9), `IPairedDeviceStore` (Task 10), `PairingOutcome`, `RevokeOutcome` (Task 3), the endpoint of Task 12
- Produces: `HostRequests`, `IPairingObserver`, `RevokeReply`

**Items:** 2, 4

**Depends on:** Task 12

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

Over `SimulatedDatagramNetwork`, a raw pairing client built from `PairingInitiator`, a recording `IPairingObserver`; `SystemClock` except the cases marked `ManualClock`, which advance it past the interval instead of waiting:

- `tests/Doment.Host.Tests/HostPairingTests.cs::PairsInsideTheWindow` (unit): `OpenPairing(120 s)` reports `Waiting(120)`; the raw client's exchange makes the observer see `Request` with the client's id and the code the client computed; after `AnswerPairing(accept)` the client receives PairDone, the store holds the client, the log holds `paired <display id> <name>`, the observer sees `Result(Paired)`, and a new handshake from that client is admitted; fails today because `HostRequests` does not exist.
- `tests/Doment.Host.Tests/HostPairingTests.cs::WindowRules` (unit, theory): a PairHello with no window open gets PairRefused 1; a second client's PairHello while a window is bound gets PairRefused 2; a second `OpenPairing` while one is open reports `WindowOpen`; after `Paired`, a new PairHello gets PairRefused 1; an unbound window reports `Expired` after its duration (`ManualClock`); `ClosePairing` from the observer fails a bound pairing (A9); fails today for the same reason.
- `tests/Doment.Host.Tests/HostPairingTests.cs::RefusalsAddNothing` (unit, theory): `AnswerPairing(decline)` sends PairRefused 3 and reports `DeclinedHere`; a PairRefused 3 from the client reports `DeclinedThere`; a client using the host's own key fails (A10); with no answer 60 s after the code the pairing fails (`ManualClock`); in each case the store is unchanged (A6, A10); fails today for the same reason.
- `tests/Doment.Host.Tests/HostPairingTests.cs::ResendsAndReplays` (unit): repeats of PairHello, PairNonce and PairConfirm get byte-identical PairCommit, PairReveal and PairDone (A20); with the PairDone dropped once after the window closed, the client's repeated PairConfirm gets it again within 60 s (A34, host part); replaying every datagram of a captured completed pairing with a new window open pairs nothing and leaves the store unchanged (A8); fails today for the same reason.
- `tests/Doment.Host.Tests/HostPairingTests.cs::ListNotWritten` (unit): with `FailWrites` set, the pairing ends with PairRefused 4 to the client and `Result(ListNotWritten, <path>, <cause>)`, and nothing is paired (A35, host part); fails today for the same reason.
- `tests/Doment.Host.Tests/RevokeTests.cs::RevokeEndsSessions` (unit): during a stream, `Revoke(<display id>)` replies `Revoked` with 1 session; the client receives inner `Closed` 1 three times, the session closes `end revoked`, the log holds `revoked <display id> sessions 1 <name>`, the store no longer holds the device, and its next handshake gets HandshakeRefused; an unknown id replies `NoDevice`; with two stored entries whose ids are built with `DeviceId.FromHash` to share a display form, that display form replies `Ambiguous` (A22, A28 in-process); fails today for the same reason.
- `tests/Doment.Host.Tests/RevokeTests.cs::RevokeWithListNotWritten` (unit): with `FailWrites` set, the reply is `ListNotWritten` with the path and the cause, and the device's sessions still end and its next handshake is refused (A35, host part); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `HostRequests`: a `ConcurrentQueue` of request records drained at each 20 ms tick on the receive thread.
2. `HostPairing`: one window at a time; spec section 5 "Exchange" steps 2 to 8 and "Pairing window" on the receive thread with a `PairingResponder`; the bound window keyed by pairing id and source address; the finished pairing's last message kept 60 s after the window closes and resent for repeats; the host never removes an entry on an unauthenticated PairRefused; `Put` failure sends PairRefused 4. On `Paired`, `PolicyDecisionPoint.Add`.
3. Revoke: resolve with `DeviceId.Match`; `Remove` from the store (a failure still continues); `PolicyDecisionPoint.Remove`; for every connection of the device send `Closed` 1 three times, close its session `end revoked`, discard its keys; reply with the count.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Host tests/Doment.Host.Tests
git commit -m "feat(host): add the pairing window and revocation"
```

### Task 15: Host control socket

**Files:**
- Create: `src/Doment.Host/HostControl.cs`
- Create: `tests/Doment.Host.Tests/HostControlTests.cs`

**Interfaces:**
- Consumes: `HostRequests`, `IPairingObserver` (Task 14), `ControlParser`, `ControlWriter` (Task 3)
- Produces: `HostControl`, `ControlStart`

**Items:** 5

**Depends on:** Task 3, Task 14

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

Linux-only, a `HostControl` on `<tmp>/control.sock` over a `HostRequests` drained by a test thread (or a real endpoint where named):

- `tests/Doment.Host.Tests/HostControlTests.cs::AdmitsOnlyAllowedPeers` (unit): with `admit` returning false, a connecting client is closed before any frame is read (its first read returns 0 bytes, the request queue stays empty) and the log holds one refusal line; `restrictSocketFile` was called once with the socket path before `Start` returned `Listening`, and the test's delegate (`if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UserRead | UserWrite);`, guarded so CA1416 accepts it in the portable test project) left `control.sock` with mode 0600 (A26); fails today because `HostControl` does not exist.
- `tests/Doment.Host.Tests/HostControlTests.cs::ServesRequests` (unit, a real `HostEndpoint` over `SimulatedDatagramNetwork`): `ListDevices` returns one `Device` frame per stored device then `DeviceListEnd`; `Revoke` of a stored idle device's display id returns `RevokeResult` `Revoked` with sessions 0 and that device's id and name, and of an unknown full id `NoDevice` with 52 zero id bytes; `OpenPairing` then a raw pairing client yields `PairingWaiting`, `PairingRequest` and, after `PairingAnswer` accept, `PairingResult` paired; fails today for the same reason.
- `tests/Doment.Host.Tests/HostControlTests.cs::ConnectionRules` (unit, theory): a malformed frame closes the connection; a fifth concurrent connection is closed at once; closing the connection that opened a window closes the window and fails a bound pairing; a stale `control.sock` file is removed at `Start`; a socket path of 108 bytes gives `PathTooLong` (A37, mechanism); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 600 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `Start`: path length check in UTF-8 bytes (> 107 → `PathTooLong`); remove a stale socket file (connect fails); bind a `UnixDomainSocketEndPoint`, call `restrictSocketFile(path)` (an exception gives `Failed`), listen; one accept thread. No Unix file-mode call in `HostControl`.
2. Per accepted connection: `admit(socket)` first, else close and log; at most 4 open; one thread each that reads frames (`ControlParser.FrameLength`, then the body), maps them to `HostRequests` calls and writes replies; an `IPairingObserver` per connection writes `PairingWaiting`, `PairingRequest`, `PairingResult` frames; on close, `ClosePairing(observer)`.
3. `Dispose` closes the listener and every connection and joins the threads within 2 s.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 600 dotnet test --project tests/Doment.Host.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Host tests/Doment.Host.Tests
git commit -m "feat(host): add the local control socket"
```

### Task 16: Client handshake and sealed session

**Files:**
- Modify: `src/Doment.Client/ClientSession.cs`, `src/Doment.Client/ClientResult.cs`
- Create: `src/Doment.Client/ClientSecurity.cs`, `tests/Doment.Client.Tests/SecureRawHost.cs`, `tests/Doment.Client.Tests/SecureSessionTests.cs`
- Modify: `tests/Doment.Client.Tests/SessionPairTests.cs` (a secure pair case beside the clear ones)

**Interfaces:**
- Consumes: `ClientHandshake`, `SessionKeys`, `RecordSealer`, `RecordOpener` (Tasks 7, 8), `SecureParser` (Task 1), the host of Tasks 12 to 14 (pair tests)
- Produces: `ClientSecurity`, `ClientSession`'s `security` parameter, `ClientResult.UntrustedKey`, `ClientResult.NoCommonSuite`, exit codes 7 and 8

**Items:** 3

**Depends on:** Task 12, Task 14

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

Over `SimulatedDatagramNetwork` with `SystemClock`, `SecureRawHost` or a real `HostEndpoint` as named:

- `tests/Doment.Client.Tests/SecureSessionTests.cs::RefusesUntrustedHosts` (unit, theory, `SecureRawHost`): a host key other than the pinned one, and a HostHello whose signature covers another ClientHello, give exit 7 with `UntrustedKey` the received display id, and no datagram is sent after the HostHello (A14, client part); a HostHello that does not open is dropped and counted and the connection continues to a valid one; fails today because `ClientSecurity` does not exist.
- `tests/Doment.Client.Tests/SecureSessionTests.cs::RefusalsExitEight` (unit, theory): HandshakeRefused gives exit 8 with no frame received (A15); with the first HandshakeRefused dropped, the client's repeated ClientFinish (byte-identical, A20) gets it again and the exit is 8, not 4 (A34); inner `Denied` 2 for the Hello gives 8 (A25, client part); `Closed` 1 after frames arrived gives 8 within 1 s; fails today for the same reason.
- `tests/Doment.Client.Tests/SecureSessionTests.cs::HelloRefusedAndRetry` (unit): an injected HelloRefused while the host answers does not end the session; with a host that answers only HelloRefused, the client sends 25 ClientHello and exits 4 with `NoCommonSuite` (A41); after a `Retry` the client resends with the token without resetting its 25 attempts and completes; fails today for the same reason.
- `tests/Doment.Client.Tests/SessionPairTests.cs::SecurePairStreams` (integration, real `HostEndpoint` with `ClearSessions` false): a paired client streams 30 frames 64 x 64 at 60, exit 0; every datagram either side sent parses as ClientHello, HostHello, ClientFinish or Sealed (A13 in-process); fails today for the same reason.
- `tests/Doment.Client.Tests/SecureSessionTests.cs::SecureThreadsDoNotAllocate` (integration, `UdpDatagramSocket` on loopback, a real `HostEndpoint`, 1,500 frames at 120 fps): `MainSteadyAllocatedBytes`, `ReceiveSteadyAllocatedBytes` and `PresentSteadyAllocatedBytes` are 0 (A19, client); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. With a non-null `security`, `Run` first runs the handshake on the main thread: ClientHello every 200 ms at most 25 times (spec section 6 rules: HelloRefused ignored until attempts run out, first `Retry` only, both variants kept, first opening HostHello accepted, later ones dropped and counted); then ClientFinish and the first sealed Hello resent every 200 ms until the first sealed datagram from the host; the Hello keeps being sealed again with a new packet number on each resend.
2. The main thread and the receive thread each make their own `RecordSealer` from `Keys.Send`; the receive thread opens with `Keys.Receive`, drops and counts failures and non-Sealed datagrams, hands plaintext to today's wire-format-0 handling, and handles inner `Closed` 1 and `Denied` by ending with exit 8.
3. Exit order of spec section 11 (`ClientResult.ExitCode`): 6, 4, 7, 8, 5, 3, 1, 0 here (2 and 9 are the command's). With a null `security` the M1 path runs unchanged.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS, three runs in a row.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Client tests/Doment.Client.Tests
git commit -m "feat(client): run sessions over the handshake"
```

### Task 17: Pairing client

**Files:**
- Create: `src/Doment.Client/PairingClient.cs`
- Create: `tests/Doment.Client.Tests/PairingClientTests.cs`, `tests/Doment.Client.Tests/KeyLeakTests.cs`

**Interfaces:**
- Consumes: `PairingInitiator` (Task 9), the host pairing of Task 14, `HostControl` (Task 15, leak test)
- Produces: `PairingClient`, `PairingClientResult`, `PairingClientOutcome`

**Items:** 1, 2

**Depends on:** Task 15, Task 16

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 3 = 7
**Lenses:** security

- [ ] **Step 1: Write the failing test**

Against a real `HostEndpoint` over `SimulatedDatagramNetwork` and `SystemClock`, its window opened through `HostRequests` with a test observer:

- `tests/Doment.Client.Tests/PairingClientTests.cs::Pairs` (unit): both sides accept; `Run` returns `Paired` with the host's id, key and name; the `confirm` callback received the same code the observer saw; fails today because `PairingClient` does not exist.
- `tests/Doment.Client.Tests/PairingClientTests.cs::Outcomes` (unit, theory): no host at the address gives `NoAnswer` after 5 s (± 0.5 s); no window gives `NotAccepting`; a window bound to another client gives `Busy` (A42 in-process); `confirm` returning false gives `DeclinedHere` and the host sees `DeclinedThere`; a host operator declining gives `Failed`; fails today for the same reason.
- `tests/Doment.Client.Tests/PairingClientTests.cs::PairConfirmResent` (unit): with the PairDone dropped once after the host's window closed, the client's repeated, byte-identical PairConfirm gets it again and both sides end paired (A34, A20); fails today for the same reason.
- `tests/Doment.Client.Tests/KeyLeakTests.cs::PrivateScalarsNeverSent` (integration): a pairing, then a 10-second 64 x 64 at 60 secure session, with every datagram captured through a pass-through `Drop` rule, and a `HostControl` over a socket in a temporary directory serving `ListDevices` and the pairing frames, its frames captured on the client side; no captured datagram or frame contains either device's 32-byte `PrivateScalar` (A4); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: FAIL to build.

- [ ] **Step 3: Implement**

1. `PairingClient.Run` on the calling thread: PairHello every 200 ms until PairCommit (5 s: `NoAnswer`); PairRefused 1 `NotAccepting`, 2 `Busy`, 3 or 4 `Failed`; PairNonce every 200 ms until PairReveal; then `confirm(host, code)`; on accept, the one PairConfirm resent every 200 ms until PairDone; on decline, PairRefused 3 and `DeclinedHere`; 60 s from the code being shown: `Failed`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Client tests/Doment.Client.Tests
git commit -m "feat(client): add the pairing client"
```

### Task 18: Client commands: pair and hosts

**Files:**
- Create: `src/Doment.Cli/ClientState.cs` (state directory, key store, `paired-hosts.json` with `client.lock`), `src/Doment.Cli/PairCommand.cs`, `src/Doment.Cli/HostsCommand.cs`
- Modify: `src/Doment.Cli/Program.cs`, `src/Doment.Cli/ConnectCommand.cs` (the `Usage` constant becomes spec section 11's two-line simulation usage; no other change until Task 22)
- Create: `tests/Doment.EndToEnd.Tests/ClientPairProcessTests.cs`, `tests/Doment.EndToEnd.Tests/HomeUntouched.cs` (an assembly fixture), `tests/Doment.EndToEnd.Tests/RawPairingHost.cs` (Contracts "Test helpers")
- Modify: `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs` (usage-line assertions only), `tests/build/walking-skeleton.acceptance.sh` (`CLI_USAGE` takes spec section 11's client usage)

**Interfaces:**
- Consumes: `PairingClient` (Task 17), `KeyFileStore`, `StateDirectory` (Task 5), `PairedListFile` (Task 10), `DeviceName` (Task 2), `PairingResponder` (Task 9, inside `RawPairingHost`)
- Produces: `doment pair`, `doment hosts`, `doment hosts remove`, `ClientState`, `RawPairingHost`

**Items:** 1, 2, 4

**Depends on:** Task 17

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 2 = 6

- [ ] **Step 1: Write the failing test**

Process tests against a `RawPairingHost` inside the test process (`tests/Doment.EndToEnd.Tests` references only `Doment.Core` and `Doment.Bench`, so no `HostEndpoint`), its key in a `KeyFileStore` under the test's temporary directory, each `doment` run with its own `--state-dir`:

- `tests/Doment.EndToEnd.Tests/ClientPairProcessTests.cs::PairsAndLists` (e2e): with an accepting `RawPairingHost`, `doment pair 127.0.0.1:<port> --yes --name laptop --state-dir <d>` prints `host <display id> <name>` (the host's `Id.Display` and `Name`), `code: <ddd ddd>` equal to `PairingCode.Format` of the host's `Code`, the prompt, `paired <display id> <name>`, exits 0; `<d>` has mode 0700 and `device-key.pem` mode 0600, and a second `doment pair` reports the same client id to the host (A1, client); `doment hosts --state-dir <d>` prints `<display id> 127.0.0.1:<port> paired <yyyy-mm-ddThh:mm:ssZ> <name>` (A36); `doment hosts remove <display id>` prints `removed <display id> <name>` and the list is empty; fails today because `pair` is not a command.
- `tests/Doment.EndToEnd.Tests/ClientPairProcessTests.cs::Exits` (e2e, theory): a `RawPairingHost` that is not accepting makes `doment pair` exit 5 (the one process check of the `PairingClientOutcome` mapping; `NoAnswer` and `Busy` are tested in-process in Task 17; A42); answering `n` on standard input exits 3 and adds nothing (A6, client side); `--name` with a control character exits 2 with the usage line (A11); `hosts remove` of an unknown id exits 4; fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/ClientPairProcessTests.cs::ConcurrentPairsKeepBothHosts` (e2e): two `doment pair --yes` runs at once on one state directory against two `RawPairingHost`s leave both hosts in `doment hosts` (A36); fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/ClientPairProcessTests.cs::ListWriteFails` (e2e): the host's `BeforeDone` creates a directory at `<d>/paired-hosts.json`; `doment pair --yes` exits 6, and its standard error names `<d>/paired-hosts.json`, the cause, and says that the host may list this device and that pairing again replaces the entry (spec section 5 step 8; A35, client part); fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/HomeUntouched.cs` (assembly fixture): records the existence and listing of `$HOME/.local/share/doment` and `$XDG_DATA_HOME/doment` before the module's tests, then sets `XDG_DATA_HOME` for the test process to a fresh temporary directory (so a child process started without `--state-dir` before Task 22 never reaches the real directories), and fails the run when either recorded directory changed after the tests (A37); a test `DefaultsUseXdg` runs `doment hosts` with `XDG_DATA_HOME` set to a temporary directory and asserts it creates `<tmp>/doment/client` there; fails today because `hosts` is not a command.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. `ClientState`: resolve the directory (`StateDirectory.Resolve(..., "client", Environment.GetEnvironmentVariable)`), open the `KeyFileStore` and `PairedListFile` (`paired-hosts.json`, `client.lock`); any state error prints the path and the cause and returns exit 9.
2. `PairCommand`: spec section 11 output and exits; the prompt `accept? [y/N] ` read from standard input (`y` or `yes`, any case); `--yes` prints the prompt and answers yes; the host entry written with the address paired at; a list write failure after PairDone exits 6 with the file, the cause and the note of spec section 5 step 8.
3. `HostsCommand`: list and remove with `DeviceId.Match`.
4. `Program.cs` dispatches `pair` and `hosts`; the simulation usage line becomes spec section 11's, and `CLI_USAGE` in `tests/build/walking-skeleton.acceptance.sh` with it.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 bash -c 'time dotnet test --project tests/Doment.EndToEnd.Tests -c Release' && timeout 2400 bash tests/build/walking-skeleton.acceptance.sh`
Expected: PASS; the module's wall time is within 240 s (over it: stop and raise an AMEND to move process tests in-process, never a raised limit).

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Cli tests/Doment.EndToEnd.Tests tests/build/walking-skeleton.acceptance.sh
git commit -m "feat(cli): add pair and hosts commands"
```

### Task 19: Agent state and listen

**Files:**
- Create: `src/Doment.Agent/AgentState.cs` (state directory, `agent.lock`, `KeyFileStore` with `DirectorySync`, `PairedListFile` with `DirectorySync`, the `HostControl` admit function over `PeerCredentials`)
- Modify: `src/Doment.Agent/ListenCommand.cs` (`--state-dir`, `--name`, exit 3, `device` line, the control socket; sessions still `ClearSessions = true` until Task 22), `src/Doment.Agent/Program.cs`
- Create: `tests/Doment.EndToEnd.Tests/AgentStateProcessTests.cs`
- Modify: `tests/Doment.EndToEnd.Tests/AgentProcessTests.cs` (usage-line assertions and `--state-dir` only), `tests/build/walking-skeleton.acceptance.sh` (`AGENT_USAGE` takes spec section 11's agent usage), and the four build suites `tests/build/walking-skeleton.acceptance.sh`, `walking-skeleton.qa.acceptance.sh`, `measurement-harness.acceptance.sh`, `measurement-harness.qa.acceptance.sh` (each gains `export XDG_DATA_HOME="$(mktemp -d)"` at its top, so the agents their scenarios start before Task 23 keep their state out of `$HOME`; Global Constraints)

**Interfaces:**
- Consumes: `KeyFileStore`, `StateDirectory` (Task 5), `PeerCredentials`, `DirectorySync` (Task 6), `PairedListFile` (Task 10), `HostSecurity`, `HostEndpoint` (Task 12), `HostControl` (Task 15)
- Produces: `AgentState`, the listen surface of spec section 11

**Items:** 1, 4, 5

**Depends on:** Task 15, Task 18

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

Process tests, each with a fresh state directory under the test's temporary directory:

- `tests/Doment.EndToEnd.Tests/AgentStateProcessTests.cs::FirstRunCreatesIdentity` (e2e): `doment-agent listen --port 0 --state-dir <d>` prints `device <display id> <name>` before `listening`, creates `<d>` 0700, `device-key.pem` 0600 and `control.sock` 0600; a second run after SIGTERM prints the same id (A1, agent); fails today because `--state-dir` is a usage error.
- `tests/Doment.EndToEnd.Tests/AgentStateProcessTests.cs::StateErrors` (e2e, theory): directory mode 0750, key mode 0640, a key file holding `x`, a `paired-devices.json` that does not parse, one with mode 0640, a `--state-dir` whose `control.sock` path is 108 bytes, and a second `listen` on a directory in use each exit 3, name the path, and leave the files unchanged; the long path prints `control socket path <path> is longer than 107 bytes` (A2, A27, A37, A40 for listen); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. `AgentState.Open(string? stateDir)`: resolve, take `agent.lock` for the whole run (held: exit 3), open the key with `DirectorySync.TrySync` as `directoryCreated`, open the list with it as `renamed`; every failure prints the path and the cause.
2. `ListenCommand`: parse `--state-dir` and `--name` (`DeviceName.FromText`, empty → usage; default `DeviceName.FromMachineName(Environment.MachineName)`); print `device <display id> <name>`; start `HostControl` on `<dir>/control.sock` with `restrictSocketFile = FileModes.OwnerOnly` and `admit = socket => PeerCredentials.TryGetUid(socket, out uint uid) && (uid == 0 || uid == PeerCredentials.EffectiveUid)` (`PathTooLong` and `Failed` → exit 3); then `listening` as today and `HostEndpoint` with the real `HostSecurity` (`ClearSessions = true` until Task 22).
3. The simulation usage line becomes spec section 11's, and `AGENT_USAGE` in `tests/build/walking-skeleton.acceptance.sh` with it; the four build suites gain their `XDG_DATA_HOME` export. The M1 C# process tests that start `listen` without `--state-dir` (`ClientProcessTests`, `walking-skeleton.acceptance.cs`, `measurement-harness.acceptance.cs`, the bench and harness scenarios) resolve under the `HomeUntouched` fixture's `XDG_DATA_HOME` until Task 22.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 bash -c 'time dotnet test --project tests/Doment.EndToEnd.Tests -c Release' && timeout 2400 bash tests/build/walking-skeleton.acceptance.sh`
Expected: PASS; the module's wall time is within 240 s (over it: stop and raise an AMEND, never a raised limit).

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Agent tests/Doment.EndToEnd.Tests tests/build/walking-skeleton.acceptance.sh tests/build/walking-skeleton.qa.acceptance.sh tests/build/measurement-harness.acceptance.sh tests/build/measurement-harness.qa.acceptance.sh
git commit -m "feat(agent): add state directory and control socket"
```

### Task 20: Agent commands: pair, devices and revoke

**Files:**
- Create: `src/Doment.Agent/ControlClient.cs` (the client side of `control.sock`), `src/Doment.Agent/PairCommand.cs`, `src/Doment.Agent/DevicesCommand.cs`
- Modify: `src/Doment.Agent/Program.cs`
- Create: `tests/Doment.EndToEnd.Tests/PairedState.cs` (class fixture), `tests/Doment.EndToEnd.Tests/AgentPairProcessTests.cs`

**Interfaces:**
- Consumes: `AgentState` (Task 19), `ControlParser`, `ControlWriter` (Task 3), `PairedListFile` (Task 10), `doment pair` (Task 18)
- Produces: `doment-agent pair`, `devices`, `devices revoke`; `PairedState`

**Items:** 2, 4

**Depends on:** Task 19

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

Process tests with `listen`, `doment-agent pair` and `doment pair`, each test in fresh state directories:

- `tests/Doment.EndToEnd.Tests/AgentPairProcessTests.cs::BothAccept` (e2e): `doment-agent pair --state-dir <a> --yes` prints `waiting for a device (120 s)`, `<display id> <name> wants to pair`, `code: <ddd ddd>`, the prompt and `paired <display id> <name>`; `doment pair --yes` prints the same `code:` line; both exit 0; `doment-agent devices` prints `<client display id> paired <timestamp> <name>` and `doment hosts` the agent (A5, A28 listing); fails today because `pair` is not an agent command.
- `tests/Doment.EndToEnd.Tests/AgentPairProcessTests.cs::Declines` (e2e, theory): the agent answering `n` exits 3 and the client 6; the client answering `n` exits 3 and the agent 6; both lists are unchanged (A6); fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/AgentPairProcessTests.cs::PairExits` (e2e, theory): no `listen` on the directory exits 1; `--timeout 10` with no client exits 4 after 10 s; a second `pair` while a window is open exits 5 (A27); `--timeout 9` exits 2; fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/AgentPairProcessTests.cs::RevokeOffline` (e2e): with no agent running, `doment-agent devices revoke <display id>` prints `revoked <display id> sessions 0 <name>`, exits 0, and `devices` no longer lists it (A23, file part); a revoke of an unknown id exits 4 (A28); fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/AgentPairProcessTests.cs::ListNotWritten` (e2e): with a directory created at `<a>/paired-devices.json` after `listen` started, a pairing ends with the agent exiting 6 naming the file and the cause and the client exiting 6; the agent's list is unchanged (A35, pairing part); fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/PairedState.cs` provides, per test class, one agent and one client directory paired through these commands, and `CopyTo(string root)` that copies both into fresh directories with modes 0700 and 0600 kept; its own check: two copies report the same ids.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. `ControlClient`: connect to `<dir>/control.sock` with a 2 s timeout; read and write frames with `ControlParser`/`ControlWriter`; a refused or missing socket means no agent.
2. `PairCommand` (`--timeout` 10 to 600, default 120): `OpenPairing`, print the lines of spec section 11 from `PairingWaiting` and `PairingRequest`, read the answer (or `--yes`), send `PairingAnswer`, map `PairingResult` to exits 0, 3, 4, 5, 6; no agent answering: exit 1.
3. `DevicesCommand`: through the socket when the agent answers; else under `agent.lock` (retried 2 s) with `PairedListFile` directly; outputs and exits of spec section 11.
4. `Program.cs` dispatches `pair` and `devices`.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 bash -c 'time dotnet test --project tests/Doment.EndToEnd.Tests -c Release'`
Expected: PASS; the module's wall time is within 240 s (over it: stop and raise an AMEND, never a raised limit).

- [ ] **Step 5: Commit**

```bash
git add src/Doment.Agent tests/Doment.EndToEnd.Tests
git commit -m "feat(agent): add pair, devices and revoke"
```

### Task 21: In-process M1 suites over the handshake

**Files:**
- Modify: `tests/Doment.Host.Tests/HostEndpointTests.cs`, `tests/Doment.Host.Tests/walking-skeleton.acceptance.cs`, `tests/Doment.Host.Tests/measurement-harness.acceptance.cs` (raw clients through `SecureRawClient`), `tests/Doment.Client.Tests/ClientSessionTests.cs`, `tests/Doment.Client.Tests/SessionPairTests.cs`, `tests/Doment.Client.Tests/walking-skeleton.acceptance.cs`, `tests/Doment.Client.Tests/measurement-harness.acceptance.cs` (raw hosts through `SecureRawHost`); the Protocol test project's acceptance classes play no raw peer and stay unchanged (Assumptions)

**Interfaces:**
- Consumes: `SecureRawClient` (Task 12), `SecureRawHost` (Task 16)
- Produces: none

**Items:** 3

**Depends on:** Task 17

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 1 = 5

- [ ] **Step 1: No new test, because the converted M1 tests are the check: each keeps every assertion about frames, fragments, timing, reports, rejection counters and exit codes, and must pass over a real handshake (spec section 12)**

- [ ] **Step 2: Run the suites before converting**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release; timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release`
Expected: PASS (the baseline the conversion keeps).

- [ ] **Step 3: Convert**

1. Every raw client in Host.Tests sends and receives through `SecureRawClient`; every raw host in Client.Tests through `SecureRawHost`; byte-level assertions apply to the plaintext.
2. Every `HostSecurity` these suites build has `ClearSessions` false; `git grep -n ClearSessions tests/Doment.Host.Tests tests/Doment.Client.Tests tests/Doment.Protocol.Tests` returns nothing.

- [ ] **Step 4: Run the suites**

Run: `timeout 900 dotnet test --project tests/Doment.Host.Tests -c Release && timeout 900 dotnet test --project tests/Doment.Client.Tests -c Release && timeout 600 dotnet test --project tests/Doment.Protocol.Tests -c Release`
Expected: PASS, and `git diff --stat` on these files shows no removed assertion lines about frames, timing or counters (reviewed by reading the diff).

- [ ] **Step 5: Commit**

```bash
git add tests/Doment.Host.Tests tests/Doment.Client.Tests
git commit -m "test: run in-process M1 suites over the handshake"
```

### Task 22: Secure listen and connect cut-over

**Files:**
- Modify: `src/Doment.Host/HostSecurity.cs` and `src/Doment.Host/HostEndpoint.cs` (delete `ClearSessions` and the clear path), `src/Doment.Client/ClientSession.cs` (`security` required), `src/Doment.Agent/ListenCommand.cs`, `src/Doment.Cli/ConnectCommand.cs` (`--host`, `--state-dir`, exits 9, 7, 8; the pinned entry of spec section 6)
- Modify: `tests/Doment.EndToEnd.Tests/ClientProcessTests.cs`, `AgentProcessTests.cs`, `walking-skeleton.acceptance.cs`, `measurement-harness.acceptance.cs`, `HarnessScenarioTests.cs`, `BenchScenarioTests.cs` (each class uses `PairedState`; `--state-dir` per test), `tools/harness/clean.json`, `tools/harness/offset.json` (spec section 12)
- Create: `tests/Doment.EndToEnd.Tests/SecureConnectProcessTests.cs`

**Interfaces:**
- Consumes: everything above
- Produces: the final `HostSecurity` and `ClientSession` signatures (no transitional members)

**Items:** 3, 4

**Depends on:** Task 20, Task 21

**Evaluation:** files 1 - spec 2 - coupling 2 - risk 3 = 8
**Lenses:** security

- [ ] **Step 1: Write the failing test**

Process tests from `PairedState` copies:

- `tests/Doment.EndToEnd.Tests/SecureConnectProcessTests.cs::Trust` (e2e, theory): connect exits 7 printing the destination and the received display id when the host is not in `paired-hosts.json`; when a second paired host answers on the first host's recorded address; when `--host` names an id with no entry; and after `doment hosts remove` (A14, A36); with `--host` naming the second host the same connection exits 0 (A14); fails today because `connect` has no `--host`.
- `tests/Doment.EndToEnd.Tests/SecureConnectProcessTests.cs::Refusals` (e2e): an unpaired client exits 8 without a frame and `listen` prints `handshake refused ... reason not-paired` (A15, A38); a key with mode 0640 and a `paired-hosts.json` that does not parse exit 9 before sending anything (A2, A40 for connect); fails today for the same reason.
- `tests/Doment.EndToEnd.Tests/SecureConnectProcessTests.cs::RevokeMidStream` (e2e): during `connect --duration 20`, `doment-agent devices revoke <id>` makes `listen` print the session close line with `end revoked` and `connect` exit 8, both within 5 s of the revoke command starting; `devices` no longer lists it (A22); after an offline revoke, the next `listen` refuses that client (A23); with a directory created at `<a>/paired-devices.json` while the agent runs, `devices revoke` prints the file and the cause, exits 1, the client's session still ends and its next `connect` exits 8 (A35); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 900 dotnet test --project tests/Doment.EndToEnd.Tests -c Release`
Expected: FAIL.

- [ ] **Step 3: Implement**

1. Delete `ClearSessions` and every wire-format-0-in-the-clear branch; `ClientSession`'s `security` becomes non-nullable; convert the remaining clear call sites in `Doment.EndToEnd.Tests`; `git grep -n ClearSessions` returns nothing.
2. `ConnectCommand`: `ClientState` (exit 9 before sending), the pinned entry (`--host` via `DeviceId.Match`, else the one entry whose `address` equals the destination; with none or several the handshake runs with an empty `HostKey`, and with none, several or another key the exit is 7, printing the destination and the received display id), exit order of spec section 11. A13 is covered in-process (Task 12 `StreamsOverTheHandshake`, Task 16 `SecurePairStreams`).
3. M1 process tests pair once per class through `PairedState` and pass `--state-dir`; `clean.json` and `offset.json`: the agent node runs a retrying `doment-agent pair --yes --state-dir st` in the background, then execs `listen --state-dir st`; the client node waits for the agent's `waiting for a device` line in `../agent.log`, runs `doment pair 10.0.0.1:9300 --yes --state-dir st`, then `connect ... --state-dir st` as before.
4. No assertion about frames, fragments, timing, reports, rejection counters or existing exit codes changes.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 900 bash -c 'time dotnet test --project tests/Doment.EndToEnd.Tests -c Release'`
Expected: PASS; wall time recorded for Task 25.

- [ ] **Step 5: Commit**

```bash
git add src tests/Doment.EndToEnd.Tests tools/harness
git commit -m "feat(sessions): require the handshake on every session"
```

### Task 23: Build suites follow the commands

**Files:**
- Modify: `tests/build/walking-skeleton.acceptance.sh` (pairing before `connect`; `t_A16` extended for A31), `tests/build/walking-skeleton.qa.acceptance.sh`, `tests/build/measurement-harness.acceptance.sh` (its inline scenario's agent passes `--state-dir st`, and pairs as `clean.json` does), `tests/build/measurement-harness.qa.acceptance.sh` (`--state-dir` and pairing where it starts an agent or a client)

**Interfaces:**
- Consumes: the commands of Tasks 18 to 22
- Produces: none

**Items:** 3

**Depends on:** Task 22

**Evaluation:** files 1 - spec 2 - coupling 1 - risk 1 = 5

- [ ] **Step 1: Extend the test `tests/build/walking-skeleton.acceptance.sh::t_A16`**

- `tests/build/walking-skeleton.acceptance.sh::t_A16` (integration): a release build of `doment-agent` answers `pair`, `devices`, `listen --state-dir x` and `pair --yes`, and of `doment` answers `pair`, `hosts` and `connect --host x`, each with `usage: <name> [--version | --help]` on standard error and exit 2 (A31); fails today because the case checks only `listen` and `connect`.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 2400 bash tests/build/walking-skeleton.acceptance.sh`
Expected: FAIL on the scenarios that run `connect` without pairing (Task 22) and on the extended `t_A16` rows.

- [ ] **Step 3: Implement**

1. Every scenario that runs `connect` pairs first with `--state-dir st` on both nodes; the extended `t_A16` rows (`AGENT_USAGE` and `CLI_USAGE` already changed in Tasks 18 and 19).
2. The measurement-harness suites as Files says.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 2400 bash tests/build/walking-skeleton.acceptance.sh && timeout 2400 bash tests/build/measurement-harness.acceptance.sh && timeout 3600 bash tests/build/walking-skeleton.qa.acceptance.sh && timeout 3600 bash tests/build/measurement-harness.qa.acceptance.sh && timeout 900 tools/harness.sh run clean --out "$(mktemp -d)"`
Expected: PASS; the harness exits 0 and its report has `exitCode` 0, and `shown` and `onTime` each at least 98% of the A30 baseline Task 1 recorded on register row 3 (A30).

- [ ] **Step 5: Commit**

```bash
git add tests/build
git commit -m "test(build): pair before connecting in suites"
```

### Task 24: Build rule DOMENT034

**Files:**
- Modify: `build/Doment.PortableCheck.cs` (a finding for `Doment.Protocol` only), `build/Doment.Platform.targets` (an `Error` with code DOMENT034 when `Doment.Protocol` sets `AllowUnsafeBlocks` to true)
- Modify: `tests/build/run.sh` (two cases, each registered with `CASES+=(<name>)` before its `case_<name>` function; the runner takes one regex filter as its first argument)

**Interfaces:**
- Consumes: none
- Produces: DOMENT034

**Items:** 7

**Depends on:** none

**Evaluation:** files 1 - spec 2 - coupling 0 - risk 2 = 5

- [ ] **Step 1: Write the failing test**

- `tests/build/run.sh::case_protocol_unsafe_references` (integration): a fixture project named `Doment.Protocol` (fixture_project, net10.0) is built once per banned reference — `System.Runtime.CompilerServices.Unsafe.As`, `MemoryMarshal.GetReference`, `Marshal.SizeOf<int>()`, `NativeMemory.Alloc`, `CollectionsMarshal.AsSpan`, `Vector128.LoadUnsafe`, and a `List<int> x = [a, b];` collection expression — and each build fails with exactly one `error DOMENT034: Doment.Protocol references <type or member> (directly, or through code the compiler generates for a collection expression or a params span call); code that parses unauthenticated input stays safe`; the same source in a fixture named `Other.Lib` builds clean (A29); fails today because no check emits DOMENT034.
- `tests/build/run.sh::case_protocol_allow_unsafe_blocks` (integration): a `Doment.Protocol` fixture with `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` fails with one DOMENT034 error naming `AllowUnsafeBlocks` (A29); fails today for the same reason.

- [ ] **Step 2: Run test to verify it fails**

Run: `timeout 2400 bash tests/build/run.sh '^protocol_'`
Expected: FAIL (no DOMENT034).

- [ ] **Step 3: Implement**

1. `DomentPortableAssemblyCheck`: when `ProjectName == "Doment.Protocol"`, scan TypeRefs for the five banned types and MemberRefs named `LoadUnsafe`, `StoreUnsafe`, `LoadAligned`, `StoreAligned`, `LoadAlignedNonTemporal`, `StoreAlignedNonTemporal` on `System.Numerics.Vector`, `Vector<T>`, `Vector64` to `Vector512`; log each as DOMENT034 with the spec section 13 text.
2. `System.Security.UnverifiableCodeAttribute`: look for a project setting other than `AllowUnsafeBlocks` that turns unsafe code on; if one exists, add a fixture that reaches the attribute check through it; if none, drop the attribute check and add one line to `docs/architecture.md`'s DOMENT034 row saying why (spec section 13).
3. Record in the task's commit body which constructs emitted banned references when built (the collection expression case and any `params` span call tried).
4. Then build the real tree: `Doment.Protocol` builds clean.

- [ ] **Step 4: Run test to verify it passes**

Run: `timeout 2400 bash tests/build/run.sh '^protocol_' && timeout 1500 bash build/check.sh build portable`
Expected: PASS; `check: 2 steps run, 0 failed`.

- [ ] **Step 5: Commit**

```bash
git add build tests/build/run.sh
git commit -m "feat(build): reject pointer calls in Doment.Protocol"
```

### Task 25: Architecture record, test time and register

**Files:**
- Modify: `docs/architecture.md` (every change of spec section 14's list), `docs/dforge/registers/2026-12-03-device-identity-sessions.md` (through `scripts/register`)

**Interfaces:**
- Consumes: everything above
- Produces: none

**Items:** 6

**Depends on:** Task 23, Task 24

**Evaluation:** files 1 - spec 1 - coupling 0 - risk 0 = 2

- [ ] **Step 1: No new test, because the record is prose no script parses except `tests/build/architecture-decisions.acceptance.sh`, which Step 4 runs**

- [ ] **Step 2: Measure the end-to-end module (A32)**

Run: `timeout 900 bash -c 'time dotnet test --project tests/Doment.EndToEnd.Tests -c Release'` twice.
Expected: PASS, each within 240 s. If either run exceeds 240 s, stop and raise it (an AMEND to move process tests in-process, never a raised limit).

- [ ] **Step 3: Write the record**

1. `docs/architecture.md`: the Module map and Solution, Walking skeleton, the diagnostics table (DOMENT034), Platform seams and build order (device key storage row and the Unix file-mode exception), Process model (control socket and its access rule), a new section "Device identity, pairing and encrypted sessions" recording spec sections 4 to 11 in brief, and Rules handed to later epics (the met rule removed, the seven new ones added) — each as spec section 14 lists.
2. Register: note the two A32 times on row 3, keeping the A30 baseline in the note (`bash /root/.claude-alt2/plugins/cache/darkraise/dforge/5.4.0/scripts/register set docs/dforge/registers/2026-12-03-device-identity-sessions.md 3 planned --note "A32 <date>: <t1> s, <t2> s; A30 clean baseline: ..."`).
3. A33's citations: confirm that the Acceptance cells of rows 1 to 5 (R14 to R18) and rows 6 and 7 cite the statements the spec maps to them (row 1 `A1-A4`, row 2 `A5-A11, A20, A31, A34, A35, A42`, row 3 `A12-A21, A30, A32, A34, A37-A39, A41`, row 4 `A22, A23, A28, A35, A36, A40`, row 5 `A24-A27`, row 6 `A3, A33`, row 7 `A29`), correct any that differ with `scripts/register set`, and run `bash /root/.claude-alt2/plugins/cache/darkraise/dforge/5.4.0/scripts/register check docs/dforge/registers/2026-12-03-device-identity-sessions.md`.

- [ ] **Step 4: Run the checks**

Run: `timeout 2400 bash tests/build/architecture-decisions.acceptance.sh && bash /root/.claude-alt2/plugins/cache/darkraise/dforge/5.4.0/scripts/register check docs/dforge/registers/2026-12-03-device-identity-sessions.md`
Expected: PASS; the register check reports no error.

- [ ] **Step 5: Commit**

```bash
git add docs/architecture.md docs/dforge/registers/2026-12-03-device-identity-sessions.md
git commit -m "docs(architecture): record device identity and sessions"
```
