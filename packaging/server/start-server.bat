@echo off
rem ---- Change these lines, then double-click this file ------------------------
rem The PostgreSQL database of the server.
set "ConnectionStrings__Neox=Host=localhost;Database=neox;Username=neox;Password=choose-a-password"
rem Where the server listens. 0.0.0.0 lets other devices in your network reach it.
set "ASPNETCORE_URLS=http://0.0.0.0:5080"
rem The password of the first user, "admin". It only counts on the first start.
rem Without this line the server makes one up and shows it once in this window.
rem set "Admin__Password=put-a-password-here"
rem ------------------------------------------------------------------------------

cd /d "%~dp0"
Neox.Server.exe
echo.
echo The server has stopped.
pause
