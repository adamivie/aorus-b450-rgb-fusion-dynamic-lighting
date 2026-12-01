@echo off
rem Shows AorusLampBridge health (read-only).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Status.ps1" -Pause
