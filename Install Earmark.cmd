@echo off
rem Installs Earmark for your Windows account (no admin needed) and adds it to the Start menu.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1"
pause
