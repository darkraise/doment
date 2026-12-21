# doment: the roadmap from here to 1.6
**Status:** not planned

This file replaces `docs/dforge/roadmap.md` and the milestone registers `docs/dforge/registers/2026-11-24-m*.md`,
which dforge 6 no longer reads. The product spec, `docs/dforge/specs/2026-11-24-doment-design.md`, still holds the
requirements: their texts are in its section 6, the milestones' exit criteria in section 8. Neither is repeated here.

## Asked

Each ask is a milestone the owner approved on 2026-11-24, under its own number. M0 and M1 are done.

2. Secure sessions and media transport (release 1.0): R27 to R30 and R176 are left of R14 to R30 and R176.
3. Internet connectivity and self-hosted server (1.0): R31 to R44.
4. Remote terminals on Linux (1.0): R45 to R65.
5. Wake and power (1.0): R66 to R71.
6. Portable media and session logic (1.0): R72 to R81.
7. Windows host and stream (1.0): R82 to R109.
8. Windows desktop app (1.0): R110 to R119.
9. Desktop and gaming excellence (1.0): R120 to R141.
10. Hardening (1.0): R142 to R147.
11. Release 1.0 (1.0): R148 to R150.
12. Unattended support (1.1): R151 to R161.
13. Android client (1.2): R162 to R165.
14. Linux client and Steam Deck (1.3): R166 to R168.
15. Apple clients (1.4): R169 and R170.
16. More host platforms (1.5): R171 and R172.
17. First-party drivers (1.6): R173 to R175.

## Ways

- One roadmap, one part per epic of the spec's section 7 (picked): an epic was already defined as something that can
  be demonstrated on its own, which is what makes a part.
- One design per milestone: sixteen files that say `not planned`, and dependencies that cross them.

## Decided

By the owner, 2026-11-24 (spec sections 5 and 13):

- Everything that can be built and verified on Linux comes first (M2 to M6); Windows-bound work starts at M7.
- First-party by default; an exception needs the owner's approval in `docs/third-party-exceptions.md`.

By this migration, 2026-12-22, for the owner to change:

- Parts are taken in the table's order. `Depends on` names only what a part needs from another or shares with it, so
  that parts with no common dependency can also be built side by side. It is inferred from the spec and
  `docs/architecture.md`; planning a part confirms it.
- The last part built of a milestone takes the milestone's exit criterion (spec section 8) as an acceptance line of
  its plan. This replaces the milestone audit of dforge 5.
- A part's plan takes its Gates from `docs/dforge/gates.md`.
- A part's plan reads its subsection of "Rules handed to later epics" in `docs/architecture.md` first, and updates
  that file in the same change.
- A requirement with no pass threshold (spec section 12, "Requirements without a threshold") gets one in its part's
  plan, as an owner's decision.

## Not doing

- Enterprise fleet features, circumventing protected content or anti-cheat, phones and tablets as hosts, renting or
  provisioning cloud machines: the spec's non-goals (section 4).
- Rewriting the finished plans, specs, reviews and epic registers: they are records, and tests and scripts cite them by
  path and row.

## Found

Built and merged into `master`, 10 of the spec's 82 epics:

- M0 and M1 are closed: audited 2026-11-24 at 8f73571 and 2026-12-03 at 8ec67b3 (`docs/dforge/roadmap.md`).
- M2, three of six epics: device identity, pairing and encrypted sessions (R14 to R18, merged at c0e4923), media
  transport (R19 to R24, at 5094178) and media sources (R25 and R26, at 8e74ad0). Their plans are listed in
  `docs/dforge/plans/completed.md`.
- M2's exit criterion was measured on the local bench on 2026-12-10 at d4dc5e2: every run met 8 ms p50 and 16 ms p99
  at 0%, 1% and 5% loss. The game content at 0% and 1% verified 98.9% of its frames against the 99% asked, which waits
  for the owner (docs/dforge/work/2026-12-22-0334-m1-m2-follow-ups/design.md, Open 2).
- What those three epics left behind is in `docs/dforge/work/2026-12-22-0334-m1-m2-follow-ups/design.md`.

## Open

- The open decisions of the spec's section 10: the 4:4:4 technique for AMD clients (part 40), Direct3D 12 video encode
  as a second path (part 27), the UI stack for mobile (part 61), Linux (part 64) and macOS (part 66).
- Part 24 needs a Windows machine and a Windows CI runner. Nothing before it does.
- Part 8 puts the audio codec into darkraise-framework, whose own media programme schedules Opus later: the two plans
  have to be reconciled there (spec section 10).

## Roadmap

