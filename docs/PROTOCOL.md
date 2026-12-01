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

## F60+ variant (superseded: see the RGB Fusion findings below)

[OpenRGB issue #1243](https://gitlab.com/CalcProgrammer1/OpenRGB/-/issues/1243) reports that BIOS F60 and
later change the SMBus protocol on 400-series AORUS boards (B450 AORUS ELITE V2, X470 AORUS ULTRA GAMING-CF).
The public issue text includes no protocol details. OpenRGB never merged a fix: its controller still speaks
only the protocol above, and its git history has no F60-related change. With no public description, an F60+
encoder would be a guess, so the adapter classifies `F60`+ as `F60Plus` and refuses to write. Supporting it
needs a characterisation, for example an SMBus trace of RGB Fusion 2 on an F60+ BIOS.

BIOS strings must match `^F[0-9]{1,3}[a-z]?$`. Anything else is `Unknown` and refused.

## Findings from GIGABYTE RGB Fusion 26.09.23.1 (UpdPack_B26.0923.1)

Behavioural facts read from LedLib2 24.01.12.01 (managed) and SMBCtrl.dll 25.1.22.1 (native, x86) for
interoperability. Recorded here as a specification; no GIGABYTE code is reused.

**How RGB Fusion picks a controller on a B450 (MB id `A_B450` = 105).** It gets two IDs from the BIOS through
a software SMI (port 0xB2, AX = 0xB364 for "LED ID v3", 0xB464 for "LED ID v4") and logs both to the
Application event log (source `LedLib2`: `LED ID v3 is 0x…`, `LED ID v4 is 0x…`). This project never issues
that SMI. It only reads the logged values.

| siv_pid = v3>>28 | led_func_type = (v4>>20)&0xF | Controller |
|---|---|---|
| 3 | > 6 | IT8295 at SMBus 0x68, 9 divisions (rounded up to 10 slots) |
| 3 | ≤ 6 | No MCU: GPIO-driven "mono" LEDs (`monocled.dll`) |
| ≥ 4 | ≠ 0 | IT8297-family USB HID controller |
| 2 | ≠ 0 | IT8295 |
| 1 | – | Older discrete MCU |

**IT8295 transport on B450: plain PIIX4 SMBus.** SMBCtrl only uses the FCH DesignWare I2C controllers for
MB ids > 110 and for addresses 0x65/0x66. For B450 it does a standard SMBus Block Write: HSTADD=0xD0,
HSTCMD=cmd, HSTDAT0=len, then the BLKDAT bytes, then HSTCNT=0x54. The only addition is toggling bit 1 of host
register 0x0D around the transfer (Intel's E32B bit). The UEFI `SMBMutex` variable handshake (GUID
`{01368881-C4AD-4B1D-B631-D57A8EC8DB6B}`) is used only on the Z270N-Gaming 5.

**IT8295 command set used by RGB Fusion** (8-bit address 0xD0 = 7-bit 0x68):

| Command | Transaction | Purpose |
|---|---|---|
| 0x20, 0x22, 0x24, 0x26, 0x28 | Block Write 32 bytes | Division slot pairs (same as the pre-F60 layout above) |
| 0x17 | Write Word 0x01FF when the board reports 9 divisions (all B450 IT8295 cases), else Write Byte 0xFF | Apply. RGB Fusion can also apply a single division with value `1 << division`. |
| 0x30 | Block Read 4 bytes | IT8295 firmware version (big-endian u32) |
| 0x19 | Block Write 16 or 20 bytes (20 for firmware 0x00020001-0x0003FFFF) | RGB strip pin/colour-order definition |
| 0x1E | Write Byte 0 | Commits the strip pin definition |

Firmware version classes RGB Fusion distinguishes: 0x0001xxxx (v1, 8 divisions), 0x0002xxxx (v2; 0x00020100
and 0x00020201 add "array control"; 0x00020500), 0x0003xxxx (v5, adds "all wave").

**What this means for "F60+".** Nothing in RGB Fusion keys on the BIOS version. It keys on the LED IDs and the
IT8295 firmware version. The F60 change reported in OpenRGB #1243 is therefore most likely one of:
(a) the BIOS reports different LED IDs, so RGB Fusion uses a different controller path;
(b) the IT8295 firmware differs (detectable through command 0x30);
(c) the strip pin definition (0x19) changed, so colours or headers map differently.
The `inventory` command answers (a) without touching hardware.

## Target board evidence (B450 AORUS M, BIOS F68c)

`inventory` on the target PC read RGB Fusion's own log: `LED ID v3 = 0x31030507`, `LED ID v4 = 0x08A0005F`
(siv_pid 3, led_func_type 10). Per the table above, RGB Fusion therefore drives this board through the IT8295
over SMBus with 10 slots and the 0x01FF word apply. That is the same command set the encoder already emits.
F60+ writes are now allowed only through `VariantGate`, which requires those logged IDs and a recognised
IT8295 firmware version read from command 0x30 immediately before writing.

## Verified on hardware (2026-11-30, B450 AORUS M, BIOS F68c, IT8295 firmware 0x00020001)

- `fwversion`: Block Read 0x30 at 0x68 returned `00 02 00 01` (class v2).
- `test-zone --division 7 --color FF0000`: the ARGB strip on **D_LED1** turned solid red. So division 7 =
  D_LED1, the slot byte order (4 = blue, 5 = green, 6 = red) is correct, and Block Write 0x26 plus Write Word
  0x01FF to 0x17 is accepted on F68c. The strip is driven as one zone (per-zone only, as expected).
- `test-zone --division 0`: both transactions ACKed; no visible change reported (division 0 unmapped so far).
- Not yet mapped: divisions 0-6 and 8. RGB Fusion treats 7 and 8 as the digital headers (register 0x36
  enables or disables digital-strip output) and 4+ as strip headers with colour-order calibration (0x19).
