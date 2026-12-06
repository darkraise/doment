# Review record: 2026-12-03-device-identity-sessions

Plan: docs/dforge/plans/2026-12-03-device-identity-sessions.md
Retained: 2026-12-06

Review depth: full (spec,task-risk:4)
Acceptance QA: complete — 40 pass, 0 fail, 0 flaky, 0 cannot-test, 2 demo
final review lens security — 0 Critical, 1 Important, 5 Minor; fixed 5, rejected 2
final review lens silent-failures — 0 Critical, 2 Important, 4 Minor; fixed 4, rejected 1
final review lens test-quality — 0 Critical, 5 Important, 3 Minor; fixed 8, rejected 0
final review lens code-quality — 0 Critical, 1 Important, 8 Minor; fixed 7, rejected 3; parts lang-bash=0,lang-csharp=3,type-design=5,docs-comments=2
Test ratio: 14252 test / 8246 code lines (013dfbc..c0e4923)
Final review: clean (commits 013dfbc..c0e4923)

## Amendments

## A1 — Task 12
Reason: Spec section 7 counts short and other-magic datagrams as `clear`; the plan routes them to `rejected`.
Cost if wrong: One extra branch ahead of the parser.
### Old
````text
2. `Handle`: a version-1 datagram goes to `SecureParser`; a rejection is counted under its identifier (`rejected`); a wire-format-0 datagram is counted `clear` unless `ClearSessions`; ClientHello starts a `HostHandshake` (connection ids random, non-zero, unique among pending and live; pending forgotten 5 s after its ClientHello; cached HostHello resent for a repeat from the same address); ClientFinish completes it: `Control` authorised, else HandshakeRefused 1 kept 5 s; a pending handshake becomes at most one connection; at most 64 live connections.
````
### New
````text
2. `Handle`: a datagram that is not version 1 (shorter than 4 bytes, magic other than `D` `M`, or third byte not 1, which includes every wire-format-0 datagram) is counted `clear` before any parsing, so `short`, `magic` and `version` never appear as `rejected` counts (spec section 7); with `ClearSessions` the M1 path handles such datagrams unchanged instead; every other datagram goes to `SecureParser`, and a rejection is counted under its identifier (`rejected`); ClientHello starts a `HostHandshake` (connection ids random, non-zero, unique among pending and live; pending forgotten 5 s after its ClientHello; cached HostHello resent for a repeat from the same address); ClientFinish completes it: `Control` authorised, else HandshakeRefused 1 kept 5 s; a pending handshake becomes at most one connection; at most 64 live connections.
````

