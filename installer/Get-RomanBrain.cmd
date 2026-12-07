@echo off
rem Downloads Roman Brain (the offline language model, 2.4 GB) and puts it next to Roman. Keep this file next to Get-RomanBrain.ps1.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Get-RomanBrain.ps1" %*
echo.
pause
