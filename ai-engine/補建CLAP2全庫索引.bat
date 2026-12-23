@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo [聲淵 AI] 開始補建全庫 CLAP2-Large 向量（支援斷點續跑，可隨時關閉下次接續）...
".venv\Scripts\python.exe" -u -W ignore index.py --backfill clap2 --out index_full
pause
