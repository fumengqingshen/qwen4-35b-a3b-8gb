@echo off
rem Open the shell and auto-start the service using the saved profile.
start "" "%~dp0dist\Qwen4Shell.exe" --autostart
