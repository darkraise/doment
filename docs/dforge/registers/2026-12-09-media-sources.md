# Synthetic and recorded media sources — requirements

**Source:** roadmap: M2 register row 3 (R25-R26); M2 exit criterion; owner answers at brainstorming 2026-12-09
**Covers:** docs/dforge/specs/2026-12-09-media-sources-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | R25 A synthetic frame source and a recorded-bitstream replay source produce the frame sizes and timing of 1440p 120 Hz desktop and game content, so transport is tested with no capture or encoding hardware. | - | - | open | - |
| 2 | R26 A verifying sink checks the integrity, order and timing of every received frame. | - | - | open | - |
| 3 | M2 exit criterion: a synthetic stream with the frame sizes and timing of 1440p at 120 Hz crosses the test bench within the transport share of the latency budget at 0%, 1% and 5% loss (owner: 8 ms p50, 16 ms p99; this epic adds the bench scenarios and runs them). | - | - | open | - |
| 4 | Owner NVENC recordings of a real desktop and a real game, made later on Windows with a script this epic ships, are added as traces. | - | - | deferred | owner decision 2026-12-09 (Recordings: Both, staged): recorded by the owner after this epic; this epic ships the recording instructions and the converter |
