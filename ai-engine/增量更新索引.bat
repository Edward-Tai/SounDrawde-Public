@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo [音匣 AI] 掃描主音效庫新增、修改與移除項目並增量更新索引...
".venv\Scripts\python.exe" -u -W ignore index.py --update --out index_full
pause