## A2 — Task 12
Reason: Task 13's 64-per-second bucket would drop the 65th ClientHello of this test and turn it red.
Cost if wrong: One clock step in a test.
### Old
````text
- `tests/Doment.Host.Tests/SecureEndpointTests.cs::CapAndHandshakeLines` (unit, `ManualClock`): with 64 live connections, a 65th client's ClientFinish gets no answer and the stop line counts `handshakesDropped 1`; a ClientHello with no ClientFinish, after the clock passes 5 s, logs `handshake expired peer <addr:port> device - reason timeout`; a paired client's ClientFinish whose signature covers another HostHello logs `handshake failed peer <addr:port> device <display id> reason bad-signature` and gets no connection (A38); fails today for the same reason.
````
### New
````text
- `tests/Doment.Host.Tests/SecureEndpointTests.cs::CapAndHandshakeLines` (unit, `ManualClock`): with 64 live connections (each from its own address, each handshake completed before the next ClientHello is sent, so at most one is ever pending, and the clock advanced 1 s before the 65th ClientHello, so Task 13's 64-per-second bucket and its `Retry` at 16 pending never apply and this test passes unchanged after Task 13; 1 s stays under the 3-second idle rule), a 65th client's ClientFinish gets no answer and the stop line counts `handshakesDropped 1`; a ClientHello with no ClientFinish, after the clock passes 5 s, logs `handshake expired peer <addr:port> device - reason timeout`; a paired client's ClientFinish whose signature covers another HostHello logs `handshake failed peer <addr:port> device <display id> reason bad-signature` and gets no connection (A38); fails today for the same reason.
````

## A3 — Task 22
Reason: Spec section 6 and A41 require `no common suite` on standard error, and no task prints it.
Cost if wrong: One line in `ConnectCommand`.
### Old
````text
2. `ConnectCommand`: `ClientState` (exit 9 before sending), the pinned entry (`--host` via `DeviceId.Match`, else the one entry whose `address` equals the destination; with none or several the handshake runs with an empty `HostKey`, and with none, several or another key the exit is 7, printing the destination and the received display id), exit order of spec section 11. A13 is covered in-process (Task 12 `StreamsOverTheHandshake`, Task 16 `SecurePairStreams`).
````
### New
````text
2. `ConnectCommand`: `ClientState` (exit 9 before sending), the pinned entry (`--host` via `DeviceId.Match`, else the one entry whose `address` equals the destination; with none or several the handshake runs with an empty `HostKey`, and with none, several or another key the exit is 7, printing the destination and the received display id), exit order of spec section 11; when `ClientResult.NoCommonSuite` is set (exit 4), it prints `no common suite` on standard error (spec section 6, A41). A13 is covered in-process (Task 12 `StreamsOverTheHandshake`, Task 16 `SecurePairStreams`).
````

## A4 — Task 1
Reason: Register row 3 is in state `doing`; `set ... planned` would move it back.
Cost if wrong: None; the note is unchanged.
### Old
````text
Run: `timeout 900 bash -c 'time dotnet test --project tests/Doment.EndToEnd.Tests -c Release'` twice, then `timeout 900 tools/harness.sh run clean --out "$(mktemp -d)"` and read `requested`, `shown` and `onTime` from the report whose path it prints. Record them with `bash /root/.claude-alt2/plugins/cache/darkraise/dforge/5.4.0/scripts/register set docs/dforge/registers/2026-12-03-device-identity-sessions.md 3 planned --note "A32 baseline <date>: <t1> s, <t2> s of 240 s; A30 clean baseline: requested <r> shown <s> onTime <o>"`. Expected: both test runs pass; the harness exits 0.
````
### New
````text
Run: `timeout 900 bash -c 'time dotnet test --project tests/Doment.EndToEnd.Tests -c Release'` twice, then `timeout 900 tools/harness.sh run clean --out "$(mktemp -d)"` and read `requested`, `shown` and `onTime` from the report whose path it prints. Record them with `bash /root/.claude-alt2/plugins/cache/darkraise/dforge/5.4.0/scripts/register set docs/dforge/registers/2026-12-03-device-identity-sessions.md 3 doing --note "A32 baseline <date>: <t1> s, <t2> s of 240 s; A30 clean baseline: requested <r> shown <s> onTime <o>"` (row 3 is already in state `doing`; keep it). Expected: both test runs pass; the harness exits 0.
````

## A5 — Task 24
Reason: Step 3.2 edits a DOMENT034 row that only Task 25 creates, and Task 24's commit does not stage `docs/architecture.md`.
Cost if wrong: Task 25 finds the row already present and keeps it.
### Old
````text
2. `System.Security.UnverifiableCodeAttribute`: look for a project setting other than `AllowUnsafeBlocks` that turns unsafe code on; if one exists, add a fixture that reaches the attribute check through it; if none, drop the attribute check and add one line to `docs/architecture.md`'s DOMENT034 row saying why (spec section 13).
````
### New
````text
2. `System.Security.UnverifiableCodeAttribute`: look for a project setting other than `AllowUnsafeBlocks` that turns unsafe code on; if one exists, add a fixture that reaches the attribute check through it; if none, drop the attribute check. Either way, this task adds the DOMENT034 row to `docs/architecture.md`'s diagnostics table (the code and its rule in one line, plus, when the attribute check was dropped, one line saying why, spec section 13) and stages it with `git add docs/architecture.md` in Step 5; Task 25 keeps that row as it finds it.
````

## A6 — Task 4
Reason: `SeamMembers` as specified fails against the seam: `Dispose` returns `void`, `GetMembers` omits the inherited `Dispose`, and `out IDeviceKey?` is a by-ref type.
Cost if wrong: None; the intent is unchanged.
### Old
````text
- `tests/Doment.Core.Tests/DeviceKeyStoreContract.cs` (abstract, run by `SimulatedKeyStoreTests` here and `KeyFileStoreTests` in Task 5; its abstract members are `protected abstract IDeviceKeyStore CreateStore()` and `protected abstract IEnumerable<IDeviceKeyStore> FailingStores()`, each failing store made to fail in one way: `SimulatedKeyStore` with `OpenStatus` set to each status other than `Ok`, `KeyFileStore` on an exposed directory, an exposed file and a corrupt file), cases (A3): `SecondOpenGivesSameKey` — two `Open` calls give `Ok`, equal `Id` and equal 91-byte `PublicKey`; `SignatureVerifies` — `Sign` returns `Ok`, `P256.Verify` accepts the 64-byte signature and refuses it after one changed byte of content or signature; `FailuresCarryPathAndDetail` — `Open` on every store of `FailingStores()` returns a status other than `Ok` with non-null `Path` and `Detail` and a null key; `SeamMembers` — reflection finds exactly `Open` on `IDeviceKeyStore` and exactly `Id`, `PublicKey`, `Sign` and `Dispose` on `IDeviceKey`, and no member of either returns or takes a type outside `DeviceId`, `ReadOnlyMemory<byte>`, `ReadOnlySpan<byte>`, `Span<byte>`, `KeyStoreStatus`, `KeyStoreResult` and `IDeviceKey`.
````
### New
````text
- `tests/Doment.Core.Tests/DeviceKeyStoreContract.cs` (abstract, run by `SimulatedKeyStoreTests` here and `KeyFileStoreTests` in Task 5; its abstract members are `protected abstract IDeviceKeyStore CreateStore()` and `protected abstract IEnumerable<IDeviceKeyStore> FailingStores()`, each failing store made to fail in one way: `SimulatedKeyStore` with `OpenStatus` set to each status other than `Ok`, `KeyFileStore` on an exposed directory, an exposed file and a corrupt file), cases (A3): `SecondOpenGivesSameKey` — two `Open` calls give `Ok`, equal `Id` and equal 91-byte `PublicKey`; `SignatureVerifies` — `Sign` returns `Ok`, `P256.Verify` accepts the 64-byte signature and refuses it after one changed byte of content or signature; `FailuresCarryPathAndDetail` — `Open` on every store of `FailingStores()` returns a status other than `Ok` with non-null `Path` and `Detail` and a null key; `SeamMembers` — reflection over `IDeviceKeyStore`, and over `IDeviceKey` together with the interfaces it inherits (`IDisposable`), finds exactly the method `Open` on the first and exactly the properties `Id` and `PublicKey` (their `get_` accessors counted as the properties) and the methods `Sign` and `Dispose` on the second, and no such method returns or takes, after unwrapping a by-ref parameter such as `out IDeviceKey?` with `GetElementType()`, a type outside `void`, `DeviceId`, `ReadOnlyMemory<byte>`, `ReadOnlySpan<byte>`, `Span<byte>`, `KeyStoreStatus`, `KeyStoreResult` and `IDeviceKey`.
````

## A7 — Task 22
Reason: A41's standard-error text `no common suite` is asserted by no test; Task 16 checks only the flag.
Cost if wrong: About 5 s of end-to-end module time; Task 22's stop-and-AMEND rule covers an overrun.
### Old
````text
- `tests/Doment.EndToEnd.Tests/SecureConnectProcessTests.cs::Refusals` (e2e): an unpaired client exits 8 without a frame and `listen` prints `handshake refused ... reason not-paired` (A15, A38); a key with mode 0640 and a `paired-hosts.json` that does not parse exit 9 before sending anything (A2, A40 for connect); fails today for the same reason.
````
### New
````text
- `tests/Doment.EndToEnd.Tests/SecureConnectProcessTests.cs::Refusals` (e2e): an unpaired client exits 8 without a frame and `listen` prints `handshake refused ... reason not-paired` (A15, A38); a key with mode 0640 and a `paired-hosts.json` that does not parse exit 9 before sending anything (A2, A40 for connect); `connect` from a `PairedState` client copy to a UDP socket on loopback in the test process that answers every ClientHello with a HelloRefused written by `SecureWriter.WriteHelloRefused(1)` exits 4 after its 25 ClientHellos (about 5 s) with `no common suite` on standard error (A41); fails today for the same reason.
````

## A8 — Task 24
Reason: Every `NativeMemory` member takes or returns a pointer, so calling `NativeMemory.Alloc` needs `AllowUnsafeBlocks` and would raise a second DOMENT034 error.
Cost if wrong: None; `typeof` emits the same TypeRef the check scans for.
### Old
````text
- `tests/build/run.sh::case_protocol_unsafe_references` (integration): a fixture project named `Doment.Protocol` (fixture_project, net10.0) is built once per banned reference — `System.Runtime.CompilerServices.Unsafe.As`, `MemoryMarshal.GetReference`, `Marshal.SizeOf<int>()`, `NativeMemory.Alloc`, `CollectionsMarshal.AsSpan`, `Vector128.LoadUnsafe`, and a `List<int> x = [a, b];` collection expression — and each build fails with exactly one `error DOMENT034: Doment.Protocol references <type or member> (directly, or through code the compiler generates for a collection expression or a params span call); code that parses unauthenticated input stays safe`; the same source in a fixture named `Other.Lib` builds clean (A29); fails today because no check emits DOMENT034.
````
### New
````text
- `tests/build/run.sh::case_protocol_unsafe_references` (integration): a fixture project named `Doment.Protocol` (fixture_project, net10.0) is built once per banned reference — `System.Runtime.CompilerServices.Unsafe.As`, `MemoryMarshal.GetReference`, `Marshal.SizeOf<int>()`, `typeof(System.Runtime.InteropServices.NativeMemory)` (every `NativeMemory` member takes or returns a pointer, so a call would need `AllowUnsafeBlocks` and raise the second DOMENT034 error), `CollectionsMarshal.AsSpan`, `Vector128.LoadUnsafe`, and a `List<int> x = [a, b];` collection expression — and each build fails with exactly one `error DOMENT034: Doment.Protocol references <type or member> (directly, or through code the compiler generates for a collection expression or a params span call); code that parses unauthenticated input stays safe`; the same source in a fixture named `Other.Lib` builds clean (A29); fails today because no check emits DOMENT034.
````

## A9 — Task 25
Reason: Register row 3 is in state `doing`; `set ... planned` would move it back.
Cost if wrong: None; the note is unchanged.
### Old
````text
2. Register: note the two A32 times on row 3, keeping the A30 baseline in the note (`bash /root/.claude-alt2/plugins/cache/darkraise/dforge/5.4.0/scripts/register set docs/dforge/registers/2026-12-03-device-identity-sessions.md 3 planned --note "A32 <date>: <t1> s, <t2> s; A30 clean baseline: ..."`).
````
### New
````text
2. Register: note the two A32 times on row 3, keeping the A30 baseline in the note and the row's state `doing` (`bash /root/.claude-alt2/plugins/cache/darkraise/dforge/5.4.0/scripts/register set docs/dforge/registers/2026-12-03-device-identity-sessions.md 3 doing --note "A32 <date>: <t1> s, <t2> s; A30 clean baseline: ..."`).
````

## A10 — Header
Reason: `listen` holds `agent.lock` for its whole run, so a `PairedListFile` that takes the same lock inside that process times out on every write.
Cost if wrong: One nullable parameter and one test row.
### Old
````text
- `sealed class PairedListFile : IPairedDeviceStore` (Task 10): `static KeyStoreResult Open(string directory, string fileName, string lockName, Action<string>? renamed, out PairedListFile? list)` (`paired-devices.json` with `agent.lock`, or `paired-hosts.json` with `client.lock`; `renamed` is called with the directory after each rename); every `Put` and `Remove` reloads, changes and writes under the lock; the JSON of spec section 8.
````
### New
````text
- `sealed class PairedListFile : IPairedDeviceStore` (Task 10): `static KeyStoreResult Open(string directory, string fileName, string? lockName, Action<string>? renamed, out PairedListFile? list)` (`paired-devices.json` with `agent.lock`, or `paired-hosts.json` with `client.lock`; `renamed` is called with the directory after each rename); every `Put` and `Remove` reloads, changes and writes under the lock; the JSON of spec section 8. A null `lockName` means the caller already holds the directory's lock for the list's whole lifetime, and `Put` and `Remove` then take no lock: a `FileShare.None` lock is an `flock` that conflicts with a second open in the same process, so `listen`, which holds `agent.lock` for its whole run (Task 19), opens its list with null, and the offline path of `devices` and `devices revoke` (Task 20) takes `agent.lock` itself (retried 2 s) and opens the list with null; `doment pair`, `hosts` and `connect` pass `client.lock`. Task 10's step 2 takes the lock only when `lockName` is not null, and Task 10 adds the test row `PairedListFileTests.cs::CallerHeldLock`: while the test holds `agent.lock` through `StateDirectory.Lock`, a list opened with a null `lockName` `Put`s an entry and a fresh `Open` reads it back.
````

## A11 — Header
Reason: `HostRequests` is created in Task 14; the Contracts attribute the `Requests` property to Task 12.
Cost if wrong: None; wording only.
### Old
````text
- `HostEndpoint(IDatagramSocket socket, Func<IMediaLink> links, IMonotonicClock clock, TextWriter log, HostSecurity security)`; `HostRequests Requests { get; }`; `long? SenderSteadyAllocatedBytes`, `long? ReceiveSteadyAllocatedBytes` as today (Task 12).
````
### New
````text
- `HostEndpoint(IDatagramSocket socket, Func<IMediaLink> links, IMonotonicClock clock, TextWriter log, HostSecurity security)`; `long? SenderSteadyAllocatedBytes`, `long? ReceiveSteadyAllocatedBytes` as today (Task 12); `HostRequests Requests { get; }` (Task 14, which creates `HostRequests`; Task 12 adds no `Requests` member).
````

## A12 — Task 5
Reason: `File.Move` without overwrite checks for the destination and then renames in two system calls (seen with strace on .NET SDK 10.0.404), so concurrent first runs replace each other's key and `ConcurrentFirstRunsAgree` fails.
Cost if wrong: One extra empty `device-key.lock` file per state directory, and `Failed` for a first run that waits more than 2 s on another one.
### Old
````text
2. `KeyFileStore.Open`: Prepare; read an existing `device-key.pem` into a byte array, decode into a char array, `EcdsaDeviceKey.FromPem` over the span, clear both arrays; mode check first; P-256 only. First run: `EcdsaDeviceKey.Generate`, `TryWritePem` into a char array, write to `device-key.pem.<random>.tmp` opened with `FileStreamOptions { UnixCreateMode = 0600, Mode = CreateNew }`, `Flush(true)`, `File.Move(tmp, final, overwrite: false)`; on `IOException` because the file exists, delete the temporary file and load the existing one. Every `IOException` or `UnauthorizedAccessException` becomes `Failed` with the path and the message.
````
### New
````text
2. `KeyFileStore.Open`: Prepare; read an existing `device-key.pem` into a byte array, decode into a char array, `EcdsaDeviceKey.FromPem` over the span, clear both arrays; mode check first; P-256 only. Loading an existing `device-key.pem` takes no lock. First run (no `device-key.pem` after Prepare): take `StateDirectory.Lock(directory, "device-key.lock", TimeSpan.FromSeconds(2))`, because .NET's `File.Move(..., overwrite: false)` checks for the destination and then renames in two separate system calls, so concurrent first runs would otherwise each replace the previous winner's key; a lock still held after 2 s gives `Failed` with the lock file's path and a detail saying another process is creating the device key. Holding the lock, check for `device-key.pem` again and load it if it is now present; otherwise `EcdsaDeviceKey.Generate`, `TryWritePem` into a char array, write to `device-key.pem.<random>.tmp` opened with `FileStreamOptions { UnixCreateMode = 0600, Mode = CreateNew }`, `Flush(true)`, `File.Move(tmp, final, overwrite: false)`; on `IOException` because the file exists, delete the temporary file and load the existing one; call `directoryCreated` after the move. Release the lock (dispose its stream) before returning. `device-key.lock` belongs to `KeyFileStore` alone and is separate from `agent.lock` and `client.lock`, so a caller holding either one (Task 19's `AgentState`) does not conflict with it, and no caller (Task 18's `ClientState`, Task 19's `AgentState`) takes a lock around `Open` for the key. Every `IOException` or `UnauthorizedAccessException` becomes `Failed` with the path and the message.
````

