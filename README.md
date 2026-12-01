# AorusLampBridge

Windows Dynamic Lighting bridge for the **Gigabyte B450 AORUS M**: its RGB Fusion 2 controller on SMBus
(ITE IT8295 at 0x68), not the USB ITE controller.

```text
Windows Dynamic Lighting → virtual HID LampArray (WinUHid UMDF driver) → AorusLampBridge (SYSTEM task)
                         → PawnIO signed SmbusPIIX4 module → IT8295 at SMBus 0x68
```

**Status.** Hardware-verified on the target PC (BIOS F68c, IT8295 firmware 0x00020001): D_LED1 (division 7)
turned red from the `test-zone` tool. The bridge (LampArray, WinUHid transport, service, scripts) is built
and unit-tested, but has not yet run on hardware.

## Safety gates (all fail closed)

1. Must run elevated (or as SYSTEM).
2. WMI `Win32_BaseBoard.Product` must be exactly `B450 AORUS M` and the manufacturer exactly
   `Gigabyte Technology Co., Ltd.` (ordinal comparison, no trimming).
3. `Win32_BIOS.SMBIOSBIOSVersion` is logged and classified as pre-F60, F60+ or unknown. Unknown is refused.
   Before any write, a variant gate requires (a) RGB Fusion's LED IDs to select the IT8295 (mandatory on F60+;
   any other path is refused on every BIOS) and (b) an IT8295 firmware version, read from the device, in a
   class RGB Fusion recognises. The service uses evidence recorded by `verify` (tied to the BIOS version) and
   re-reads the firmware at every start; any mismatch is a refusal.
4. Refuses (tool) or pauses (service) while RGB Fusion, GIGABYTE Control Center, OpenRGB or SignalRGB is
   running, matched by process name, install path or running service. Enumeration failure counts as present.
5. PawnIO is loaded only after gates 1-2 pass. The `SmbusPIIX4.bin` hash is pinned. The SMBus controller must
   be PCI `1022:790B` with Gigabyte subsystem vendor `1458`.
6. Every bus operation holds `Global\Access_SMBUS.HTP.Method`, the mutex shared with HWiNFO, OpenRGB and
   other hardware tools.
7. The hardware layer can only send a 32-byte block write to 0x68 at command 0x20/0x22/0x24/0x26/0x28, the
   apply word 0x01FF at 0x17, or the 4-byte firmware-version block read at 0x30. There is no other read,
   probe or scan code. The service stops after 5 consecutive SMBus errors.

## Lamps

Zones are **one colour each** (the IT8295 has no per-LED buffer; the ARGB header is one zone driven by the MCU
firmware). The default `config.json` exposes one lamp, **D_LED1 (division 7)**, the only zone verified and the
only one wired on this PC. More lamps can be added in `%ProgramData%\AorusLampBridge\config.json`
(division, name, `positionMm` [x, y, z] in the chassis frame, purposes). Only list verified divisions:
the other division of a written pair is held off.

## Installing the bridge

Prerequisites on the PC:
- [PawnIO](https://pawnio.eu/) (already installed).
- Visual Studio 2022 Build Tools with the x64 MSVC compiler, used only to compile the driver from source:

  ```powershell
  winget install --id Microsoft.VisualStudio.2022.BuildTools --override "--quiet --wait --add Microsoft.VisualStudio.Component.VC.Tools.x86.x64"
  ```

From this folder (the prebuilt app is in `artifacts\AorusLampBridge`):

1. `.\scripts\Build-Native.ps1` (normal PowerShell). Downloads the pinned Windows SDK/WDK NuGet packages
   (SHA-256 checked), asks you to accept Microsoft's license, and compiles the WinUHid driver, its client DLL and
   `AorusDeviceSetup.exe` into `artifacts\native`. Installs nothing.
2. `.\scripts\Sign-Driver.ps1` (normal PowerShell). Creates a one-off local code-signing certificate, signs the
   driver and its catalog, exports the public certificate, then **deletes the private key**.
3. `.\scripts\Install-Driver.ps1` (**Administrator**). Verifies the signed files, trusts the public certificate
   (LocalMachine Root + TrustedPublisher), creates the `Root\WinUHid` device. Recorded for clean removal.
   Secure Boot, memory integrity and test-signing are untouched.
4. Close RGB Fusion, then `.\scripts\Install-App.ps1` (**Administrator**). Copies the app to
   `%ProgramFiles%\AorusLampBridge`, runs `verify` (all gates + firmware read; records evidence), registers the
   `AorusLampBridge` scheduled task (SYSTEM, at startup + 20 s, restart on failure) and starts it.
5. Settings → Personalization → **Dynamic Lighting**: the device appears as a HID LampArray with one lamp.

Disable RGB Fusion's own startup (or uninstall it): the bridge pauses whenever it is running. After a BIOS
update or an RGB Fusion change, run `"%ProgramFiles%\AorusLampBridge\AorusLampBridge.exe" verify` again
(elevated, RGB Fusion closed); the service refuses to start on a BIOS it has no evidence for.

Logs: `%ProgramData%\AorusLampBridge\logs`. Removal: `.\scripts\Uninstall-App.ps1`, then
`.\scripts\Uninstall-Driver.ps1` (both elevated).

## Commands

| Command | Hardware access |
|---|---|
| `doctor` | none (PCI identity only) |
| `inventory` | none |
| `fwversion` | one Block Read of 0x30 |
| `verify` | one Block Read of 0x30; writes evidence/config files |
| `test-zone --division N --color RRGGBB` | firmware read, one pair write + apply, after typing `WRITE` |
| `run` | the bridge service |
| `stop` | signals a running bridge |

## Build

```bash
dotnet test tests/AorusLampBridge.Tests
dotnet publish src/AorusLampBridge -c Release -o artifacts/AorusLampBridge
```

The native parts build only on Windows (`scripts\Build-Native.ps1`).

## Licensing and provenance

- Original code: MIT (see `LICENSE`).
- `third_party/WinUHid`: [WinUHid](https://github.com/cgutman/WinUHid) by Cameron Gutman, MIT, unmodified source
  at commit `d6cebbef5c7909168d1f881185be8f607d6aefd4`. Built with WPP tracing compiled out (`native/compat`).
- `native/DeviceSetup/AorusDeviceSetup.cpp`: derived from the MIT-licensed `RoyalDeviceSetup` helper of
  [roethlar/GSkill-Windows-Dynamic-Lighting-Adapter](https://github.com/roethlar/GSkill-Windows-Dynamic-Lighting-Adapter)
  (notice kept). The rest of that project, which has no license, was used as an architectural reference only.
- `modules/SmbusPIIX4.bin`: official signed module from
  [PawnIO.Modules 0.2.12](https://github.com/namazso/PawnIO.Modules/releases/tag/0.2.12), LGPL-2.1-or-later,
  SHA-256 `91F9B4B1C39E3D399CE48477A89D8F6BD3E58A2241064A4DAEC3A1513DFF56E5`.
- HID LampArray: clean-room from the USB HID Usage Tables (Lighting and Illumination page).
- RGB Fusion 2 protocol: clean-room. OpenRGB (GPL-2.0-or-later) and GIGABYTE RGB Fusion 26.09.23.1 were studied
  for interoperability; findings are recorded as a specification in `docs/PROTOCOL.md`, and no code was reused.
- Windows SDK/WDK: downloaded by the build script from nuget.org under Microsoft's license; not redistributed.
