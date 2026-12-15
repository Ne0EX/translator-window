@echo off
cd /d "%~dp0"
if not exist "artifacts\app\Tsuzuki.exe" (
  echo Run this once in PowerShell: .\scripts\setup.ps1
  pause
  exit /b 1
)
start "" "artifacts\app\Tsuzuki.exe"
