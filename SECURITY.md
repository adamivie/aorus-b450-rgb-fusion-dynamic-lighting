# Security policy

## Reporting a vulnerability

Please **don't open a public issue** for security problems. Use GitHub's private reporting instead: **Security →
Report a vulnerability** on this repository. You should get a reply within a week.

## What's in scope

- **The bridge service** (`AorusLampBridge.exe run`): it runs as SYSTEM and accesses the SMBus through PawnIO.
- **The control pipe** (`\\.\pipe\AorusLampBridge.Control`): local only, and limited to status, pause/resume and
  release behaviour. Any way to reach the SMBus or execute code through it is a vulnerability.
- **The driver installation**: the locally signed WinUHid package, the certificate it adds to LocalMachine Root and
  TrustedPublisher, and its receipts in `%ProgramData%\AorusLampBridge`.
- **The installer and uninstaller**, including the autostart changes they make and undo.

## Design notes

- The driver-signing private key is generated per build and deleted right after signing. The trusted certificate
  can't be used to sign anything else.
- The hardware layer can address only SMBus 0x68, with three fixed transactions. See [AGENTS.md](AGENTS.md).
- Secure Boot, memory integrity and driver signature enforcement are never changed.
