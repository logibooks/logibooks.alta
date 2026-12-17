@echo off
setlocal DisableDelayedExpansion
for /f "tokens=2 delims=:" %%C in ('chcp') do set "PreviousCodePage=%%C"
chcp 65001 >nul
"%~dp0Logibooks.Alta.Adapter.exe" @AdapterArguments@ %*
set "Result=%ERRORLEVEL%"
chcp %PreviousCodePage% >nul
exit /b %Result%
