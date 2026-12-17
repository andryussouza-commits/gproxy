@echo off
setlocal
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set OUT=%~1
if "%OUT%"=="" set OUT=GProxy.exe

if not exist "%CSC%" (
  echo Compilador csc.exe nao encontrado em %CSC%
  exit /b 1
)

"%CSC%" /nologo /optimize+ /platform:x64 /target:winexe ^
  /win32manifest:src\app.manifest ^
  /win32icon:src\favicon.ico ^
  /out:"%OUT%" ^
  /reference:System.dll ^
  /reference:System.Core.dll ^
  /reference:System.Drawing.dll ^
  /reference:System.Windows.Forms.dll ^
  /reference:System.Web.Extensions.dll ^
  /resource:src\nativo\WinDivert.dll,nativo.WinDivert.dll ^
  /resource:src\nativo\WinDivert64.sys,nativo.WinDivert64.sys ^
  src\Properties\AssemblyInfo.cs ^
  src\Program.cs ^
  src\MainForm.cs ^
  src\Interop\Kernel32.cs ^
  src\Interop\IpHelper.cs ^
  src\Interop\WinDivert.cs ^
  src\Modelos\Modelos.cs ^
  src\Motor\ClienteSocks5.cs ^
  src\Motor\CamadaSocket.cs ^
  src\Motor\CamadaRede.cs ^
  src\Motor\CamadaBloqueioUdpIpv6.cs ^
  src\Motor\RelaySocks5.cs ^
  src\Motor\MotorProxy.cs ^
  src\Servicos\NativoWinDivert.cs ^
  src\Servicos\InicializacaoWindows.cs ^
  src\Servicos\TextoProxy.cs ^
  src\Servicos\Telemetria.cs ^
  src\Servicos\Configuracao.cs ^
  src\Servicos\VigiaProcessos.cs ^
  src\Servicos\TesteProxy.cs ^
  src\Servicos\Controlador.cs

if %errorlevel% neq 0 (
  echo Falha na compilacao!
  exit /b %errorlevel%
)

echo Compilado com sucesso: %OUT%
for %%I in ("%OUT%") do echo Tamanho: %%~zI bytes
