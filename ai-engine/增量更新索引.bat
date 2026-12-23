@echo off
chcp 65001 >nul
cd /d "%~dp0"
set "SV_AI_CONFIG=%LOCALAPPDATA%\SounDrawde\ai\config.json"
if not exist "%SV_AI_CONFIG%" (
  echo 找不到聲淵的 AI 設定，請先開啟聲淵並啟動一次 AI 引擎。
  pause
  exit /b 1
)
echo [聲淵 AI] 掃描所有音效庫新增、修改與移除項目並增量更新索引...
".venv\Scripts\python.exe" -u -W ignore index.py --update --out "%LOCALAPPDATA%\SounDrawde\ai\index"
pause
