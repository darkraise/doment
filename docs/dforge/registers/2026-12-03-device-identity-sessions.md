# Device identity, pairing and encrypted sessions — requirements

**Source:** docs/dforge/specs/2026-11-24-doment-design.md, section 6, epic "Device identity, pairing and encrypted sessions"; docs/architecture.md, "Platform seams and build order", "Rules handed to later epics"
**Covers:** docs/dforge/specs/2026-12-03-device-identity-sessions-design.md

| # | Item | Assigned | Acceptance | State | Note |
|---|---|---|---|---|---|
| 1 | R14 Each device generates a key pair on first run; the private key is kept in operating-system key storage where the platform has one, otherwise in a file only the service account can read, and never leaves the device. | docs/dforge/plans/2026-12-03-device-identity-sessions.md | A1-A4 | doing | - |
| 2 | R15 Pairing mutually authenticates both devices with an out-of-band confirmation, and a short code cannot be guessed offline from a captured exchange. | docs/dforge/plans/2026-12-03-device-identity-sessions.md | A5-A11, A20, A31, A34, A35, A42 | doing | - |
| 3 | R16 Every channel is end-to-end authenticated and encrypted with keys derived from the pinned device keys, using only .NET and operating-system cryptography. | docs/dforge/plans/2026-12-03-device-identity-sessions.md | A12-A21, A30, A32, A34, A37-A39, A41 | doing | A32 2026-12-06: 230.8 s (load 8.12), 234.1 s (load 11.33) of 240 s; A30 clean baseline: requested 600 shown 600 onTime 600 |
| 4 | R17 The host keeps a list of paired devices; revoking one ends its live sessions within 5 seconds. | docs/dforge/plans/2026-12-03-device-identity-sessions.md | A22, A23, A28, A35, A36, A40 | doing | - |
| 5 | R18 One policy decision point authorises every channel (video, input, audio, clipboard, files, terminal, power); a test enumerates all entry points against it. | docs/dforge/plans/2026-12-03-device-identity-sessions.md | A24-A27 | doing | - |
| 6 | The device key storage seam gets its signature, a simulated implementation in Doment.Simulation and one contract suite, and a row in docs/architecture.md (architecture.md, Platform seams and build order: device key storage, M2, R14). | docs/dforge/plans/2026-12-03-device-identity-sessions.md | A3, A33 | doing | - |
| 7 | The build rejects, inside Doment.Protocol, the pointer-arithmetic library calls that need no unsafe keyword, without adding an analyzer package or a build-only project reference to it (architecture.md, Rules handed to later epics). | docs/dforge/plans/2026-12-03-device-identity-sessions.md | A29 | doing | - |
