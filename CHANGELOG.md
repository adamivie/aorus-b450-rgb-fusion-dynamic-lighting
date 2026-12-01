# Changelog

## Unreleased (0.3.0)

### Added
- **Installer** (`AorusLampBridge-Setup-<version>.exe`), built on Windows CI:
  - refuses to install on anything other than the B450 AORUS M or without PawnIO;
  - installs the driver, verifies the controller and registers the startup task;
  - includes a full uninstaller.
- **Competing RGB software autostart** (RGB Fusion, GIGABYTE Control Center, OpenRGB, SignalRGB) is disabled
  reversibly in Run keys, Startup folders, scheduled tasks and services, and restored on uninstall.
- **Tray app**: shows status and the lamp colour; pause/resume; what to show when Dynamic Lighting is off; quick
  links.
- **CLI**: `status`, `pause`, `resume` and `set-release`, with `--json`.
- **Device name**: Dynamic Lighting now shows the device as "AORUS RGB Fusion (B450 AORUS M)".
- **Docs**: README, write-up, developer guide, protocol notes, OpenRGB F60 findings, agent instructions.

### Verified
- **On the target PC** (BIOS F68c, IT8295 firmware 0x00020001): Dynamic Lighting drives D_LED1 (division 7).
- **On CI:**
  - the driver installs and Windows enumerates the virtual LampArray;
  - the autostart disable/restore test passes;
  - the driver uninstalls cleanly.

## 0.1.0

- First working bridge (script-based install).
