# Windows Dynamic Lighting for the Gigabyte B450 AORUS M

Control the RGB of a **Gigabyte B450 AORUS M** motherboard from **Windows 11 Settings → Personalization → Dynamic
Lighting**, with no RGB Fusion running in the background. Pick a colour or an effect (Rainbow, Wave, Breathing…)
the same way you would for a Dynamic Lighting keyboard or mouse. Games and apps that support Dynamic Lighting can
drive it too.

It works on current BIOS releases. Since BIOS **F60**, OpenRGB and similar tools no longer control this board's
lighting ([OpenRGB #1243](https://gitlab.com/CalcProgrammer1/OpenRGB/-/issues/1243)). This project was developed
and tested on **BIOS F68c**.

```text
Settings > Dynamic Lighting ─► virtual HID LampArray ─► AorusLampBridge (background task)
                                                      ─► PawnIO (signed SMBus driver) ─► RGB Fusion 2 controller
```

> **Not affiliated with Gigabyte.** This is an independent, community project. Use it at your own risk.

## Does it work on my PC?

| Requirement | Notes |
|---|---|
| Motherboard | **Gigabyte B450 AORUS M** only. The installer checks the exact board name and refuses anything else. |
| Lighting controller | RGB Fusion 2 over **SMBus** (ITE IT8295), which is what this board uses. Boards with the USB controller (IT5702/IT8297) are not supported. |
| BIOS | Pre-F60 and F60+ releases. The bridge verifies the controller before it writes anything. Tested on F68c. |
| Windows | Windows 11, 64-bit (Dynamic Lighting is a Windows 11 feature). |
| Driver | [PawnIO](https://pawnio.eu) must be installed (signed; no test-signing mode needed). |

**Zones:** the controller drives each lighting zone in a single colour (the ARGB header is animated as one
zone). By default the bridge exposes **D_LED1**, the 5 V ARGB header. Further zones can be added once verified
(see [docs/DEVELOPING.md](docs/DEVELOPING.md#lamps)).

## Install

1. Install [PawnIO](https://pawnio.eu).
2. Download **`AorusLampBridge-Setup-<version>.exe`** from the
   [Releases](https://github.com/adamivie/aorus-b450-rgb-fusion-dynamic-lighting/releases) page and run it.
   Windows SmartScreen may warn about an unrecognised publisher: choose **More info → Run anyway**.
3. Leave **"Stop RGB Fusion … from starting with Windows"** ticked. The bridge pauses whenever RGB Fusion,
   GIGABYTE Control Center, OpenRGB or SignalRGB is running, because only one program can drive the controller.
4. Open **Settings → Personalization → Dynamic Lighting**. The board appears as
   **"AORUS RGB Fusion (B450 AORUS M)"**. Choose an effect.

The bridge then starts automatically at every boot. Uninstall it from **Settings → Apps**: that removes the
driver, its certificate and the startup task, and turns RGB Fusion's autostart back on.

**After a BIOS update**, run the installer again so it can re-verify the controller. Until then the bridge
refuses to start.

## Safety

Writing to the wrong device on a motherboard's SMBus can cause real trouble, so the bridge is deliberately
strict:

- **One board only.** It refuses to load its driver unless the board is exactly the B450 AORUS M by Gigabyte.
- **Never scans the bus.** It talks to exactly one address (0x68, the RGB controller) and can send only the
  three kinds of message the lighting protocol needs. There is no code path for anything else.
- **Verifies before writing.** It checks that the BIOS reports this controller type and reads the controller's
  firmware version. Any unknown or mismatched value is a refusal.
- **Plays nicely.** Every bus access holds the system-wide SMBus lock shared with HWiNFO, OpenRGB and other
  hardware tools. It stops after repeated bus errors instead of retrying blindly.
- **No security downgrades.** Secure Boot, memory integrity and driver signature enforcement stay on. The
  virtual HID driver is signed with a one-off certificate whose private key is destroyed after signing, so
  nothing else can ever be signed with it.

## Troubleshooting

| Symptom | What to do |
|---|---|
| Lights don't follow Dynamic Lighting | Make sure RGB Fusion / GCC isn't running (the bridge pauses for it). Check the latest log in `C:\ProgramData\AorusLampBridge\logs`. |
| The device is missing from Dynamic Lighting | Reboot once. Check that the **AorusLampBridge** task is running in Task Scheduler. |
| Installer says the board isn't supported | It is exactly B450 AORUS M only, by design. |
| Lights stopped after a BIOS update | Run the installer again (it re-verifies the controller). |

## How it works

Read **[docs/WRITEUP.md](docs/WRITEUP.md)** for the full story: how the Dynamic Lighting device is emulated, why
OpenRGB stopped working after BIOS F60, and how the controller protocol was worked out without copying anyone's
code.

Protocol details are in [docs/PROTOCOL.md](docs/PROTOCOL.md). Building, scripts and commands are in
[docs/DEVELOPING.md](docs/DEVELOPING.md).

## Credits and licensing

- Original code: **MIT** ([LICENSE](LICENSE)).
- [WinUHid](https://github.com/cgutman/WinUHid) by Cameron Gutman (MIT) provides the virtual HID driver.
- [PawnIO](https://pawnio.eu) and its signed [SMBus module](https://github.com/namazso/PawnIO.Modules)
  (LGPL-2.1-or-later) by namazso provide safe, signed SMBus access.
- The architecture follows
  [roethlar/GSkill-Windows-Dynamic-Lighting-Adapter](https://github.com/roethlar/GSkill-Windows-Dynamic-Lighting-Adapter),
  whose MIT-licensed device-setup helper is reused with its notice.
- [OpenRGB](https://gitlab.com/CalcProgrammer1/OpenRGB) (GPL-2.0-or-later) and GIGABYTE RGB Fusion were studied for
  interoperability only. The findings are written up as a specification, and no code was reused.

Full provenance: [docs/DEVELOPING.md](docs/DEVELOPING.md#licensing-and-provenance).
