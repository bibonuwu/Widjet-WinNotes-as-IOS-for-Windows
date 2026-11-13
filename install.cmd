@echo off
chcp 65001 >nul
rem Собирает WinNotes и ставит для текущего пользователя (без прав администратора):
rem   %LOCALAPPDATA%\Programs\WinNotes\WinNotes.exe + ярлык в «Пуск», затем запускает.
rem Автозапуск с Windows включается сам при первом запуске (выключить — правый клик по иконке в трее).
rem Заметки лежат отдельно, в %LOCALAPPDATA%\WinNotes\notes — переустановка их не трогает.
rem Для отладки. Обычная установка — dist\WinNotes-Setup.exe (собирается build-installer.cmd).
cd /d "%~dp0"
set "DEST=%LOCALAPPDATA%\Programs\WinNotes"

dotnet publish WinNotes.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o publish -nologo
if errorlevel 1 goto fail

rem закрыть запущенную копию (она успеет сохранить заметку)
if exist "%DEST%\WinNotes.exe" (
  "%DEST%\WinNotes.exe" --exit
  ping -n 3 127.0.0.1 >nul
)

if not exist "%DEST%" mkdir "%DEST%"
copy /y "publish\WinNotes.exe" "%DEST%\WinNotes.exe" >nul
if errorlevel 1 goto fail

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$l=(New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('Programs')+'\WinNotes.lnk');" ^
  "$l.TargetPath='%DEST%\WinNotes.exe'; $l.WorkingDirectory='%DEST%'; $l.Description='WinNotes'; $l.Save()"

rem через проводник — программа не привязана к этому окну консоли
explorer.exe "%DEST%\WinNotes.exe"
echo.
echo Готово: WinNotes установлен в %DEST% и запущен.
exit /b 0

:fail
echo.
echo Не получилось собрать или скопировать WinNotes.
pause
exit /b 1
