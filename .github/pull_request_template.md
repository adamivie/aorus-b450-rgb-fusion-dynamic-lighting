## What and why

## Safety checklist (see AGENTS.md)
- [ ] No new SMBus addresses or transactions, and no bus scanning or probing
- [ ] Gates (board, variant, competitor, SMBus mutex) unchanged, or the change is justified below with evidence
- [ ] No code copied from OpenRGB or GIGABYTE software

## Testing
- [ ] `dotnet test tests/AorusLampBridge.Tests` passes
- [ ] CI green
- [ ] Tested on hardware (describe board/BIOS), or not applicable
