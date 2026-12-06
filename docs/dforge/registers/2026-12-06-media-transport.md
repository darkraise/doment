# Media transport — requirements

**Source:** docs/dforge/specs/2026-11-24-doment-design.md, section 6, epic "Media transport"; docs/architecture.md, "Platform seams and build order", "Rules handed to later epics"
**Covers:** docs/dforge/specs/2026-12-06-media-transport-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | R19 Media travels over a first-party UDP protocol with packets of at most 1200 bytes, paced across the frame interval. | docs/dforge/plans/2026-12-06-media-transport.md | A1, A5, A6, A23 | planned | - |
| 2 | R20 Loss is recovered with forward error correction plus reference-frame invalidation or intra refresh requests, without full-keyframe storms; verified at 1% and 5% random loss and at burst loss. | docs/dforge/plans/2026-12-06-media-transport.md | A4, A7-A11, A24, A28, A31, A33 | planned | - |
| 3 | R21 Congestion control changes the bitrate within 1 second of a capacity change, and a fixed-bitrate mode exists. | docs/dforge/plans/2026-12-06-media-transport.md | A12-A14 | planned | - |
| 4 | R22 Video is never buffered: under congestion, end-to-end latency stays bounded and frames are dropped instead. | docs/dforge/plans/2026-12-06-media-transport.md | A15, A19, A35 | planned | - |
| 5 | R23 A reliable ordered control channel shares the session, and the session still works over TCP when UDP is blocked. | docs/dforge/plans/2026-12-06-media-transport.md | A16-A19, A32 | planned | - |
| 6 | R24 Packets carry DSCP marking where the operating system permits it. | docs/dforge/plans/2026-12-06-media-transport.md | A20, A21 | planned | - |
| 7 | It replaces wire format version 0, and its format carries the sealed envelope (connection id, packet number, tag) within 1,200 bytes in all (R19). It lifts the simulation-only restriction on listen, connect, pair, devices and hosts together; --yes stays simulation-only. Packet marking (R24) builds on IDatagramSocket (architecture.md, Rules handed to later epics). | docs/dforge/plans/2026-12-06-media-transport.md | A1-A3, A25, A29 | planned | - |
| 8 | It carries Timing and the probe exchange in the format that replaces version 0. Version 0's 100,000-frame bound limits a timed run to about 14 minutes at 120 frames per second, short of SM1's 30 (architecture.md, Rules handed to later epics). | docs/dforge/plans/2026-12-06-media-transport.md | A26, A27 | planned | - |
| 9 | High-resolution timers and thread scheduling, and packet marking and network interfaces, each get a seam in M2 and a row in the seam table (architecture.md, Platform seams and build order). | docs/dforge/plans/2026-12-06-media-transport.md | A20-A22, A30, A34 | planned | - |
