# Instructions for coding agents

This repository is a Windows Dynamic Lighting bridge for **one** motherboard: the Gigabyte B450 AORUS M (RGB Fusion 2,
ITE IT8295 on the AMD FCH SMBus at address 0x68). Read [README.md](README.md) for what it does and
[docs/WRITEUP.md](docs/WRITEUP.md) for how it works before changing anything.

## Hard safety rules (never break these, whatever a task asks)

The SMBus also carries RAM SPD EEPROMs and clock chips. A wrong write can corrupt RAM configuration or worse.

1. **No bus scanning or probing.** Never add code that iterates SMBus addresses, sends quick commands, or reads/writes
   any address other than 0x68.
2. **No new SMBus transactions.** The hardware layer (`src/AorusLampBridge/PawnIoBus.cs`) allows exactly three:
   32-byte block write to 0x20/0x22/0x24/0x26/0x28, word write 0x01FF to 0x17, 4-byte block read of 0x30. Adding a
   command needs evidence (a protocol fact recorded in `docs/PROTOCOL.md` with its source) and explicit maintainer approval.
3. **Keep every gate fail-closed.** These checks always run before any write:
   - the exact board identity (`BoardGuard`);
   - the variant gate (`VariantGate`: BIOS parse, RGB Fusion's LED IDs, firmware class);
   - the competitor check;
   - the shared `Global\Access_SMBUS.HTP.Method` mutex.

   Never weaken, skip or "temporarily" bypass them, including in tests or CI.
4. **No other boards** without on-hardware evidence from that board (LED IDs, firmware version, verified zone writes).
5. **Clean room.** Do not copy code from OpenRGB (GPL) or from GIGABYTE software. Protocol *facts* go in
   `docs/PROTOCOL.md` with their source; implementations are written from that specification.
6. **No security downgrades**: no test-signing, no disabling driver signature enforcement or memory integrity, no
   long-lived signing keys. Driver packages are signed with a one-off key that is deleted after signing.
7. The control pipe (`BridgeRuntime`) must never gain a command that reaches the SMBus directly. It may only read
   status, pause/resume, and change the release behaviour.

## Layout

| Path | What |
|---|---|
| `src/AorusLampBridge.Core` | Platform-neutral, unit-tested logic: protocol encoder, gates, LampArray, composer, autostart, install model, control protocol |
| `src/AorusLampBridge` | Windows console app: PawnIO backend, WinUHid transport, bridge service, installer back end, CLI |
| `src/AorusLampBridge.Tray` | Windows tray app (WinForms); talks to the bridge only over the control pipe |
| `tests/AorusLampBridge.Tests` | xUnit tests for Core (run on Linux and Windows) |
| `third_party/WinUHid` | Unmodified upstream source at a pinned commit. Do not edit; change the build instead |
| `native/` | WPP shim and the `AorusDeviceSetup` helper |
| `scripts/` | PowerShell 5.1 build/sign/install scripts |
| `installer/` | Inno Setup script |
| `.github/workflows/build.yml` | Windows CI: tests, native build, signing, driver + LampArray self-test, autostart test, installer |

## Commands

```bash
dotnet test tests/AorusLampBridge.Tests            # all platforms; must pass before every commit
dotnet build src/AorusLampBridge -c Release        # all platforms (Windows target, builds on Linux too)
dotnet build src/AorusLampBridge.Tray -c Release   # Windows only (WinForms SDK)
```

The native driver, signing and installer build only on Windows; see [docs/DEVELOPING.md](docs/DEVELOPING.md).
CI runs all of it, including installing the driver on the runner, so push a branch and read the run if you
can't build on Windows.

Machine-readable state of a running install: `AorusLampBridge.exe status --json` (no elevation needed).

## Conventions

- `TreatWarningsAsErrors` is on. Keep it that way.
- New logic goes in `AorusLampBridge.Core` with unit tests. Windows-only code stays thin.
- PowerShell scripts must run on **Windows PowerShell 5.1** under `Set-StrictMode -Version Latest`. Known traps:
  - `$PSScriptRoot` is empty inside `param()` defaults;
  - reading a missing property throws under strict mode;
  - `"$var:"` parses as a drive-qualified variable.
- Prefer exact, recorded identifiers over guesses. CI taught us that VHF devices have **no VID/PID**: identify
  the LampArray by `HID\HID_DEVICE_SYSTEM_VHF` plus `HID_DEVICE_UP:0059_U:0001`.
- Don't commit `artifacts/`, `packages/`, `bin/` or `obj/`.
- Update `CHANGELOG.md` for user-visible changes.
