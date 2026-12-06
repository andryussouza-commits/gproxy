# GProxy — Documentação Técnica e Guia de Manutenção

## 1. O que o GProxy faz

O **GProxy** é um proxy transparente por executável (`.exe`) para Windows x64, baseado em **WinDivert 2.2.2** e **SOCKS5**.

Ele intercepta automaticamente o tráfego de rede dos programas configurados (e de todos os seus processos filhos, como anti-cheats, launchers e subprocessos) sem exigir que o programa alvo tenha suporte nativo a proxy, garantindo proteção contra vazamento de IP real (*fail-closed*):

- **TCP IPv4 para internet**: redirecionado de forma transparente para um relay local (`RelaySocks5`), que se conecta ao servidor **SOCKS5** configurado (com usuário/senha ou sem autenticação).
- **UDP externo e IPv6 externo (TCPv6 / UDPv6)**: **bloqueados (`DROP`)** para os processos selecionados e seus descendentes, evitando vazamento de IP real via UDP (DNS direto, QUIC/HTTP3, WebRTC/STUN, pacotes UDP) ou IPv6.
- **Tráfego local/LAN**: endereços privados, loopback e multicast (`0.0.0.0/8`, `127.0.0.0/8`, `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, `169.254.0.0/16`, `224.0.0.0/4`, `255.255.255.255/32`, `::1`, `fe80::/10`, `fc00::/7`, `ff00::/8`) passam direto sem sair para a internet.
- **Sem fallback para IP real**: se não houver proxy disponível, se o proxy falhar/cair ou se o processo estiver sendo encerrado, o tráfego externo do processo é bloqueado imediatamente antes mesmo de o processo terminar de fechar.

---

## 2. Estrutura de arquivos da pasta

Todos os arquivos-fonte originais e scripts de compilação/atualização ficam nesta mesma pasta (`C:\Users\User\Documents\g proxy`):

### Raiz
- `build.bat` — Compila todo o código-fonte em `src\` usando o compilador nativo do .NET Framework (`csc.exe` x64) e embute os binários nativos do WinDivert como recursos dentro do `.exe`.
- `atualizar.bat` — Substitui `GProxy.exe` por `GProxy_novo.exe` quando `GProxy.exe` não estiver em execução.
- `GProxy.exe` — Executável principal atual.
- `GProxy_novo.exe` — Executável recém-compilado (pronto para substituir o `GProxy.exe` via `atualizar.bat`).
- `GProxy.json` — Arquivo de configuração persistido (regras por `.exe`, proxies SOCKS5 e opções globais).
- `GProxy.log` — Log rotativo de eventos (limite de 2 MB, gera `.antigo` ao girar).
- `LEIA-ME.txt`, `NOTICE.md`, `LICENSE` — Guia rápido, avisos de terceiros (WinDivert) e licença MIT.
- `DOCUMENTACAO.md` — Esta documentação técnica.

### Código-fonte (`src\`)
- `src\Program.cs` — Ponto de entrada (`Main`), garantia de instância única (`Mutex` `Global\GProxy-unico`), preparação do WinDivert, sincronização opcional de inicialização com o Windows e inicialização do motor/UI.
- `src\MainForm.cs` — Interface gráfica WinForms (regras por `.exe`, lista de proxies, modo de atribuição, clientes ativos, botão de teste, log em tempo real e bandeja do sistema).
- `src\app.manifest` — Manifesto do executável exigindo elevação de Administrador (`requireAdministrator`) e suporte a DPI.
- `src\favicon.ico` — Ícone embutido no `.exe`.

#### `src\Interop\` (Chamadas nativas Windows / WinDivert)
- `src\Interop\WinDivert.cs` — P/Invoke para `WinDivert.dll` e leitura de metadados de `WINDIVERT_ADDRESS` (`Camada`, `Evento`, `IPv6`, `ProcessId`, `PortaLocal`, `Protocolo`).
- `src\Interop\Kernel32.cs` — P/Invoke para processos (`CreateProcess`, `OpenProcess`, `TerminateProcess`, `CreateToolhelp32Snapshot`, `QueryFullProcessImageNameW`, `GetProcessTimes`, `NtQueryInformationProcess`) e helper rápido `TentarObterInfoRapida`.
- `src\Interop\IpHelper.cs` — P/Invoke de `iphlpapi.dll` (`GetExtendedTcpTable`, `GetExtendedUdpTable`, `SetTcpEntry`) para identificar donos de portas IPv4/IPv6 e derrubar conexões TCP diretas pré-existentes (`MIB_TCP_STATE_DELETE_TCB`).

#### `src\Modelos\`
- `src\Modelos\Modelos.cs` — Classes/estruturas centrais:
  - `ProxyCfg` (host, porta, usuário, senha, chave).
  - `FaixaIp` (verificação de faixas locais/reservadas IPv4 e `EhIpv6Local`, tratando `::ffff:0:0/96` corretamente conforme o IPv4 embutido).
  - `Conexao` (estado da conexão TCP redirecionada, `IpLocal`, `IpDestino`, `PortaDestino`, `Passthrough`, `Bloquear`).
  - `Instancia` (processo ou subprocesso rastreado, proxy atribuído, flag `BloquearTrafego`).

#### `src\Motor\` (Motor de interceptação e proxy)
- `src\Motor\MotorProxy.cs` — Orquestra `RelaySocks5`, `CamadaSocket`, `CamadaRede` e `CamadaBloqueioUdpIpv6`, gerencia `Instancia` e `Conexao`, derruba conexões diretas prévias ao vincular processos já abertos e limpa conexões fechadas.
- `src\Motor\CamadaSocket.cs` — Abre **um único handle permanente** na camada `SOCKET` do WinDivert (`event == CONNECT or event == BIND or event == CLOSE`). Classifica portas TCP, UDP e IPv6 em tempo real para distinguir imediatamente processos alvo de outros processos do Windows, sem janela cega de recriação de filtro.
- `src\Motor\CamadaRede.cs` — Intercepta pacotes `ip and tcp and outbound` na camada `NETWORK` do WinDivert:
  - Reescreve o destino de pacotes TCPv4 de processos alvo para `IpLocal:_portaRelay` (NAT local) e restaura `IpDestino:PortaDestino` nas respostas do `RelaySocks5`.
  - Retém pacotes `SYN` ainda não classificados (inclusive quando `_instancias` está vazio) por até `80 ms` (`RetencaoMaxMs`), resolvendo via `CamadaSocket` ou fallback `IpHelper.TentarObterPidTcp4` — descartando (`DROP`) caso não seja possível confirmar o dono.
  - Bloqueia (`DROP`) qualquer conexão marcada com `Bloquear` ou conexões diretas pré-existentes de processos alvo.
- `src\Motor\CamadaBloqueioUdpIpv6.cs` — Intercepta `(udp or (ipv6 and tcp)) and outbound and not loopback` e descarta (`DROP`) todo tráfego UDPv4, TCPv6 e UDPv6 não-local originado pelos processos alvo e seus descendentes.
- `src\Motor\RelaySocks5.cs` — Servidor TCP local (porta base `34567`, até `34666`) que aceita as conexões redirecionadas pela `CamadaRede`, abre conexão ao proxy SOCKS5 configurado com Keep-Alive (`5s` / `1s`) e bombeia dados bidirecionalmente.
- `src\Motor\ClienteSocks5.cs` — Implementação do handshake SOCKS5 (`0x00` sem auth e `0x02` usuário/senha) e comando `CONNECT` IPv4 (`ATYP = 0x01`).

#### `src\Servicos\`
- `src\Servicos\Controlador.cs` — Cérebro das regras: mantém `_regrasPorExe`, vincula processos novos e já abertos, resolve instantaneamente processos recém-nascidos via `GarantirAlvo(pid)` (subindo a árvore pai->filho com checagem de tempo de criação contra reuso de PID), escolhe proxies conforme o modo (`DistribuirRepetindo`, `MesmoPorExe`, `Exclusivo`), monitora saúde dos proxies em segundo plano e encerra/bloqueia árvores de processos se o proxy falhar.
- `src\Servicos\VigiaProcessos.cs` — Monitor de criação/término de processos (polling a cada `250 ms` via `CreateToolhelp32Snapshot`) usado para limpar caches quando processos morrem e capturar árvores completas.
- `src\Servicos\TesteProxy.cs` — Testa handshake SOCKS5 (`TestarHandshakeAsync`) e descoberta de IP de saída via `api.ipify.org` (`DescobrirIpSaidaAsync`).
- `src\Servicos\Configuracao.cs` — Leitura, migração de formato legado e gravação atômica de `GProxy.json`.
- `src\Servicos\TextoProxy.cs` — Parser de strings de proxy (`host:porta`, `host:porta:usuario:senha`, `socks5://usuario:senha@host:porta`).
- `src\Servicos\Telemetria.cs` — Gravação e rotação do `GProxy.log`.
- `src\Servicos\NativoWinDivert.cs` — Extrai `WinDivert.dll` e `WinDivert64.sys` embutidos para `%ProgramData%\GProxy\WinDivert-2.2.2` (validando SHA-256) e carrega a DLL.
- `src\Servicos\InicializacaoWindows.cs` — Cria/remove tarefa agendada `GProxy` (`schtasks.exe /Create /XML`, `LogonTrigger`, `HighestAvailable`, `ExecutionTimeLimit=PT0S` sem limite de 72h e sem parada por bateria) para iniciar minimizado 24h/dia com privilégios elevados.

#### `src\nativo\`
- `src\nativo\WinDivert.dll` e `src\nativo\WinDivert64.sys` — Binários nativos do WinDivert 2.2.2 embutidos no `.exe` em tempo de compilação.

---

## 3. Como funciona por dentro (fluxo passo a passo)

1. **Inicialização (`Program.cs`)**
   - `NativoWinDivert.Preparar()` extrai e carrega `WinDivert.dll` / `WinDivert64.sys`.
   - `MotorProxy` inicia nesta ordem: `RelaySocks5` (escuta em `0.0.0.0:34567+`), `CamadaRede`, `CamadaBloqueioUdpIpv6` e `CamadaSocket` (filtro permanente de `CONNECT`/`BIND`/`CLOSE`).
   - `Controlador` carrega `GProxy.json`, registra `GarantirAlvo` no motor, vincula clientes já abertos (derrubando conexões TCPv4 diretas prévias via `SetTcpEntry`) e inicia `VigiaProcessos` + monitor de saúde.

2. **Quando um programa selecionado abre (ou cria um subprocesso)**
   - Assim que o processo tenta abrir seu primeiro socket (`connect` ou `bind`), o kernel dispara o evento na `CamadaSocket` **antes** de o pacote sair pela placa de rede.
   - Se o `pid` ainda não estiver em `_instancias` nem em `_pidsIgnorados`, `CamadaSocket` chama `Controlador.GarantirAlvo(pid)`:
     - Sobe até 8 níveis na árvore de processos pai via `Kernel32.TentarObterInfoRapida`.
     - Se o processo ou algum ancestral corresponder a uma regra em `GProxy.json`, vincula toda a cadeia ao proxy selecionado (ou marca `BloquearTrafego = true` se não houver proxy disponível).
   - Se for um programa **não-alvo** (ex.: navegador fora das regras, sistema, Discord), a porta é marcada como liberada (`_portasTcpLiberadas` / `_portasUdpLiberadas` / `_portasIpv6Liberadas`) e o `pid` vai para `_pidsIgnorados`, passando sem retenção.

3. **Caminho de uma conexão TCP IPv4 de programa alvo**
   - `CamadaSocket` registra `Conexao` em `_conexoes[portaLocal]`.
   - `CamadaRede` captura o pacote `SYN` de saída (`ipDst != ipSrc`, fora de `FaixaIp.Locais`), salva `IpLocal`, `IpDestino` e `PortaDestino` na `Conexao` e reescreve o destino do pacote para `IpLocal:_portaRelay`, recalculando checksums via `WinDivertHelperCalcChecksums`.
   - O `RelaySocks5` aceita a conexão na porta local, conecta ao proxy SOCKS5 e envia `CONNECT IpDestino:PortaDestino`.
   - Os pacotes de resposta do `RelaySocks5` (`SrcPort == _portaRelay && ipSrc == ipDst`) são capturados pela `CamadaRede`, que reescreve a origem de volta para `IpDestino:PortaDestino` antes de entregá-los ao programa alvo.

4. **Proteção contra UDP, IPv6 e quedas**
   - Qualquer pacote UDPv4, TCPv6 ou UDPv6 não-local de um processo alvo (ou cuja origem não pôde ser confirmada como não-alvo) é **descartado (`DROP`)** pela `CamadaBloqueioUdpIpv6`.
   - Se o proxy cair no handshake inicial, durante uma conexão (`AoFalharProxy` / `AoUpstreamEncerrar`) ou no monitor periódico (`IntervaloSaudeSeg`), o `Controlador` ativa `BloquearTrafego = true` imediatamente e encerra a árvore do processo (`TerminateProcess` + `taskkill /F /T`) se `FecharSeFalharOuCair` estiver ativo.

---

## 4. Como compilar e atualizar no futuro

### Pré-requisitos
- Windows x64 com .NET Framework 4.x (`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` já vem instalado no Windows).
- Executar o GProxy como **Administrador** para carregar o driver `WinDivert64.sys`.

### Passo a passo para modificar e recompilar
1. Edite os arquivos `.cs` desejados dentro de `C:\Users\User\Documents\g proxy\src\`.
   - Se criar novos arquivos `.cs`, adicione o caminho deles na lista do arquivo `build.bat`.
2. Abra o Prompt de Comando (ou PowerShell) na pasta `C:\Users\User\Documents\g proxy` e compile:
   - Se o `GProxy.exe` estiver fechado:
     ```bat
     build.bat
     ```
     (Gera diretamente `GProxy.exe`.)
   - Se o `GProxy.exe` estiver aberto:
     ```bat
     build.bat GProxy_novo.exe
     ```
     Depois feche o `GProxy.exe` atual (bandeja > **Sair**) e execute `atualizar.bat` para substituir `GProxy.exe` por `GProxy_novo.exe`.

### Onde alterar configurações principais no código
- **Tempo máximo de retenção de pacotes pendentes**: `RetencaoMaxMs` em `src\Motor\CamadaRede.cs` (`80 ms`) e `src\Motor\CamadaBloqueioUdpIpv6.cs` (`45 ms`).
- **Porta inicial do relay local**: `PortaBase` em `src\Motor\RelaySocks5.cs` (`34567`).
- **Timeouts e Keep-Alive do SOCKS5**: `TimeoutConexaoProxyMs` (`10000 ms`) e `ConfigurarKeepAlive` (`5000 ms`, `1000 ms`) em `src\Motor\RelaySocks5.cs`.
- **Faixas locais liberadas (passthrough)**: `CriarLocais()` e `EhIpv6Local()` em `src\Modelos\Modelos.cs`.
- **Cooldown de proxy caído / intervalo de saúde**: `CooldownProxyCaidoMs` em `src\Servicos\Controlador.cs` (`30000 ms`) e `IntervaloSaudeSeg` em `GProxy.json` (`8 s` por padrão, mínimo `3 s`).
