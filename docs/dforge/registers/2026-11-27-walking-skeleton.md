# Walking skeleton — requirements

**Source:** docs/dforge/specs/2026-11-24-doment-design.md, section 6, epic "Walking skeleton"; docs/architecture.md, "Worker link", "Platform seams and build order", "Module map"
**Covers:** docs/dforge/specs/2026-11-27-walking-skeleton-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | R11 A Linux agent and the command-line client connect over UDP through the test bench, exchange control messages, and carry a synthetic frame stream end to end. | docs/dforge/plans/2026-11-27-walking-skeleton.md | A1-A11, A17, A18, A20, A22-A26 | verify | A22 owed: CI check on both doment-linux machines and the acceptance job, after the owner pushes |
| 2 | The capture seam IFrameCapture has its signature declared by the walking skeleton, with a simulated implementation in Doment.Simulation and one contract suite (docs/architecture.md, Platform seams). | docs/dforge/plans/2026-11-27-walking-skeleton.md | A12 | done | - |
| 3 | The walking skeleton uses the in-process implementation of the worker link (docs/architecture.md, Worker link). | docs/dforge/plans/2026-11-27-walking-skeleton.md | A13-A15 | done | - |
| 4 | The walking skeleton's synthetic stream runs in a simulation build of the agent; simulation never ships in a release binary (docs/architecture.md, Module map rules). | docs/dforge/plans/2026-11-27-walking-skeleton.md | A16, A19, A21 | done | - |
| 5 | UdpDatagramSocket send errors on the caller's own sends are counted and reported | - | - | deferred | final review: the count needs a client JSON field or a close-line field, which section 5 and A24 fix; decide the format with M2 |
| 6 | A capture exception in MediaWorker.Stream ends the stream with a reason the client can tell from a stop | - | - | deferred | final review: today the ring completes as stopped and the agent dies on the unhandled exception; decide before M2's real captures |
| 7 | UdpDatagramSocket receive keeps receiving on ConnectionReset where plan Task 6 Step 3 says it returns false (src/Doment.Core/Transport/UdpDatagramSocket.cs) | - | - | open | - |
| 8 | UdpDatagramSocket.Send: a Dispose racing between the disposed check and Bind throws ObjectDisposedException (src/Doment.Core/Transport/UdpDatagramSocket.cs) | - | - | open | - |
| 9 | MediaWorkerTests.EndReasons is a string-keyed theory over a 70-line switch (tests/Doment.Worker.Tests/MediaWorkerTests.cs) | - | - | open | - |
| 10 | HostEndpointTests.cs also holds three harness classes (LogWriter, HostHarness, ScriptedClient); move them to their own files | - | - | open | - |
| 11 | HostEndpointTests Track adds to a plain List<FakeMediaLink> from the host's receive thread while the test thread reads it unlocked | - | - | open | - |
| 12 | ClientSession keeps sending Keepalives during the 500 ms window after the first End (src/Doment.Client/ClientSession.cs) | - | - | open | - |
| 13 | LockedLog is defined in ClientSessionTests.cs but only SessionPairTests uses it (tests/Doment.Client.Tests) | - | - | open | - |
| 14 | Client timing tests use wall-clock windows (stall 3.0-4.0 s, keepalive 0.4-0.6 s, 0.9-2.0 s) that may fail under load (tests/Doment.Client.Tests/ClientSessionTests.cs) | - | - | open | - |
| 15 | Doment.Bench.Tests (once Doment.Client.Tests) fails one case now and then inside the acceptance suites' check.sh test runs, never standalone; check.sh now names failing tests, cause still unidentified | - | - | open | - |
| 16 | TryParseIPv4 is duplicated in src/Doment.Cli/ConnectCommand.cs and src/Doment.Agent/ListenCommand.cs; a shared helper belongs in Doment.Core | - | - | open | - |
| 17 | ClientSession: an End handled between the loop's _firstEndAt read and noAnswer = true exits 4 with ended true; gate exit 4 in Result on !ended | - | - | open | - |
| 18 | HostEndpoint: when the sender failed and active.Close itself throws, the sender's failure is lost (src/Doment.Host/HostEndpoint.cs) | - | - | open | - |
| 19 | HostHarness.Dispose asserting during using-unwind can replace a test's first failure message (tests/Doment.Host.Tests/HostEndpointTests.cs) | - | - | open | - |
| 20 | QA acceptance pairs (Client and Host walking-skeleton.acceptance.cs) run HostEndpoint.Run on a thread with no catch, so a Run failure crashes the test host | - | - | open | - |
| 21 | Unused using Doment.Core in tests/Doment.Simulation.Tests/ClockTests.cs after the clock test move | - | - | open | - |
| 22 | cv-5-1: check.sh portable step lists Doment.Worker.Tests | - | - | deferred | parked at Task 5: the code stands; check.sh walks every portable project and matches nativeaot t_A7 |
| 23 | cv-6-2: Task 6 verified runs may predate a025740 | - | - | deferred | parked at Task 6: met; Core and Simulation tests passed at 7c581a7 and later suites covered the fix |
| 24 | cv-6-3: A3 cited for the simulated network's monitor | - | - | deferred | parked at Task 6: the code stands; the monitor is the implementation's choice |
| 25 | cv-6-4: timed tests of Core and Simulation not in a non-parallel collection | - | - | deferred | parked at Task 6: the constraint covers only A4, A6, A11, A20 and A25 |
| 26 | cv-7-1: a recreated capture whose Start fails ends DeviceLost at once | - | - | deferred | parked at Task 7: spec section 7 lists it as a device-lost end on its own |
| 27 | cv-7-2: WaitFrame Unavailable or Unsupported mid-stream counts toward the three-losses rule | - | - | deferred | parked at Task 7: the spec names only Ok, Timeout, Stopped and DeviceLost mid-stream; recreating is the safe reading |
| 28 | cv-7-3: timed worker cases not in a non-parallel collection | - | - | deferred | parked at Task 7: same ruling as cv-6-4 |
| 29 | cv-8-1: build suites only syntax-checked for the Host.Tests registration | - | - | deferred | parked at Task 8: the Integration check at Task 9 and later ran both suites green |
| 30 | cv-9-1: missing = Frames - Complete - Incomplete | - | - | deferred | parked at Task 9: spec section 5 defines missing that way |
| 31 | cv-9-2: an infinite client timeout would end the session at once | - | - | deferred | parked at Task 9: connect always passes a finite timeout (stream length plus 10 s) |
| 32 | cv-9-3: a --timeout shorter than the 5 s Hello give-up exits 3, not 4 | - | - | deferred | parked at Task 9: spec section 5 lists both; whichever fires first decides |
| 33 | Integration check outruns suite-run's 3600 s default timeout | - | - | deferred | discovered at Task 9: ruled to run with --timeout 7200 (gates.md notes about 58 minutes) |
| 34 | dforge reviewer prompt's '(k more Minor left out)' line is rejected by task-step verdict | - | - | deferred | discovered at Tasks 6 and 8: a defect in the dforge plugin, not doment work |
