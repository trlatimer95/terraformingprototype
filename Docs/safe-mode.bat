@echo off
rem Opens the game with the lowest graphics, in a window, using the older DirectX 11.
start "" "%~dp0Terraform.exe" -menu -safe -force-d3d11 -screen-fullscreen 0 -screen-width 1280 -screen-height 720
