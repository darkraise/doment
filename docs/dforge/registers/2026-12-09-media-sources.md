# Synthetic and recorded media sources — requirements

**Source:** roadmap: M2 register row 3 (R25-R26); M2 exit criterion; owner answers at brainstorming 2026-12-09
**Covers:** docs/dforge/specs/2026-12-09-media-sources-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | R25 A synthetic frame source and a recorded-bitstream replay source produce the frame sizes and timing of 1440p 120 Hz desktop and game content, so transport is tested with no capture or encoding hardware. | docs/dforge/plans/2026-12-09-media-sources.md | A1-A8, A14-A16, A18, A19 | doing | record.sh adds x264 -qmin 10 to spec section 4's encoder settings (ruling t12-a3, 2026-12-09): without it the still desktop frames are 6.6 KB and A3's median fails; content models carry 14 quantile levels (0, 0.1..0.9, 0.99, 0.995, 0.999, 1; ruling t13-a7, 2026-12-10), so A7's heavy-tailed p99 does not depend on the seed |
| 2 | R26 A verifying sink checks the integrity, order and timing of every received frame. | docs/dforge/plans/2026-12-09-media-sources.md | A9-A11, A17 | doing | - |
| 3 | M2 exit criterion: a synthetic stream with the frame sizes and timing of 1440p at 120 Hz crosses the test bench within the transport share of the latency budget at 0%, 1% and 5% loss (owner: 8 ms p50, 16 ms p99; this epic adds the bench scenarios and runs them). | docs/dforge/plans/2026-12-09-media-sources.md | A12, A13 | doing | - |
| 4 | Owner NVENC recordings of a real desktop and a real game, made later on Windows with a script this epic ships, are added as traces. | - | - | deferred | owner decision 2026-12-09 (Recordings: Both, staged): recorded by the owner after this epic; this epic ships the recording instructions and the converter |
| 5 | Owner action: add ffmpeg with libx264 to ghr's managed packages on the runner host before pushing the build/ci.sh verify change | - | - | open | - |
