@echo off
rem Double-click to install or update CarrotCoop.
if not exist "%~dp0files\Install.ps1" (
  echo Please extract the whole zip first: right-click CarrotCoop.zip, choose "Extract All",
  echo then double-click this file in the extracted folder.
  pause
  exit /b 1
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0files\Install.ps1"
