# M2 secure sessions and media transport — epics

> **Superseded on 2026-12-22** by `docs/dforge/work/2026-12-22-0328-doment-roadmap/design.md`.
> Kept as the record of dforge 5; its states are not updated.

**Source:** roadmap
**Covers:** docs/dforge/specs/2026-11-24-doment-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | Device identity, pairing and encrypted sessions | docs/dforge/specs/2026-12-03-device-identity-sessions-design.md | R14-R18 | doing | - |
| 2 | Media transport | docs/dforge/specs/2026-12-06-media-transport-design.md | R19-R24 | doing | - |
| 3 | Synthetic and recorded media sources | docs/dforge/specs/2026-12-09-media-sources-design.md | R25-R26 | doing | Exit criterion, local bench run 2026-12-10 at d4dc5e2 (sink verified/requested, encodedToReceived less 1 ms p50/p99): desktop loss0 5,398/5,400, 0.09/2.36 ms; desktop loss1 5,381/5,400, 0.08/2.18 ms; desktop loss5 5,341/5,400, 0.09/2.22 ms; game loss0 1,187/1,200, 3.63/8.20 ms; game loss1 1,187/1,200, 3.99/8.00 ms; game loss5 1,181/1,200, 3.79/8.13 ms; sink counters 0 in every run. The 8 ms p50 and 16 ms p99 bound holds in every run; game loss0 and loss1 verify 98.9% (13 congestion skips) against A13's 99%, held to a floor under media-sources register row 6 (deferred, owner decision; also A12's synthetic game rows) |
| 4 | Encoder control logic | Encoder control logic | R27-R28 | open | - |
| 5 | Statistics and diagnostics | Statistics and diagnostics | R29-R30 | open | - |
| 6 | Local worker link | Local worker link | R176 | open | - |
