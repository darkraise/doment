# Walking skeleton — requirements

**Source:** docs/dforge/specs/2026-11-24-doment-design.md, section 6, epic "Walking skeleton"; docs/architecture.md, "Worker link", "Platform seams and build order", "Module map"
**Covers:** docs/dforge/specs/2026-11-27-walking-skeleton-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | R11 A Linux agent and the command-line client connect over UDP through the test bench, exchange control messages, and carry a synthetic frame stream end to end. | docs/dforge/plans/2026-11-27-walking-skeleton.md | A1-A11, A17, A18, A20, A22-A26 | planned | - |
| 2 | The capture seam IFrameCapture has its signature declared by the walking skeleton, with a simulated implementation in Doment.Simulation and one contract suite (docs/architecture.md, Platform seams). | docs/dforge/plans/2026-11-27-walking-skeleton.md | A12 | planned | - |
| 3 | The walking skeleton uses the in-process implementation of the worker link (docs/architecture.md, Worker link). | docs/dforge/plans/2026-11-27-walking-skeleton.md | A13-A15 | planned | - |
| 4 | The walking skeleton's synthetic stream runs in a simulation build of the agent; simulation never ships in a release binary (docs/architecture.md, Module map rules). | docs/dforge/plans/2026-11-27-walking-skeleton.md | A16, A19, A21 | planned | - |
