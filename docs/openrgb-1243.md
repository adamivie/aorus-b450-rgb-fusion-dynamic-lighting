# OpenRGB issue #1243: findings for BIOS F60+

[OpenRGB #1243](https://gitlab.com/CalcProgrammer1/OpenRGB/-/issues/1243) reports that RGB Fusion 2 SMBus control
stopped working with BIOS F60 and later on some 400-series AORUS boards. It lists the B450 AORUS ELITE V2 and the
X470 AORUS ULTRA GAMING-CF. The issue text has no protocol details, and OpenRGB never changed its controller for
it. While building this project we collected data that may help. This page records it, and ends with a comment
ready to paste into the issue.

All facts below come from on-hardware tests on one board, and from analysing GIGABYTE RGB Fusion 26.09.23.1 for
interoperability. No GIGABYTE or OpenRGB code was copied. Details are in [PROTOCOL.md](PROTOCOL.md).

## What we measured (B450 AORUS M, BIOS F68c)

| Item | Value |
|---|---|
| RGB Fusion LED IDs (Application event log, source `LedLib2`) | `LED ID v3 = 0x31030507`, `LED ID v4 = 0x08A0005F` |
| Decoded | siv_pid 3, led_func_type 10, chip_id 1 |
| IT8295 firmware (block read, command 0x30, 4 bytes, big-endian) | `00 02 00 01` → 0x00020001 |
| SMBus controller | AMD FCH PIIX4, PCI 1022:790B, subsystem 1458:5001, port 0, I/O 0x0B00 |
| Write test | Block write of 32 bytes to 0x26 (divisions 6+7, static, division 7 red), then word write 0x01FF to 0x17: **the D_LED1 ARGB strip turned red** |

So on this board, with an F60+ BIOS, the classic OpenRGB command set (slot pairs at 0x20–0x28 plus the 0x01FF apply
word) **works**. Division 7 is D_LED1, and the colour byte order (B, G, R at offsets 4–6) is correct.

## How RGB Fusion chooses a controller

RGB Fusion doesn't look at the BIOS version. At start-up it gets two IDs from the BIOS through a software SMI
(port 0xB2, AX = 0xB364 / 0xB464). It logs them, then for B450 boards (internal MB id 105) picks:

| siv_pid = v3 >> 28 | led_func_type = (v4 >> 20) & 0xF | Controller |
|---|---|---|
| 3 | > 6 | IT8295 over SMBus 0x68: 9 divisions, padded to 10 slots |
| 3 | ≤ 6 | No MCU: GPIO-driven single-colour LEDs |
| ≥ 4 | ≠ 0 | IT8297-family USB controller |
| 2 | ≠ 0 | IT8295 |

Other RGB Fusion behaviour relevant to the issue:

- **Apply command.** When the board reports 9 divisions (every B450 IT8295 case), the apply is a **Write Word 0x01FF to
  0x17**. Otherwise it is a **Write Byte 0xFF to 0x17**. RGB Fusion can also apply a single division with `1 << n`.
- **Firmware version.** RGB Fusion reads it at every start with a 4-byte block read of 0x30 and distinguishes
  classes 0x0001xxxx (8 divisions), 0x0002xxxx and 0x0003xxxx.
- **Strip pin definition.** The colour order of the strip headers is set with a block write to 0x19 (20 bytes for
  firmware 0x00020001–0x0003FFFF, else 16), committed by writing byte 0 to 0x1E.
- **Transport.** On B450 the transport is a plain PIIX4 SMBus block write, with no extra handshake. The FCH
  DesignWare I2C controllers are used only for MB ids above 110, and a UEFI `SMBMutex` variable handshake only on
  the Z270N-Gaming 5.

## What this project does and doesn't cover

| Point | Status |
|---|---|
| Control on an F60+ BIOS | Works on the **B450 AORUS M** (F68c) with the classic IT8295 command set. |
| The boards named in the issue (ELITE V2, X470 ULTRA GAMING) | **Not covered.** Our bridge refuses every board but the B450 AORUS M, and we have no data from those boards. |
| Boards whose BIOS now reports GPIO LEDs or the USB IT8297 | **Not covered.** No code for those paths. Our gate refuses rather than writing. |
| Byte apply (0xFF) for 8-division firmware | **Not implemented.** Not needed on our board. |
| Strip colour order (0x19 / 0x1E) | **Not implemented.** Not needed for D_LED1. |
| A fix in OpenRGB itself | **Not done.** It needs the per-board data asked for below. |

We could only read the issue's description; its comments require a GitLab login. Later discussion there may change
the picture.

## Hypotheses for the boards in the issue

1. **The BIOS now reports a different controller path.** If F60 changed the LED IDs on those boards
   (led_func_type ≤ 6, or siv_pid ≥ 4), RGB Fusion itself no longer drives an IT8295 there. Any IT8295 writes from
   OpenRGB would then go nowhere. The logged LED IDs settle this per board.
2. **Firmware class.** Boards that report 8 divisions use the byte apply (0xFF), not the word apply (0x01FF) that
   OpenRGB always sends.
3. **Detection.** OpenRGB detects the controller with a quick write to 0x68. A 4-byte block read of 0x30 returning a
   0x0001xxxx–0x0003xxxx version would be a more specific check that it really is an IT8295, and it tells which
   apply and strip settings apply.

## Collecting data on an affected board (read-only)

1. Start RGB Fusion once, then close it. It writes `LED ID v3/v4` to the Windows Application event log, source
   `LedLib2`.
2. Read them from Event Viewer, or run `AorusLampBridge.exe inventory` from this project. That command is
   read-only: it reads the event log and registry and never touches the SMBus. Note that this project's tools
   refuse to run on boards other than the B450 AORUS M, so on other boards use Event Viewer.
3. Report the BIOS version, both IDs, and whether RGB Fusion itself still controls the lights.

## Comment to post on the issue

> **Data point: B450 AORUS M on BIOS F68c works with the classic protocol. Notes on how RGB Fusion picks the controller.**
>
> I built a Windows Dynamic Lighting bridge for the B450 AORUS M
> (https://github.com/adamivie/aorus-b450-rgb-fusion-dynamic-lighting). On **BIOS F68c** the same command set
> OpenRGB uses works fine:
> - a 32-byte block write to 0x26 (divisions 6+7, static mode), then word write 0x01FF to 0x17, turned the
>   D_LED1 ARGB strip red;
> - division 7 = D_LED1, and the colour order B,G,R at offsets 4–6 is correct;
> - IT8295 firmware read via block read 0x30 is `00 02 00 01`.
>
> <!-- If you tested OpenRGB itself on this board, add the version and result here. -->
>
> Looking at how GIGABYTE RGB Fusion 26.09.23.1 decides what to drive (interoperability analysis only, no code
> copied): it doesn't check the BIOS version. It reads two IDs from the BIOS through a software SMI and logs them
> to the Application event log (source `LedLib2`: `LED ID v3 is 0x…`, `LED ID v4 is 0x…`). For B450 boards:
>
> | v3 >> 28 | (v4 >> 20) & 0xF | controller |
> |---|---|---|
> | 3 | > 6 | IT8295 over SMBus 0x68 |
> | 3 | ≤ 6 | no MCU (GPIO-driven LEDs) |
> | ≥ 4 | ≠ 0 | IT8297 USB |
>
> On my board the IDs are `0x31030507` / `0x08A0005F` (siv 3, func 10 → IT8295). If F60 changed these IDs on the
> ELITE V2 or the X470 ULTRA GAMING, RGB Fusion itself no longer drives an IT8295 there, which would explain
> OpenRGB "breaking". Could someone with an affected board post their BIOS version and the two `LED ID` lines
> from Event Viewer (after starting RGB Fusion once)?
>
> Two other details that might matter:
> - RGB Fusion uses word 0x01FF to 0x17 to apply only when the board reports 9 divisions; otherwise it writes the
>   byte 0xFF to 0x17.
> - A 4-byte block read of 0x30 returns the IT8295 firmware version (0x0001xxxx / 0x0002xxxx / 0x0003xxxx). That
>   could be a safer detection than the quick write.
>
> Full notes: https://github.com/adamivie/aorus-b450-rgb-fusion-dynamic-lighting/blob/main/docs/PROTOCOL.md
