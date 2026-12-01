# Developing AorusLampBridge

Technical reference for contributors: the safety gates in detail, lamp configuration, building, the
installer pipeline, the PowerShell scripts, and every command. Users only need the [README](../README.md).

```text
Windows Dynamic Lighting → virtual HID LampArray (WinUHid UMDF driver) → AorusLampBridge (SYSTEM task)
                         → PawnIO signed SmbusPIIX4 module → IT8295 at SMBus 0x68
```

Repository layout:

| Path | Contents |
|---|---|
| `src/AorusLampBridge.Core` | Platform-neutral logic: protocol encoder, safety gates, LampArray, autostart, install model (unit-tested) |
| `src/AorusLampBridge` | Windows app: PawnIO backend, WinUHid transport, bridge service, installer back end, CLI |
| `src/AorusLampBridge.Tray` | Tray app (WinForms, Windows-only build); control pipe client |
| `tests/AorusLampBridge.Tests` | xUnit tests (run on Linux and Windows) |
| `third_party/WinUHid` | Unmodified WinUHid source at a pinned commit |
| `native/` | WPP shim for the driver build; `AorusDeviceSetup` helper |
| `scripts/` | Build, sign, install and uninstall scripts; `Setup.ps1` / `Status.ps1` / `Remove.ps1` |
| `installer/` | Inno Setup script |
| `docs/` | [WRITEUP.md](WRITEUP.md) (the story), [PROTOCOL.md](PROTOCOL.md) (controller specification) |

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

## Installer

GitHub Actions (`.github/workflows/build.yml`) builds **`AorusLampBridge-Setup-<version>.exe`** on Windows: unit
tests, app publish, the WinUHid driver from source, signing with a one-off key that is deleted afterwards, a
driver-install + virtual-LampArray self-test on the runner (no SMBus), and the Inno Setup installer. Tags `v*`
publish a GitHub release.

The installer refuses to run on any board other than the B450 AORUS M or without PawnIO, offers to close RGB
Fusion, installs the driver, verifies the controller, and registers the startup task. It upgrades installs made
with the scripts below, and appears in Settings > Apps with a full uninstaller. Build it locally with
`scripts\Build-Installer.ps1` (needs Inno Setup 6) after the native build and signing steps.

## Installing with the scripts (developers)

Prerequisite: [PawnIO](https://pawnio.eu/) installed.

**Double-click `Setup.cmd`** and accept the administrator prompt. It is safe to re-run (each step is
skipped when already done) and is also how you update:

1. Offers to install the Visual Studio 2022 C++ Build Tools with winget if they are missing (needed once, only
   to compile the driver).
2. Builds the WinUHid driver from source against the pinned, hash-checked Windows SDK/WDK NuGet packages
   (asks you to accept Microsoft's license), and signs it with a one-off local certificate whose private key is
   then deleted.
3. Installs the driver: trusts that public certificate (LocalMachine Root + TrustedPublisher) and creates the
   `Root\WinUHid` device. Secure Boot, memory integrity and test-signing are untouched.
4. Offers to close RGB Fusion / GCC / OpenRGB / SignalRGB, then installs the app to
   `%ProgramFiles%\AorusLampBridge`, runs `verify` (all gates + firmware read), and registers the
   `AorusLampBridge` task (SYSTEM, at every startup + 20 s, restarts on failure).

Then choose effects in Settings → Personalization → **Dynamic Lighting**.

- **`Status.cmd`**: read-only health check (task, process, virtual device, evidence vs current BIOS,
  competing RGB apps and their autostart entries, end of the latest log).
- **`Uninstall.cmd`**: removes the app, task, driver, driver package and certificate trust. PawnIO stays.

**Reboots:** the driver device and the startup task persist, so the bridge comes back on its own after every
boot. Two things stop it from working:
- RGB Fusion starting with Windows. The bridge pauses while it runs. The installer (checkbox, on by default) and
  `Setup.cmd` disable competing RGB software's autostart everywhere it can live: Run keys and Startup folders
  (via Task Manager's StartupApproved flags, so it shows as Disabled there), scheduled tasks, and services
  (set to Manual). Changes are recorded in `%ProgramData%\AorusLampBridge\startup-changes.json` and undone on
  uninstall; `AorusLampBridge.exe startup-scan | startup-disable | startup-restore` does the same by hand.
- A BIOS update. The bridge refuses to run on a BIOS it has no evidence for; run `Setup.cmd` again.

The individual steps are also available as `scripts\Build-Native.ps1`, `Sign-Driver.ps1`,
`Install-Driver.ps1`, `Install-App.ps1`, `Uninstall-App.ps1` and `Uninstall-Driver.ps1`.
Logs: `%ProgramData%\AorusLampBridge\logs`.

## Commands

| Command | Hardware access |
|---|---|
| `doctor` | none (PCI identity only) |
| `inventory` | none |
| `fwversion` | one Block Read of 0x30 |
| `verify` | one Block Read of 0x30; writes evidence/config files |
| `test-zone --division N --color RRGGBB` | firmware read, one pair write + apply, after typing `WRITE` |
| `run` | the bridge service |
| `stop [--wait]` | signals a running bridge |
| `status` / `pause` / `resume` / `set-release <hold\|off\|RRGGBB>` `[--json]` | none (control pipe to the running bridge; no elevation) |
| `preflight` | none (OS, exact board, PawnIO present) |
| `installer-install --package D [--disable-competitor-startup]` | driver install, `verify`, startup task |
| `installer-uninstall [--purge]` | none on the SMBus; restores autostart, removes task and driver |
| `install-driver` / `uninstall-driver` / `install-task` / `uninstall-task` | none on the SMBus |
| `startup-scan` / `startup-disable` / `startup-restore` | none |
| `close-competitors` | none |
| `selftest-hid` | none (virtual LampArray only) |

## Build

```bash
dotnet test tests/AorusLampBridge.Tests
dotnet publish src/AorusLampBridge -c Release -o artifacts/AorusLampBridge
```

The native parts build only on Windows (`scripts\Build-Native.ps1`).

## Licensing and provenance

- Original code: MIT (see [LICENSE](../LICENSE)).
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
