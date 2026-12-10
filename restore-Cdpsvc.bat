@echo off
rem Restore Windows Nearby Sharing (CDPSvc) to automatic start.
sc config CDPSvc start= auto
net start CDPSvc
echo.
echo CDPSvc restored to automatic and started.
echo.
pause
