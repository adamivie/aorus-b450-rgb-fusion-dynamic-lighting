# AorusLampBridge

Windows Dynamic Lighting bridge for the **Gigabyte B450 AORUS M**: its RGB Fusion 2 controller on SMBus
(ITE IT8295 at 0x68), not the USB ITE controller.

```text
Windows Dynamic Lighting → virtual HID LampArray (WinUHid) → AorusLampBridge (SYSTEM task) → PawnIO SmbusPIIX4 → 0x68
```

**Status: step 1 only.** This build is a diagnostic and single-zone test tool. It has no LampArray, virtual HID
driver or scheduled task yet; those wait for your OK on step 1.

## Safety gates (all fail closed)

1. Must run elevated.
2. WMI `Win32_BaseBoard.Product` must be exactly `B450 AORUS M` and the manufacturer exactly
   `Gigabyte Technology Co., Ltd.` (ordinal comparison, no trimming).
3. `Win32_BIOS.SMBIOSBIOSVersion` is logged and classified as pre-F60, F60+ or unknown. Unknown is refused.
   Before any write, a variant gate also requires (a) the LED IDs RGB Fusion logged to select the IT8295
   (mandatory on F60+; any other path is refused on every BIOS), and (b) an IT8295 firmware version, read
   from the device, in a class RGB Fusion recognises (see [docs/PROTOCOL.md](docs/PROTOCOL.md)).
4. Refuses if RGB Fusion, GIGABYTE Control Center, OpenRGB or SignalRGB is running, matched by process
   name, install path or running service. Refuses if processes can't be enumerated.
5. PawnIO is loaded only after gates 1-2 pass. The `SmbusPIIX4.bin` hash is pinned. The SMBus controller must
   be PCI `1022:790B` with Gigabyte subsystem vendor `1458`.
6. Every bus operation holds `Global\Access_SMBUS.HTP.Method`, the mutex shared with HWiNFO, OpenRGB and
   other hardware tools.
7. The hardware layer can only send a 32-byte block write to 0x68 at command 0x20/0x22/0x24/0x26/0x28, the
   apply word 0x01FF at 0x17, or the 4-byte firmware-version block read at 0x30. There is no other read,
   probe or scan code.

## Step 1 on the PC

Prerequisite: install [PawnIO](https://pawnio.eu/) (signed driver; no test-signing).

1. Copy the `AorusLampBridge` folder (the exe plus `modules\` and `licenses\`) to the PC.
2. Close RGB Fusion, GCC, OpenRGB and SignalRGB.
3. Open an **Administrator** terminal in that folder and run the read-only check:

   ```powershell
   .\AorusLampBridge.exe doctor
   ```

   This reads WMI and loads PawnIO. It sends no SMBus transactions.

4. If every line says PASS, write one static colour to one division:

   ```powershell
   .\AorusLampBridge.exe test-zone --division 0 --color FF0000
   ```

   It prints the exact two transactions and waits for you to type `WRITE`. Division 0 is written red and
   its pair partner, division 1, is written off (this is unavoidable, see PROTOCOL.md).

5. Note which physical LEDs changed and what colour they show. Pure red tells us the channel order: green or
   blue means the B/G/R mapping is wrong. Logs are in `%ProgramData%\AorusLampBridge\logs`.

No restore is possible because the controller can't be read back. Your normal colours return when RGB Fusion
or the BIOS reprograms the controller.

## Build

```powershell
dotnet test tests/AorusLampBridge.Tests
dotnet publish src/AorusLampBridge -c Release -o artifacts/AorusLampBridge
```

Builds on Windows or Linux with the .NET 8 SDK. The output is self-contained win-x64.

## Licensing and provenance

- Original code: MIT (see `LICENSE`).
- `modules/SmbusPIIX4.bin`: official signed module from
  [PawnIO.Modules 0.2.12](https://github.com/namazso/PawnIO.Modules/releases/tag/0.2.12), LGPL-2.1-or-later,
  SHA-256 `91F9B4B1C39E3D399CE48477A89D8F6BD3E58A2241064A4DAEC3A1513DFF56E5` (same binary as 0.2.11).
- Protocol: clean-room. OpenRGB (GPL-2.0-or-later) was used as a behavioural reference only.
- Architecture follows [roethlar/GSkill-Windows-Dynamic-Lighting-Adapter](https://github.com/roethlar/GSkill-Windows-Dynamic-Lighting-Adapter).
