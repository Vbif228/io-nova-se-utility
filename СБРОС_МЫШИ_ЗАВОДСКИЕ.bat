@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo Выполняется полный заводской сброс мыши IO Nova SE...
C:\Windows\SysWOW64\WindowsPowerShell\v1.0\powershell.exe -ExecutionPolicy Bypass -File "%~dp0reset_mouse.ps1"
if errorlevel 1 (
    echo Не удалось сбросить настройки мыши. Проверьте подключение и повторите попытку.
    pause
    exit /b 1
)
echo.
echo Готово! Выключите мышь тумблером в OFF на 2 секунды и включите в ON.
pause
