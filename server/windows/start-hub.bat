@echo off
title M30 总控制台
setlocal

rem ============================================================
rem  M30 总控制台（内网版）
rem
rem  用法：
rem    1. station_hub.py 和本文件放在同一个文件夹
rem    2. 改下面 4 行（端口 / 令牌 / 账号 / 密码）
rem    3. 双击本文件
rem
rem  关闭这个窗口 = 停止控制台
rem ============================================================

set "HUB_PORT=8080"
set "HUB_TOKEN=lzJq06lbJrVT9MZQ8kv3GOAd"
set "HUB_USER=admin"
set "HUB_PASS=admin123"

rem ------------------------------------------------------------

set "HUB_DIR=%~dp0"
set "M30_HUB_PORT=%HUB_PORT%"
set "M30_HUB_DB=%HUB_DIR%stations.db"
set "M30_HUB_TOKEN=%HUB_TOKEN%"
set "M30_HUB_USER=%HUB_USER%"
set "M30_HUB_PASS=%HUB_PASS%"

if not exist "%HUB_DIR%station_hub.py" (
  echo [错误] 同目录下没找到 station_hub.py
  echo         请把 station_hub.py 和本文件放在一起。
  pause
  exit /b 1
)

where python >nul 2>nul
if errorlevel 1 (
  echo [错误] 没找到 Python。
  echo         装 Python 3 时务必勾选 "Add python.exe to PATH"。
  echo         下载地址: https://www.python.org/downloads/windows/
  pause
  exit /b 1
)

echo.
echo ============================================================
echo   M30 总控制台 启动中
echo ------------------------------------------------------------
echo   端口     : %HUB_PORT%
echo   数据文件 : %M30_HUB_DB%
echo   看板账号 : %HUB_USER%
echo.
echo   本机 IP 如下，挑一个跟测试机同网段的：
ipconfig | findstr /i "IPv4"
echo   （上面如果有多个，用 172.x / 192.168.x 那种真实网卡，
echo     127.0.0.1 和 169.254.x 不算）
echo.
echo   测试机里的「上报地址」填：http://上面那个IP:%HUB_PORT%
echo ------------------------------------------------------------
echo   关闭这个窗口 = 停止控制台
echo ============================================================
echo.

python "%HUB_DIR%station_hub.py"

echo.
echo [控制台已停止] 按任意键关闭窗口
pause >nul
