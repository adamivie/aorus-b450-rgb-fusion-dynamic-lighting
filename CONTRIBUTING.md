# Contributing

Thanks for helping! This project writes to hardware on a motherboard's SMBus, so the bar for changes that touch
the hardware path is deliberately high. Everything else (docs, tray, installer, tests) is very welcome.

## Ways to help

- **Report a bug**: use the *Bug report* issue form. Please attach the output of `AorusLampBridge.exe status --json`
  (or the tray's *Copy status for a bug report*) and the newest log from `C:\ProgramData\AorusLampBridge\logs`.
- **Map a lighting zone**: only **D_LED1** (zone/division 7) is verified so far. If you have the B450 AORUS M and LEDs
  on another header or on the board, use the *Zone mapping* issue form. Run `test-zone` once per division and
  report which LEDs lit up.
- **Ask for another board**: use the *Board support* form and include the read-only `inventory` output (LED IDs,
  BIOS, RGB Fusion build). New boards need on-hardware evidence before any write path is enabled.
- **OpenRGB users on BIOS F60+**: see [docs/openrgb-1243.md](docs/openrgb-1243.md) for our findings and how to
  collect the data that helps OpenRGB fix the issue.

## Development

- Read [AGENTS.md](AGENTS.md) for the hard safety rules; they apply to humans too.
- [docs/DEVELOPING.md](docs/DEVELOPING.md) covers the layout, building, scripts and commands.
- `dotnet test tests/AorusLampBridge.Tests` must pass. CI (Windows) must be green.
- Keep changes focused. Explain *why* in the PR. For hardware-path changes, cite the evidence
  (log lines, `docs/PROTOCOL.md` entries).

## Clean-room policy

Don't paste code from OpenRGB (GPL-2.0) or from GIGABYTE software. Describe protocol facts in
`docs/PROTOCOL.md` with their source, then implement from that description. Contributions are licensed under the
project's [MIT license](LICENSE).
