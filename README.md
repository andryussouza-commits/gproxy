# GProxy — Proxy Transparente SOCKS5 por Executável (Windows x64)

Proxy transparente leve em **C# (.NET Framework 4 / WinForms)** baseado em **WinDivert 2.2.2** e **SOCKS5**, desenvolvido para redirecionar o tráfego de rede de programas específicos (`.exe`) e de todos os seus subprocessos sem exigir suporte nativo a proxy no programa alvo.

> Faz parte dos projetos distribuídos pelo **[Kammal Entertainment Hub](https://github.com/andryussouza-commits/kammal-entertainment)**.

## Principais recursos

- **Regras independentes por `.exe`:** atribua um mesmo proxy para todas as janelas de um executável, distribua em lista ou use proxies exclusivos por instância.
- **Proteção contra vazamento de IP (*fail-closed*):**
  - Intercepta TCP IPv4 na camada `SOCKET` e `NETWORK` do WinDivert antes mesmo do pacote sair pela placa de rede.
  - Bloqueia (`DROP`) tráfego externo **UDP**, **TCPv6** e **UDPv6** dos processos alvo.
  - Tráfego local/LAN passa direto sem sair para a internet.
  - Encerra automaticamente o processo caso o proxy falhe ou caia (opcional).
- **Detecção automática:** vincula clientes novos e já abertos (incluindo subprocessos e anti-cheats).
- **Binário único (~640 KB):** `WinDivert.dll` e `WinDivert64.sys` vão embutidos diretamente dentro do `GProxy.exe`.

## Como usar

1. Instale pelo **Kammal Entertainment Hub** ou baixe o `GProxy.exe` na aba **[Releases](https://github.com/andryussouza-commits/gproxy/releases)**.
2. Execute o `GProxy.exe` como **Administrador** (exigido pelo driver `WinDivert64.sys`).
3. Adicione o `.exe` desejado em **Regras por executável**, cole os proxies SOCKS5 (`host:porta:usuario:senha`) e salve.

## Documentação e compilação

- Arquitetura detalhada e fluxo interno: [`DOCUMENTACAO.md`](DOCUMENTACAO.md)
- Guia rápido: [`LEIA-ME.txt`](LEIA-ME.txt)
- Para compilar no Windows x64: execute `build.bat` (usa o `csc.exe` nativo do .NET Framework 4).
- Avisos de terceiros (WinDivert LGPL v3): [`NOTICE.md`](NOTICE.md) | Licença MIT: [`LICENSE`](LICENSE)
