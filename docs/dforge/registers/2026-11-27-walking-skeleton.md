# Walking skeleton — requirements

**Source:** docs/dforge/specs/2026-11-24-doment-design.md, section 6, epic "Walking skeleton"; docs/architecture.md, "Worker link", "Platform seams and build order", "Module map"
**Covers:** docs/dforge/specs/2026-11-27-walking-skeleton-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | R11 A Linux agent and the command-line client connect over UDP through the test bench, exchange control messages, and carry a synthetic frame stream end to end. | - | - | open | - |
| 2 | The capture seam IFrameCapture has its signature declared by the walking skeleton, with a simulated implementation in Doment.Simulation and one contract suite (docs/architecture.md, Platform seams). | - | - | open | - |
| 3 | The walking skeleton uses the in-process implementation of the worker link (docs/architecture.md, Worker link). | - | - | open | - |
| 4 | The walking skeleton's synthetic stream runs in a simulation build of the agent; simulation never ships in a release binary (docs/architecture.md, Module map rules). | - | - | open | - |
