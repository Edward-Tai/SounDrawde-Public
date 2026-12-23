@echo off
chcp 65001 >nul
cd /d "%~dp0"
set "SV_AI_CONFIG=%LOCALAPPDATA%\SounDrawde\ai\config.json"
if not exist "%SV_AI_CONFIG%" (
  echo 找不到聲淵的 AI 設定，請先開啟聲淵並啟動一次 AI 引擎。
  pause
  exit /b 1
)
echo [聲淵 AI] 開始補建全庫 CLAP2-Large 向量（支援斷點續跑，可隨時關閉下次接續）...
".venv\Scripts\python.exe" -u -W ignore index.py --backfill clap2 --out "%LOCALAPPDATA%\SounDrawde\ai\index"
pause
