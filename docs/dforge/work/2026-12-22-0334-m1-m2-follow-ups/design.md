# What the finished M1 and M2 epics left behind
**Status:** not planned

**Follows:** `docs/dforge/plans/2026-12-03-device-identity-sessions.md`,
`docs/dforge/plans/2026-12-06-media-transport.md`, `docs/dforge/plans/2026-12-09-media-sources.md` and the M1 plans.

This file replaces the open rows of the epic registers in `docs/dforge/registers/`. Each point was read again in the
code at 73acb57 on 2026-12-22. The marks name the old row: I is device-identity-sessions, T media-transport, S
media-sources, W walking-skeleton, B network-test-bench, C ci-pushed-branches.

## Asked

1. Make `master` pushable again, and see it pass on CI.
2. Close the faults that a peer, a local user or a failing system call can trigger.
3. Give the pacer back the sending capacity of a millisecond its thread missed (owner, 2026-12-09; T22, T14).
4. Make outputs and messages say what happened.
5. Make the tests that fail without a defect deterministic, or take them out of the gates.
6. Test what no gate tests today.
7. Clean up what misleads a reader.

## Ways

- Three small plans, for asks 1 and 2, for 3, and for 4 and 5; asks 6 and 7 only where a plan already changes the file
  (recommended): nothing in 6 and 7 breaks the product today.
- One plan for all of it: about sixty points over most of the code, a large review for little gain.
- Nothing before M10: ask 1 blocks CI now, and ask 2's first point can be triggered from the network whenever a
  pairing window is open.

## Decided

- The real-clock tests of T18 wait for M10's reliability matrix (owner, 2026-12-09), which also gives the row of a18
  with UDP working a gating test again.
- `HarnessScenarioTests.Delivery` and measurement-harness a18 stay gated, with their cause known (owner, 2026-12-09;
  T13). The pacer change is expected to help them.
- A27 is held at 591 of 600 frames and A28 at 241 of 300 (owner, 2026-12-08 and 2026-12-09; T10, T11). Why A28 loses
  15 to 21 frames to a lost reference is not known.
- After a rate step from the full 50,000 kbit/s one frame took 136 ms against 100 ms; WAN adaptation revisits it
  (owner, 2026-12-09; T15).
- The owner records NVENC traces of a real desktop and a real game later, on Windows (owner, 2026-12-09; S4).

## Not doing

- The 16 rows that later work settled: I53, T23, T25, T26, T32, T38, T39, T40, T44, T49, T87, T94, T96, T98, T99
  and T109; and T24, T78 and T111, which were remarks.
- The registers' other `deferred` rows: each was ruled when its epic closed, and they were not read again here.

## Found

### Ask 1: push

- `master` is 222 commits ahead of `origin/master`. The last CI run was on 2026-12-03, before all of M2.
- Gate 4 fails with DOMENT005. The framework's `master` was force-pushed with rewritten history on 2026-12-15, so the
  pin e3cb121d8 is no longer in it. Its counterpart there is 448b6c751ec7111ba631253ecb62c4648b04ab9b, whose tree is
  identical, so moving the pin changes no framework file.
- On 2026-12-22, at load averages of 55 to 79, gates 1 and 3 passed and gate 2 failed on two tests (ask 5). Gate 5 was
  not run.
- `build/ci.sh verify` now needs `ffmpeg` and `ffprobe`, and the media sources suite needs libx264. Whether the runner
  hosts have them is unknown (S5); `ffmpeg -encoders` on each host settles it.

### Ask 2: faults that can be triggered

- `HostPairing.Hello` takes the open window before it checks the PairHello, so one invalid datagram from any address
  ends a pairing (I57).
- `TcpStreamListener.TryAccept` swallows every socket error. By reading, a lasting one, such as too many open files,
  makes the host's receive loop spin with no log line (T21).
- `HostControl.Admit` lets an exception end the agent (I58), and a failing accept logs a line every 20 ms (I59).
- An exception from a capture ends the process and reads as a normal stop (W6). To be settled before M7's captures.
- `StateDirectory.Prepare` does not check the mode of a directory that appears while it creates it (I42), and
  `Resolve` accepts a relative `XDG_DATA_HOME` (I43).
- `EcdsaDeviceKey.FromPem` accepts text around the key block (I40).
- Not reachable today: `RetryTokens` never clears its key (I47), `HostHandshake.WriteRefused` reuses a nonce for any
  reason and works after Dispose (I45), `RecordSealer.MoveTo` accepts an earlier epoch (I44), and three constructors
  or callbacks fail late (I51, I52, I69).

### Ask 3: the pacer

- `Pacer` caps its budget at one refill plus one packet. With 20 busy loops on 20 cores the send stage's p99 was 38 to
  197 ms, against 10 to 21 ms before the epic. The change amends section 5 and A6 of the media transport spec.

### Ask 4: outputs and messages

- `doment-agent listen --help` omits `--content`, `--trace`, `--seed` and `--name`; `AGENT_USAGE` in
  `tests/build/walking-skeleton.acceptance.sh` pins the text (S9).