## A13 — Header
Reason: `StateDirectory.Lock` throws every I/O error other than lock contention, but the Header contract that Tasks 10, 18, 19 and 20 read instead of the code describes only the null result, so their callers would let a full disk or read-only file system crash the command instead of reporting the path and cause as spec sections 8 and 11 require.
Cost if wrong: None; one clause in the Header, and the callers' briefs already map every state failure to `Failed` or the state-error exit.
### Old
````text
- `static class StateDirectory` (Task 5): `string? Resolve(string? option, string leaf, Func<string, string?> environment)` (`leaf` is `agent` or `client`; spec section 4's defaults; null when neither `XDG_DATA_HOME` nor `HOME` is set); `KeyStoreResult Prepare(string directory)` (creates it with 0700, `Exposed` when an existing one has a group or other bit); `FileStream? Lock(string directory, string fileName, TimeSpan retry)` (opens with `FileShare.None`, retrying every 50 ms; null when still held).
````
### New
````text
- `static class StateDirectory` (Task 5): `string? Resolve(string? option, string leaf, Func<string, string?> environment)` (`leaf` is `agent` or `client`; spec section 4's defaults; null when neither `XDG_DATA_HOME` nor `HOME` is set); `KeyStoreResult Prepare(string directory)` (creates it with 0700, `Exposed` when an existing one has a group or other bit); `FileStream? Lock(string directory, string fileName, TimeSpan retry)` (opens with `FileShare.None`, retrying every 50 ms only while another open holds the lock, which .NET reports as an `IOException` whose `HResult` is EWOULDBLOCK (11 on Linux, 35 on macOS) or 0x80070020 on Windows; null when still held after `retry`; every other `IOException` or `UnauthorizedAccessException`, such as a full disk or a read-only file system, is thrown at once, and every caller catches both and maps them to `Failed` with the path and the message, or to its command's state-error exit with the path and the cause).
````

## A14 — Task 14
Reason: Spec section 5 step 5 requires PairDone only after the operator accepts, but `OnConfirm` returns `Done` with PairDone ready to send before the accept, and no Task 14 test checks the order.
Cost if wrong: One more assertion in `PairsInsideTheWindow`.
### Old
````text
- `tests/Doment.Host.Tests/HostPairingTests.cs::PairsInsideTheWindow` (unit): `OpenPairing(120 s)` reports `Waiting(120)`; the raw client's exchange makes the observer see `Request` with the client's id and the code the client computed; after `AnswerPairing(accept)` the client receives PairDone, the store holds the client, the log holds `paired <display id> <name>`, the observer sees `Result(Paired)`, and a new handshake from that client is admitted; fails today because `HostRequests` does not exist.
````
### New
````text
- `tests/Doment.Host.Tests/HostPairingTests.cs::PairsInsideTheWindow` (unit): `OpenPairing(120 s)` reports `Waiting(120)`; the raw client's exchange makes the observer see `Request` with the client's id and the code the client computed; the client's PairConfirm, sent and then repeated before `AnswerPairing(accept)`, gets no PairDone and the store does not yet hold the client (spec section 5 step 5: `PairingResponder.OnConfirm` returns `Done` with PairDone already signed, so `HostPairing` calls `WriteDone` only once `OnConfirm` has returned `Done` and the operator has accepted, in either order, and `Put` has succeeded); after `AnswerPairing(accept)` the client receives PairDone, the store holds the client, the log holds `paired <display id> <name>`, the observer sees `Result(Paired)`, and a new handshake from that client is admitted; fails today because `HostRequests` does not exist.
````

## A15 — Task 20
Reason: No planned test catches an offline `devices revoke` that opens the list with a null `lockName` without first taking `agent.lock`, and in that case concurrent writers lose entries silently.
Cost if wrong: About 2 s more end-to-end module time; Task 20's stop-and-AMEND rule covers an overrun.
### Old
````text
- `tests/Doment.EndToEnd.Tests/AgentPairProcessTests.cs::RevokeOffline` (e2e): with no agent running, `doment-agent devices revoke <display id>` prints `revoked <display id> sessions 0 <name>`, exits 0, and `devices` no longer lists it (A23, file part); a revoke of an unknown id exits 4 (A28); fails today for the same reason.
````
### New
````text
- `tests/Doment.EndToEnd.Tests/AgentPairProcessTests.cs::RevokeOffline` (e2e): with no agent running, `doment-agent devices revoke <display id>` prints `revoked <display id> sessions 0 <name>`, exits 0, and `devices` no longer lists it (A23, file part); a revoke of an unknown id exits 4 (A28); while the test process holds `<a>/agent.lock` through `StateDirectory.Lock` and no agent is running, `devices revoke <display id>` exits 1 after its 2 s retry, names `<a>/agent.lock` on standard error, and leaves `paired-devices.json` byte-identical (spec section 10: the offline path takes `agent.lock` itself and only then opens `PairedListFile` with a null `lockName`, per the Header's `PairedListFile` contract); fails today for the same reason.
````

## A16 — Task 14
Reason: Tasks 19 and 20 pair against `listen` running with `ClearSessions = true`, and no task routes pairing datagrams to the window in that mode.
Cost if wrong: One branch in `HandleClear` and one unit test, about 1 s of Host.Tests time.
### Old
````text
- `tests/Doment.Host.Tests/HostPairingTests.cs::ListNotWritten` (unit): with `FailWrites` set, the pairing ends with PairRefused 4 to the client and `Result(ListNotWritten, <path>, <cause>)`, and nothing is paired (A35, host part); fails today for the same reason.
````
### New
````text
- `tests/Doment.Host.Tests/HostPairingTests.cs::ListNotWritten` (unit): with `FailWrites` set, the pairing ends with PairRefused 4 to the client and `Result(ListNotWritten, <path>, <cause>)`, and nothing is paired (A35, host part); fails today for the same reason.
- `tests/Doment.Host.Tests/HostPairingTests.cs::PairsUnderClearSessions` (unit): on an endpoint whose `HostSecurity` has `ClearSessions = true` (as `listen` runs until Task 22, and Task 20's `BothAccept` and `PairedState` pair against it), a PairHello with no window open gets PairRefused 1; after `OpenPairing(120 s)` the raw client's exchange and `AnswerPairing(accept)` give PairDone, the store holds the client and the observer sees `Result(Paired)`; on the same endpoint a wire-format-0 Hello still gets an Accept in the clear. The endpoint routes, under `ClearSessions`, only a datagram whose first four bytes are `D`, `M`, 1 and a type from 30 to 36 to `SecureParser` and then `HostPairing` (a parser rejection is dropped uncounted, since this mode prints no `endpoint stop` line); every other datagram, including a version-1 datagram of any other type, stays on the M1 path unchanged, so the M1 A8 `version` row (a version-1 `Keepalive`, type 7) still counts `rejected version 1`; fails today for the same reason.
````

## A17 — Task 22
Reason: Task 22 step 4 records the module's wall time but has no 240 s stop, which the Header, A7 and A32 assume; Task 20 left 19 s of headroom.
Cost if wrong: None; the check only stops a run that already breaks A32.
### Old
````text
Expected: PASS; wall time recorded for Task 25.
````
### New
````text
Expected: PASS; the module's wall time is within 240 s and is recorded for Task 25 (Task 20 measured 221 s, so this task's new and converted process tests have about 19 s; over 240 s: stop and raise an AMEND to move process tests in-process, never a raised limit).
````

## A18 — Task 25
Reason: Two A32 runs took 243.8 s and 240.1 s; the 10 s pairing-window expiry row is the only pure wait in the module, and the expiry it waits for is already covered in-process.
Cost if wrong: `doment-agent pair`'s exit 4 on expiry is no longer checked at process level, and on a loaded host a rerun may still go over 240 s and need a further AMEND.
### Old
````text
Run: `timeout 900 bash -c 'time dotnet test --project tests/Doment.EndToEnd.Tests -c Release'` twice.
Expected: PASS, each within 240 s. If either run exceeds 240 s, stop and raise it (an AMEND to move process tests in-process, never a raised limit).
````
### New
````text
First, take the pairing-window expiry out of the module. The expiry is covered in-process by `tests/Doment.Host.Tests/HostPairingTests.cs::WindowRules(Expired)` (with a `ManualClock`) and `WindowRules(SecondOpen)`. This step modifies `tests/Doment.EndToEnd.Tests/AgentPairProcessTests.cs`, which is outside the Files list above; this amendment allows it. In that file:
1. Rename the `AgentPairExit.ExpiresWithSecondRefused` member to `SecondRefused`, along with its `[InlineData]`.
2. In `PairExits`, the `SecondRefused` case keeps these steps unchanged: starting `listen` through `Pairing.StartListen`, starting the first `pair --timeout 10 --state-dir <agentState>` as a `ChildProcess`, waiting for `waiting for a device (10 s)\n`, and running the second `pair` and asserting exit 5 (A27).
3. Then dispose the first `ChildProcess`. Its `Dispose` kills the process, and the agent closes the window when the control connection closes. Assert nothing about the first process's exit code.
4. Then send TERM to `listen` and assert it exits 0, as before.
5. Remove the `Stopwatch`, the `expired` wait, and the exit-4 and 9.5 s assertions, together with the comment above the case.
Leave every other test in the module unchanged.

Run `AgentPairProcessTests` on its own (filtered as in Task 22's fix round). Expected: PASS.

Commit the test change on its own:
`git add tests/Doment.EndToEnd.Tests/AgentPairProcessTests.cs && git commit -m "test(e2e): refuse a second pair without expiry"`

Run: `timeout 900 bash -c 'time dotnet test --project tests/Doment.EndToEnd.Tests -c Release'` twice, after the commit.
Expected: PASS, each within 240 s. Step 3.2 records these two times. If either run exceeds 240 s, stop and raise it. Raise it as an AMEND that moves more process tests in-process, and quote both times and the load average. Never raise the limit. The A41 `Refusals(NoCommonSuite)` row and the M1 tests are not candidates.
````

## A19 — Task 25
Reason: Every run that passed with 0 failed was within 240 s; the one run over 240 s had 3 unnamed failures, and the movable non-M1 rows are the spec's command-surface coverage and add up to less than the load spread.
Cost if wrong: Load-sensitive failures that are really regressions could pass as flakes, and a 3 to 9 s margin on a shared host may still be breached, which then goes to a human on Decision 9.
### Old
````text
Run: `timeout 900 bash -c 'time dotnet test --project tests/Doment.EndToEnd.Tests -c Release'` twice, after the commit.
Expected: PASS, each within 240 s. Step 3.2 records these two times. If either run exceeds 240 s, stop and raise it. Raise it as an AMEND that moves more process tests in-process, and quote both times and the load average. Never raise the limit. The A41 `Refusals(NoCommonSuite)` row and the M1 tests are not candidates.
````
### New
````text
Measure at the current commit (0a5e0c7 or later, with no further test change). Before each run, record `cat /proc/loadavg`. Each run: `timeout 900 bash -c 'time dotnet test --project tests/Doment.EndToEnd.Tests -c Release -- --report-trx'`, keeping the full log and the TRX file in the scratchpad.
A run counts toward A32 only if it reports 0 failed. A run with any failed test is not a timing: take each failed test's name and assertion message from its TRX file, then run that test alone three times (filtered as in Task 22's fix round, each under `timeout 600`). If it passes 3/3 alone, add one ledger line `Task 25: minor (deferred): <test> fails under load — <assertion message>, load <1/5/15 before the run>`; otherwise stop.
Make at most four runs. Expected: two back-to-back runs that each report 0 failed and each finish within 240 s; Step 3.2 records those two times and the load average before each. The earlier runs 1 to 4 (247.7 s with 3 unnamed failures, 235.5 s, 231.1 s, 236.9 s with `HarnessScenarioTests.Offset` `maxBoundNs 2362421`) go into the ledger as evidence only. Add the Offset failure as a deferred minor in the form above; it passed 3/3 alone.
Stop and raise a blocked-plan item, quoting every run's time, result and load average, if: a failed test does not pass 3/3 alone, a run that reports 0 failed takes more than 240 s, or four runs give no qualifying back-to-back pair. That item asks a human to revisit Decision 9. Do not raise it as an AMEND that moves tests: the remaining non-M1 process tests are the command surface the spec keeps as process tests. Never raise the limit and never change an M1 test.
````
