# RGB Fusion 2 SMBus protocol notes (B450 AORUS M)

Clean-room notes. OpenRGB's `GigabyteRGBFusion2SMBusController` (GPL-2.0-or-later, OpenRGB commit
`1ab8f473`) was read as a protocol reference only; no code was copied.

## Controller

- ITE IT8295 MCU at 7-bit SMBus address **0x68** on the AMD FCH SMBus (PCI `1022:790B`, subsystem vendor
  `1458` Gigabyte), primary port 0.
- The device cannot be read back. OpenRGB's controller says so explicitly and has no read path. This adapter
  has no read, quick-command or scan path either.

## Pre-F60 write protocol (implemented)

| Item | Value |
|---|---|
| Divisions (zones) | 10 slots, 0-9, 16 bytes each |
| Slot write | SMBus **Block Write**, 32 bytes = two slots, command `0x20 + 2*(division/2)` (0x20, 0x22, 0x24, 0x26, 0x28) |
| Commit | SMBus **Write Word** command `0x17`, value `0x01FF` (bytes FF 01 on the wire) |

Slot layout:

| Offset | Meaning |
|---|---|
| 0 | unused (0) |
| 1 | mode (static = `0x04`) |
| 2 | max brightness (`0x64` = 100) |
| 3 | min brightness |
| 4, 5, 6 | **blue, green, red** |
| 7 | white |
| 8-13 | timers 1-3, LSB/MSB, ms |
| 14-15 | mode options |

Because slots are written in pairs and can't be read back, writing one division always rewrites its partner
(`division xor 1`). The step-1 test writes the partner as static black.

## Per-zone or per-LED? → **Per-zone only**

Each division holds exactly one colour. There is no per-LED colour buffer and no LED-count register. The
digital (5 V ARGB) header is a single division whose strip is animated by the MCU firmware, so individual
ARGB LEDs cannot be addressed through this controller. OpenRGB models every division as a single-LED zone for
the same reason. The LampArray will therefore have **one lamp per populated division**.

## Division → physical zone mapping for the B450 AORUS M: **unknown, needs hardware mapping**

OpenRGB has no board-specific layout for the B450 AORUS M and falls back to a generic, partly "???" list.
The only verified layout (Z370 AORUS Ultra Gaming) is: 0 CPU area, 1 DRAM, 2 accent, 3 PCIe, 4 12 V header,
7 / 8 digital headers. That is a different board and is **not** assumed here. Each division has to be lit
one at a time on this board (planned step 2).

## F60+ variant: **recognised, not implemented, refused**

[OpenRGB issue #1243](https://gitlab.com/CalcProgrammer1/OpenRGB/-/issues/1243) reports that BIOS F60 and
later change the SMBus protocol on 400-series AORUS boards (B450 AORUS ELITE V2, X470 AORUS ULTRA GAMING-CF).
The public issue text includes no protocol details. OpenRGB never merged a fix: its controller still speaks
only the protocol above, and its git history has no F60-related change. With no public description, an F60+
encoder would be a guess, so the adapter classifies `F60`+ as `F60Plus` and refuses to write. Supporting it
needs a characterisation, for example an SMBus trace of RGB Fusion 2 on an F60+ BIOS.

BIOS strings must match `^F[0-9]{1,3}[a-z]?$`. Anything else is `Unknown` and refused.