- `doment pair` waits for an answer past the host's 60 seconds (I61).
- Lost or silent: handshake lines held back at stop (I56), UDP send errors (W5), records dropped by the stop drain,
  `OutcomesLost` and `LateArrivals`, a failed `TCP_NOTSENT_LOWAT`, an accepted connection's marking status, and a
  refused TCP connect, which reads as no answer (T21). Statistics and diagnostics (roadmap part 2) is the place for the
  counters.
- The bench traces a packet as delivered when it was read as the run stopped and never written (B28).

### Ask 5: tests that fail without a defect

- `MediaClientTests.PlaysAStream` failed in gate 2 on 2026-12-22 (599 of 600 frames, one congestion skip, as T18
  describes) and then in 1 of 3 runs alone, at a load average of 60 to 91, with 599 frames and every counter its
  message prints at 0. Where that frame went is not known, so a product fault is not ruled out.
- `HostControlTests.ConnectionRules(FifthConnection)` failed once in the same gate run with a broken pipe and passed 6
  of 6 alone. It is in no register.
- `StreamsMedia` lost frames 59 and 60 once in 13 runs, cause unknown; it does not print which frames (T12).
- Pairing a7 can fail about once in a thousand runs by a matching code (S7); `ConcurrentWritersKeepBothEntries` on a
  slow disk (I50); `BothCompleteUdpWins` (T85) and `KeepsAConnectionToItsCarrier` (T21) by short real sleeps.
- `SecureConnectProcessTests` binds a recorded port again (I68), and `LongDirectory` throws under a long temporary path
  (I65).
- Sixteen test sites run a host or client on a thread with no catch, so a failure ends the test host unnamed (W20).
- `Delivery` and `Attribution` still gate, and `Delivery` has failed since the cap of two jobs a host was meant to
  control it (B40). `Offset` and measurement-harness a3 are off the gate already (I70, I71).

### Ask 6: untested

- Nine suites run in neither gate 5 nor CI: `network-test-bench`, `ci-acceptance-speed`, `device-identity-sessions`
  and the six QA suites (C20, T100, T110). `media-transport-qa` runs nothing: both its cases are skipped.
- Pairing's 60-second deadlines (I62), the choice of sink in `connect` (S10), the `--port 0` retry and `smoke.json`
  (T21), draining while the ring is full (T71), two fixes of the final review (T21), and real-time scheduling, which
  this host refuses (T41).
- Weak assertions: I39, I41, I55, I66, I67. I54 is covered by a21.

### Ask 7: misleading or untidy

- Comments that are wrong: `ClientTransport`'s promise that a taken frame stays valid until Release (T37),
  `ClientSession.SealedDropped` (I60), and `PairingClient`'s class comment (I63).
- QA cases that fail on any later branch: `walking-skeleton.qa` A21 and `measurement-harness.qa` A19 (I73).
- `HostPairing.Hello` stays silent for a changed PairHello from the bound address (I48); the fallback device names are
  in no document (I64).
- Duplicates and layout: `TryParseIPv4` twice (W16), the Host test harness classes (W10, W19, T64), `PairingSecrets`
  (I49), six MSBuild files CSharpier would change (I72), and I46, T31, T50 and the rest of T21.

## Open

For the owner, each with the recommended answer first:

1. Push `master` once the pin is moved and the runners have ffmpeg? Recommended: yes; none of M2 has run on CI.
2. Which rule closes M2's exit criterion? The synthetic game content shows 98.9% of its frames against the 99% asked,
   because the host skips frames that exceed the budget (S6). Recommended: test the suspected cause first by capping
   the model's motion sizes at the budget (S8); if it is confirmed, count those skips as met, since R22 asks for
   exactly that behaviour. Otherwise: change the model, or keep the floor. The cases stay skipped until then.
3. The end-to-end test module takes 268 to 284 s against the 240 s limit (I8). Recommended: raise the limit to 300 s;
   removing the duplicate cases still left 248.7 s. Otherwise: move the process tests to a module of their own.
4. Should `connect` report its two dropped-message counters (I9)? Recommended: one line on standard error when either
   is not zero.
5. Should `sign-failed` stay as a reason on `listen`'s handshake line (I10)? Recommended: yes, and document it; without
   it a broken host key looks like an unreachable host.
6. Do the sections "Device identity, pairing and encrypted sessions" and "Media transport" of `docs/architecture.md`
   say what you expect? That reading is all that is left of A33 and A30 (I6, T9).
7. Delete the local branch `probe/bench-ci`, one probe commit of 2026-11-27? Recommended: yes; its findings are in
   `docs/dforge/research/2026-11-27-bench-ci-probe.md`.

## Roadmap

| Part | Asks | Areas it changes | Depends on | Folder |
|---|---|---|---|---|
| 1 | 1, 2 | `build/darkraise-framework.pin`; `Doment.Host`; `Doment.Core.Security`; `Doment.Core.Transport`; `Doment.Worker` | - | - |
| 2 | 3 | `Doment.Core.Transport.Pacing`; the media transport spec | 1 | - |
| 3 | 4, 5 | `Doment.Agent`; `Doment.Cli`; `Doment.Client`; the test projects; `tools/Doment.Bench` | 1 | - |