| Part | Asks | Areas it changes | Depends on | Folder |
|---|---|---|---|---|
| 1 | 2: Encoder control logic (R27-R28) | `Doment.Core.Seams`, `TestStream`; `Doment.Worker`; `Doment.Host`; `Doment.Simulation` | - | - |
| 2 | 2: Statistics and diagnostics (R29-R30) | `Doment.Core.Timing`; `Doment.Host`; `Doment.Client`; `Doment.Cli`; `Doment.Agent`; `Doment.Server` | 1 | - |
| 3 | 2: Local worker link (R176) | `Doment.Worker`; `Doment.Protocol`; `Doment.Platform.Linux` | 1 | - |
| 4 | 3: Self-hosted server (R31-R33) | `Doment.Server`; `Doment.Core.Security`; container image | - | - |
| 5 | 3: Direct-first NAT traversal (R34-R36) | `Doment.Core.Transport`; `Doment.Client`; `Doment.Host`; `Doment.Server`; bench NAT cases | 4 | - |
| 6 | 3: Encrypted relay (R37-R39) | `Doment.Server`; `Doment.Protocol`; `Doment.Core.Transport` | 5 | - |
| 7 | 3: WAN adaptation (R40-R41) | `Doment.Core.Transport.Congestion`; `Doment.Client`; bench profiles | 5 | - |
| 8 | 3: Low-latency audio codec (R42-R43) | darkraise-framework (codec); `Doment.Core.Seams`; `Doment.Simulation` | - | - |
| 9 | 3: Device presence (R44) | `Doment.Server`; `Doment.Host`; `Doment.Client` | 4 | - |
| 10 | 4: Linux headless agent (R45-R46) | `Doment.Agent`; `Doment.Platform.Linux`; systemd unit; linux-arm64 publish | 6 | - |
| 11 | 4: Host terminal service (R47-R50) | `Doment.Worker`; `Doment.Platform.Linux`; `Doment.Agent` | 3, 10 | - |
| 12 | 4: Terminal state model (R54-R56) | `Doment.Core` (terminal state model) | - | - |
| 13 | 4: Terminal channel and persistence (R51-R53) | `Doment.Worker`; `Doment.Host`; `Doment.Client`; `Doment.Protocol` | 11, 12 | - |
| 14 | 4: Command-line terminal client (R57) | `Doment.Cli`; `Doment.Client` | 13 | - |
| 15 | 4: Session inventory and states (R58-R61) | `Doment.Host`; `Doment.Client`; `Doment.Cli` | 14 | - |
| 16 | 4: Coding agent awareness (R62-R65) | `Doment.Host`; `Doment.Client`; Claude Code hooks | 15 | - |
| 17 | 5: Wake-on-LAN (R66-R69) | `Doment.Core`; `Doment.Server`; `Doment.Agent`; `Doment.Client`; `Doment.Platform.Linux` | 9, 10 | - |
| 18 | 5: Power actions and wake-then-connect (R70-R71) | `Doment.Client`; `Doment.Host`; `Doment.Platform.Linux` | 17 | - |
| 19 | 6: Video bitstream parsers (R72-R73) | `Doment.Core` (bitstream parsers) | - | - |
| 20 | 6: Frame pacing logic (R74) | `Doment.Core` (`IFramePresenter`, pacing); `Doment.Simulation` | - | - |
| 21 | 6: Input protocol and key mapping (R75-R77) | `Doment.Core`; `Doment.Protocol`; `Doment.Simulation` | - | - |
| 22 | 6: Clipboard and file transfer protocol (R78-R80) | `Doment.Core`; `Doment.Protocol`; path suite | - | - |
| 23 | 6: Display and cursor signalling (R81) | `Doment.Core`; `Doment.Protocol`; `Doment.Simulation` | - | - |
| 24 | 7: Windows build and CI (R82) | `doment.slnx`; `build/`; `.github/workflows/`; a Windows runner | - | - |
| 25 | 7: Host service and session agent (R83-R86) | `Doment.Service`; `Doment.Session`; `Doment.Platform.Windows`; `Doment.Worker` | 3, 24 | - |
| 26 | 7: Screen capture (R87-R90) | `Doment.Platform.Windows`; `Doment.Session` | 25 | - |
| 27 | 7: Hardware and fallback encoders (R91-R94) | `Doment.Platform.Windows`; `Doment.Session` | 1, 26 | - |
| 28 | 7: Win32UI video surface control (R95) | darkraise-framework (Win32UI) | 24 | - |
| 29 | 7: Client decode and presentation (R96-R98) | `Doment.Platform.Windows`; `Doment.Client` | 19, 20, 28 | - |
| 30 | 7: Audio on Windows (R99-R101) | `Doment.Platform.Windows`; `Doment.Session`; `Doment.Client` | 8, 25 | - |
| 31 | 7: Keyboard and mouse input (R102-R103) | `Doment.Platform.Windows`; `Doment.Session`; `Doment.Client` | 21, 25 | - |
| 32 | 7: Windows terminal host (R104-R107) | `Doment.Session`; `Doment.Platform.Windows`; `Doment.Worker` | 13, 25 | - |
| 33 | 7: Windows wake readiness and power (R108-R109) | `Doment.Platform.Windows`; `Doment.Service` | 18, 25 | - |
| 34 | 8: Client shell (R110-R112) | `Doment.App`; `Doment.Client` | 2, 9, 29 | - |
| 35 | 8: Host settings and pairing UI (R113) | `Doment.App`; `Doment.Service` | 34 | - |
| 36 | 8: Terminal emulator control (R114-R115) | darkraise-framework (Win32UI) | 12, 24 | - |
| 37 | 8: Terminal manager dashboard (R116-R117) | `Doment.App` | 16, 34, 36 | - |
| 38 | 8: Text and pixels together (R118) | `Doment.App`; `Doment.Client` | 37 | - |
| 39 | 8: Wake and power UI (R119) | `Doment.App` | 33, 34 | - |
| 40 | 9: Text-sharp and colour-accurate video (R120-R124) | `Doment.Platform.Windows`; `Doment.App`; harness sharpness measure | 27, 29, 34 | - |
| 41 | 9: Virtual display and resolution matching (R125-R129) | `Doment.Service`; `Doment.Session`; `Doment.App`; driver X1 | 23, 26, 34 | - |
| 42 | 9: Keyboard fidelity (R130) | `Doment.App`; `Doment.Session`; layout suite | 31, 34 | - |
| 43 | 9: Clipboard and file transfer (R131) | `Doment.App`; `Doment.Session` | 22, 34 | - |
| 44 | 9: Pen and touch (R132) | `Doment.App`; `Doment.Session` | 31, 34 | - |
| 45 | 9: Game controllers (R133-R134) | `Doment.Service`; `Doment.App`; driver X2 | 31, 34 | - |
| 46 | 9: Game mouse and keyboard (R135-R136) | `Doment.App`; `Doment.Session` | 31, 34 | - |
| 47 | 9: HDR (R137) | `Doment.Platform.Windows`; `Doment.Session`; `Doment.App` | 23, 27, 29 | - |
| 48 | 9: Frame pacing and game performance (R138-R141) | `Doment.Platform.Windows`; `Doment.App`; presets | 40 | - |
| 49 | 10: Security review (R142-R143) | the whole product; fuzz campaigns | 1-48 | - |
| 50 | 10: Performance budget (R144) | media path; harness; reference hardware | 1-48 | - |
| 51 | 10: Reliability matrix (R145) | the whole product; the real-clock tests of the follow-ups design | 1-48 | - |
| 52 | 10: Errors and observability (R146) | every executable's failure messages | 1-48 | - |
| 53 | 10: Documentation (R147) | `docs/` | 49-52 | - |
| 54 | 11: Installers and update (R148) | installers and packages for host, client, server and agent | 49-53 | - |
| 55 | 11: Versioning, changelog and runbook (R149) | `Doment.Protocol` versioning; changelog; server runbook | 54 | - |
| 56 | 11: Daily-driver acceptance (R150) | none: the owner's 14 days of use | 54, 55 | - |
| 57 | 12: Enrolment of supported PCs (R151-R152) | `Doment.Service`; `Doment.Server`; installer | 56 | - |
| 58 | 12: Permissions, consent and audit (R153-R156) | policy decision point; paired-list schema; `Doment.App`; `Doment.Service` | 57 | - |
| 59 | 12: Support session tools (R157-R160) | `Doment.Service`; `Doment.Session`; `Doment.App` | 58 | - |
| 60 | 12: Code signing (R161) | build and release; installers | 54 | - |
| 61 | 13: Mobile UI stack decision (R162) | decision record | 56 | - |
| 62 | 13: Android terminals and control (R163-R164) | Android app | 61 | - |
| 63 | 13: Android stream viewer (R165) | Android app | 62 | - |
| 64 | 14: Linux desktop client (R166-R167) | Linux client; `Doment.Platform.Linux` | 56 | - |
| 65 | 14: Steam Deck mode (R168) | Linux client | 64 | - |
| 66 | 15: macOS client (R169) | macOS client | 56 | - |
| 67 | 15: iOS and iPadOS client (R170) | iOS and iPadOS app | 61, 66 | - |
| 68 | 16: macOS host (R171) | macOS host | 66 | - |
| 69 | 16: Linux desktop host (R172) | Linux desktop host | 64 | - |
| 70 | 17: First-party virtual display driver (R173) | driver; `IVirtualDisplay` | 41, 60 | - |
| 71 | 17: First-party virtual gamepad driver (R174) | driver; `IVirtualGamepad` | 45, 60 | - |
| 72 | 17: Virtual audio devices (R175) | driver; `IAudioCapture`, `IAudioPlayback` | 30, 60 | - |
