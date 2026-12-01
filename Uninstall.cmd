@echo off
rem Removes AorusLampBridge and its driver (asks for administrator rights).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Remove.ps1"
