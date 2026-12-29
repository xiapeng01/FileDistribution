@echo off
chcp 936 >nul
setlocal
title 生成控制台升级包

set "ROOT=D:\project2\FileDistribution"
if not exist "%ROOT%\src\FileDistribution.SlaveConsole\FileDistribution.SlaveConsole.csproj" set "ROOT=%~dp0"
cd /d "%ROOT%" || goto :fail

set "SRC=%ROOT%\src\FileDistribution.SlaveConsole\bin\Release\net10.0-windows"
set "DEST=%ROOT%\src\FileDistribution\bin\Release\net10.0-windows\Console"

echo ============================================
echo   生成控制台升级包
echo   项目目录：%ROOT%
echo ============================================
echo.

echo [1/3] 编译控制台从站（Release）...
dotnet build "%ROOT%\src\FileDistribution.SlaveConsole\FileDistribution.SlaveConsole.csproj" -c Release --nologo
if errorlevel 1 goto :fail

if not exist "%SRC%\FileDistribution.SlaveConsole.exe" (
    echo 错误：未找到编译产物 %SRC%\FileDistribution.SlaveConsole.exe
    goto :fail
)

echo.
echo [2/3] 镜像到 GUI 目录的 Console 子目录...
echo   源：%SRC%
echo   目标：%DEST%
robocopy "%SRC%" "%DEST%" /MIR /XF upgrade-resume.json settings.json /XD tmp /NFL /NDL /NP /R:1 /W:1
if errorlevel 8 goto :fail

echo.
echo [3/3] 校验版本与产出文件...
set "VER="
for /f "usebackq delims=" %%V in (`powershell -NoProfile -Command "(Get-Item '%DEST%\FileDistribution.SlaveConsole.exe').VersionInfo.FileVersion"`) do set "VER=%%V"
if not defined VER (
    echo 错误：无法读取 FileDistribution.SlaveConsole.exe 的版本号
    goto :fail
)
echo 控制台从站版本：%VER%
echo.
echo 产出文件清单：
dir /b "%DEST%"

echo.
echo 完成：可将 %DEST% 作为控制台从站升级包，主站以其中 exe 的 FileVersion 作为目标版本。
endlocal
pause
exit /b 0

:fail
echo.
echo 生成失败，请检查上面的错误信息。
endlocal
pause
exit /b 1
