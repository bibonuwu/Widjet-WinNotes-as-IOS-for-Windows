@echo off
chcp 65001 >nul
rem Собирает установщик: dist\WinNotes-Setup.exe (внутри — свежесобранный WinNotes).
rem Версия берётся из <Version> в WinNotes.csproj.
cd /d "%~dp0"
dotnet publish Setup\WinNotesSetup.csproj -c Release -o dist -nologo
if errorlevel 1 (
  echo.
  echo Сборка не удалась.
  pause
  exit /b 1
)
echo.
echo Готово: dist\WinNotes-Setup.exe
pause
