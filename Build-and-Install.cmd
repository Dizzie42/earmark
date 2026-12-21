@echo off
rem Your own builds: developer mode on (test remote, diagnostics, detailed log). Release packages: build.ps1 -Package
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" -Install -Dev
pause
