# Measurement harness — requirements

**Source:** docs/dforge/specs/2026-11-24-doment-design.md, section 6, epic "Measurement harness"; docs/architecture.md, "Platform seams and build order", "Rules handed to later epics"
**Covers:** docs/dforge/specs/2026-11-28-measurement-harness-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | R12 Every frame carries timestamps for each stage it passes (capture, encode, send, receive, decode, present); the harness reports p50 and p99 per stage and end to end without a camera, and writes a machine-readable report. | - | - | open | - |
| 2 | R13 The harness measures frame delivery (late, dropped and duplicated frames) over a timed run. | - | - | open | - |
| 3 | The video encode, video decode and presentation seams (IVideoEncoder, IVideoDecoder, IFramePresenter) have their signatures declared by the Measurement harness, each with a simulated implementation in Doment.Simulation and one contract suite (docs/architecture.md, Platform seams). | - | - | open | - |
