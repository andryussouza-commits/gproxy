@echo off
cd /d "%~dp0"
if not exist "GProxy_novo.exe" (
  echo GProxy_novo.exe nao encontrado.
  pause
  exit /b 1
)
tasklist /FI "IMAGENAME eq GProxy.exe" 2>nul | find /I "GProxy.exe" >nul
if %errorlevel%==0 (
  echo Feche o GProxy.exe antigo primeiro e depois execute este atualizar.bat novamente.
  pause
  exit /b 1
)
move /Y "GProxy_novo.exe" "GProxy.exe" >nul
if %errorlevel%==0 (
  echo GProxy.exe atualizado com sucesso!
) else (
  echo Nao foi possivel substituir GProxy.exe.
)
pause
