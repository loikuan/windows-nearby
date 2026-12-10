@echo off
rem Stop Windows Nearby Sharing (CDPSvc) to free TCP 5040 / UDP 5050 for the plugin.
net stop CDPSvc /y
sc config CDPSvc start= disabled
echo.
echo CDPSvc stopped and disabled.
echo Run restore-Cdpsvc.bat to bring it back.
echo.
pause
