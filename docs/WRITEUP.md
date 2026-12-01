# Bringing Windows Dynamic Lighting to the Gigabyte B450 AORUS M

Windows 11's Dynamic Lighting lets one settings page control the RGB on keyboards, mice and other devices, with
no vendor software running. Motherboards are left out unless their maker ships a driver, and Gigabyte doesn't for
400-series boards. This project fills that gap for the **B450 AORUS M**. This write-up covers how it works, the
detective work behind the BIOS F60 problem, and the safety decisions along the way.

## The goal

- Dynamic Lighting controls the board's RGB, at every boot, without RGB Fusion.
- It talks to the board's actual lighting controller, the **RGB Fusion 2 SMBus controller (ITE IT8295)**, not the
  USB controller found on newer boards.
- It is safe by construction. Motherboard SMBus buses also carry RAM SPD EEPROMs and clock chips, so the bridge
  must never scan the bus, write to an unknown device, or run on the wrong board.

## Architecture

```text
Windows Dynamic Lighting
   │  HID feature reports (LampArray: attributes, colour updates, autonomous mode)
   ▼
Virtual HID LampArray ── WinUHid UMDF driver (user-mode, locally signed)
   │  GET/SET feature callbacks
   ▼
AorusLampBridge.exe run ── scheduled task, runs as SYSTEM at boot
   │  lamp colours → zone colours → minimal SMBus writes (≤ 30/s, only on change)
   ▼
PawnIO + signed SmbusPIIX4 module ── AMD FCH SMBus (PCI 1022:790B)
   │  block write / word write to address 0x68 only
   ▼
ITE IT8295 RGB Fusion 2 controller ── zones, incl. the D_LED1 ARGB header
```

**Dynamic Lighting side.** Windows discovers lighting devices through the HID **LampArray** usage (USB HID
Lighting and Illumination page, 0x59). The bridge implements that interface from the published specification.
It reports one lamp per zone with a position in the case. When Windows sends colours, it turns them into
controller writes, and it hands control back when Windows sets "autonomous mode". A virtual HID device needs a
driver; [WinUHid](https://github.com/cgutman/WinUHid) is a small MIT-licensed user-mode driver built on
Microsoft's Virtual HID Framework (VHF).

**Hardware side.** [PawnIO](https://pawnio.eu) is a signed kernel driver that runs small, signed, sandboxed
modules. Its official SMBus module gives user-mode code bus transactions without disabling driver signature
enforcement or loading a vulnerable driver. The bridge wraps it in a hardware layer that can only address 0x68,
and only with the three kinds of transaction the lighting protocol needs.

## The controller protocol

OpenRGB's RGB Fusion 2 SMBus support documents the basics (it was used as a reference only; nothing was copied):

- Ten **zone slots** of 16 bytes: mode, brightness, then **blue, green, red**, timers and options.
- Slots are written in pairs with a 32-byte SMBus block write to commands 0x20, 0x22 … 0x28.
- Changes take effect after a word write of **0x01FF** to command **0x17**.
- The controller can't be read back, so writing one zone always rewrites its pair partner.

Each slot holds **one colour**. There's no per-LED buffer: the ARGB header's strip is animated by the controller's
own firmware as one zone. Per-LED ARGB control isn't possible through this controller, so each zone is one lamp.

## The F60 mystery

Since BIOS F60, OpenRGB doesn't work on several 400-series AORUS boards. The public bug report lists the boards
but says nothing about *why*. A wrong guess is risky here: writing an unknown protocol to an unknown device on
the SMBus is exactly what this project must avoid. So the first build simply **refused** to write on F60+ BIOSes.

Running the read-only checks on the target PC confirmed it: BIOS **F68c**, so writes were blocked.

To find out what changed, the official RGB Fusion 2 installer was analysed for interoperability, since it does
work on F68c. The key findings:

1. **RGB Fusion doesn't key on the BIOS version at all.** At start-up it asks the BIOS (through a software SMI)
   for two IDs, *LED ID v3* and *v4*, and picks one of three completely different control paths:
   - the IT8295 over SMBus;
   - plain GPIO-driven LEDs;
   - the USB IT8297.
2. **It logs those IDs to the Windows event log**, so they can be read without issuing the SMI ourselves.
3. **On B450 boards the IT8295 path is a plain SMBus block write**, the same command set OpenRGB uses.
4. **The controller reports its firmware version** with a 4-byte block read of command 0x30, and RGB Fusion
   adjusts its behaviour by firmware class.

On the target PC the logged IDs were `v3=0x31030507 v4=0x08A0005F`. Per RGB Fusion's own table that means the
IT8295 path, and a firmware read returned **0x00020001**. So the "F60 protocol change" isn't a new protocol on
this board. The likeliest explanation is that F60 changed what the BIOS reports, or the controller firmware, and
tools that assumed the old setup stopped working. The decompiled code was used only to derive facts, which are
recorded as a specification in [PROTOCOL.md](PROTOCOL.md).

That turned the hard-coded F60 refusal into an **evidence-based gate**. Before writing, all of these must hold:
- the board is exact;
- the BIOS release string parses;
- RGB Fusion's logged IDs select the IT8295 (mandatory on F60+);
- the firmware version, read live, is a class RGB Fusion recognises.

The first real write, red to zone 7, turned the **D_LED1** ARGB strip red. That confirmed the zone mapping,
the colour byte order and the protocol on F68c in one step.

## Making it a real product

- **Installer.** An Inno Setup wizard. The install logic itself lives in the app (logged and unit-tested): board
  and PawnIO checks, driver install with certificate trust, controller verification, and a SYSTEM startup task.
  The uninstaller reverses every recorded change.
- **Competing software.** RGB Fusion starts itself at logon, and its install package doesn't say how. Rather
  than guess, the bridge checks every autostart location for RGB Fusion, GCC, OpenRGB and SignalRGB:
  - Run keys and Startup folders: switched off with Task Manager's own on/off flag;
  - scheduled tasks: disabled;
  - services: set to Manual.

  Every change is recorded and undone on uninstall.
- **CI on real Windows.** GitHub Actions builds the driver from source against hash-pinned SDK/WDK packages and
  signs it with a one-off key. It then installs the driver on the runner, checks that Windows enumerates the
  virtual LampArray, and tests the autostart handling against fake RGB Fusion entries, before building the
  installer.

## Lessons from the virtual HID side

- **VHF devices have no VID/PID.** The bridge asks for VID 0000 / PID 8295, but VHF names its children
  `HID\HID_DEVICE_SYSTEM_VHF\…` and identifies them by top-level usage. A LampArray carries the hardware ID
  `HID_DEVICE_UP:0059_U:0001`. CI only went green after matching that, not the VID/PID.
- **Settings shows the driver's device name.** Dynamic Lighting first listed the board as "WinUHid Virtual HID
  Enumerator". The build now brands the driver's INF, so it shows as "AORUS RGB Fusion (B450 AORUS M)".
- **The WDK NuGet package has no `tracewpp`.** The upstream driver is compiled with WPP tracing replaced by a
  three-macro shim, so the build needs only the MSVC compiler.

## Status

- Working on the target PC: Dynamic Lighting drives D_LED1 on BIOS F68c.
- The installer and autostart handling pass CI on Windows. A full install on the target PC is the remaining
  check.
- Other zones (onboard LEDs, 12 V header) are unmapped on this board, because only D_LED1 is wired. Each zone
  can be identified with the `test-zone` tool and added to the configuration.
