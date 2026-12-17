using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using GProxy.Interop;
using GProxy.Modelos;

namespace GProxy.Motor
{
    internal sealed class CamadaSocket
    {
        private const int MaxPortasCache = 4096;

        private readonly ConcurrentDictionary<uint, Instancia> _instancias;
        private readonly ConcurrentDictionary<ushort, Conexao> _conexoes;
        private readonly Action<string, string> _log;
        private readonly object _trava = new object();

        // Portas confirmadas por tipo (evita reter pacotes de programas que não são alvo)
        private readonly ConcurrentDictionary<ushort, long> _portasTcpLiberadas = new ConcurrentDictionary<ushort, long>();
        private readonly ConcurrentDictionary<ushort, long> _portasUdpLiberadas = new ConcurrentDictionary<ushort, long>();
        private readonly ConcurrentDictionary<ushort, uint> _portasUdpBloqueadas = new ConcurrentDictionary<ushort, uint>();
        private readonly ConcurrentDictionary<ushort, long> _portasIpv6Liberadas = new ConcurrentDictionary<ushort, long>();
        private readonly ConcurrentDictionary<ushort, uint> _portasIpv6Bloqueadas = new ConcurrentDictionary<ushort, uint>();

        // PIDs já verificados como não-alvo (limpo quando processo morre ou regras mudam)
        private readonly ConcurrentDictionary<uint, byte> _pidsIgnorados = new ConcurrentDictionary<uint, byte>();

        private IntPtr _handle = IntPtr.Zero;
        private Thread _thread;
        private volatile bool _executando;

        public Action AoResolverTcp { get; set; }
        public Action AoResolverUdp { get; set; }
        public Action AoResolverIpv6 { get; set; }
        public Func<uint, bool> GarantirAlvo { get; set; }

        public CamadaSocket(ConcurrentDictionary<uint, Instancia> instancias, ConcurrentDictionary<ushort, Conexao> conexoes, Action<string, string> log)
        {
            _instancias = instancias;
            _conexoes = conexoes;
            _log = log;
        }

        public void Iniciar()
        {
            lock (_trava)
            {
                if (_thread != null) return;

                // Um único handle permanente evita perder eventos durante recriação de filtro por PID
                const string filtro = "event == CONNECT or event == BIND or event == CLOSE";
                IntPtr h = WinDivert.WinDivertOpen(filtro, CamadaWinDivert.Socket, 0, FlagWinDivert.Sniff | FlagWinDivert.RecvOnly);
                if (h == new IntPtr(-1))
                {
                    int erro = Marshal.GetLastWin32Error();
                    _log("Erro", "CamadaSocket: WinDivertOpen falhou, Win32Error=" + erro);
                    throw new Win32Exception(erro, "WinDivertOpen (SOCKET) falhou, Win32Error=" + erro);
                }

                _handle = h;
                _executando = true;
                _thread = new Thread(delegate() { Loop(h); })
                {
                    IsBackground = true,
                    Name = "CamadaSocket"
                };
                _thread.Start();
            }
        }

        public void AtualizarFiltro()
        {
            // Mantido por compatibilidade; o filtro agora é permanente para não haver janela cega.
        }

        public void LimparCachePidsIgnorados()
        {
            _pidsIgnorados.Clear();
            _portasTcpLiberadas.Clear();
            _portasUdpLiberadas.Clear();
            _portasIpv6Liberadas.Clear();
        }

        public void RemoverPidIgnorado(uint pid)
        {
            byte dummy;
            _pidsIgnorados.TryRemove(pid, out dummy);
        }

        public void DesvincularPortasDoPid(uint pid)
        {
            foreach (var kv in _conexoes)
            {
                if (kv.Value.Pid == pid)
                {
                    kv.Value.SocketFechado = true;
                    if (kv.Value.Estado != "fechada")
                    {
                        kv.Value.Estado = "fechada";
                        kv.Value.Marca = Kernel32.TickMs();
                    }
                }
            }
            foreach (var kv in _portasUdpBloqueadas)
            {
                uint p;
                if (kv.Value == pid) _portasUdpBloqueadas.TryRemove(kv.Key, out p);
            }
            foreach (var kv in _portasIpv6Bloqueadas)
            {
                uint p;
                if (kv.Value == pid) _portasIpv6Bloqueadas.TryRemove(kv.Key, out p);
            }
        }

        public bool PortaTcpLiberada(ushort porta)
        {
            return _portasTcpLiberadas.ContainsKey(porta);
        }

        public bool PortaUdpLiberada(ushort porta)
        {
            return _portasUdpLiberadas.ContainsKey(porta);
        }

        public bool PortaUdpBloqueada(ushort porta, out uint pid)
        {
            return _portasUdpBloqueadas.TryGetValue(porta, out pid);
        }

        public bool PortaIpv6Liberada(ushort porta)
        {
            return _portasIpv6Liberadas.ContainsKey(porta);
        }

        public bool PortaIpv6Bloqueada(ushort porta, out uint pid)
        {
            return _portasIpv6Bloqueadas.TryGetValue(porta, out pid);
        }

        public void MarcarTcpLiberada(ushort porta)
        {
            if (porta == 0) return;
            Conexao ex;
            if (_conexoes.TryGetValue(porta, out ex) && ex.Estado != "fechada") return;
            LimitarCache(_portasTcpLiberadas);
            _portasTcpLiberadas[porta] = Kernel32.TickMs();
            Avisar(AoResolverTcp);
        }

        public void MarcarUdpLiberada(ushort porta)
        {
            if (porta == 0) return;
            if (_portasUdpBloqueadas.ContainsKey(porta)) return;
            LimitarCache(_portasUdpLiberadas);
            _portasUdpLiberadas[porta] = Kernel32.TickMs();
            Avisar(AoResolverUdp);
        }

        public void MarcarUdpBloqueada(ushort porta, uint pid)
        {
            if (porta == 0) return;
            long dummy;
            _portasUdpLiberadas.TryRemove(porta, out dummy);
            _portasUdpBloqueadas[porta] = pid;
            Avisar(AoResolverUdp);
        }

        public void MarcarIpv6Liberada(ushort porta)
        {
            if (porta == 0) return;
            if (_portasIpv6Bloqueadas.ContainsKey(porta)) return;
            LimitarCache(_portasIpv6Liberadas);
            _portasIpv6Liberadas[porta] = Kernel32.TickMs();
            Avisar(AoResolverIpv6);
        }

        public void MarcarIpv6Bloqueada(ushort porta, uint pid)
        {
            if (porta == 0) return;
            long dummy;
            _portasIpv6Liberadas.TryRemove(porta, out dummy);
            _portasIpv6Bloqueadas[porta] = pid;
            Avisar(AoResolverIpv6);
        }

        public Conexao RegistrarConexaoTcpFallback(uint pid, ushort portaLocal, bool bloquear)
        {
            long dummy;
            _portasTcpLiberadas.TryRemove(portaLocal, out dummy);
            var c = new Conexao { Pid = pid, PortaLocal = portaLocal, Bloquear = bloquear };
            _conexoes[portaLocal] = c;
            Avisar(AoResolverTcp);
            return c;
        }

        private static void LimitarCache(ConcurrentDictionary<ushort, long> cache)
        {
            if (cache.Count > MaxPortasCache)
                cache.Clear();
        }

        private bool PidEhAlvo(uint pid, out Instancia instancia)
        {
            if (_instancias.TryGetValue(pid, out instancia))
                return true;

            if (pid == 0 || pid == 4 || _pidsIgnorados.ContainsKey(pid))
                return false;

            Func<uint, bool> cb = GarantirAlvo;
            if (cb == null)
                return false;

            if (cb(pid))
                return _instancias.TryGetValue(pid, out instancia);

            if (_pidsIgnorados.Count > 8192)
                _pidsIgnorados.Clear();
            _pidsIgnorados[pid] = 1;
            return false;
        }

        private void Loop(IntPtr handle)
        {
            byte[] endereco = new byte[WinDivertAddress.Tamanho];
            int ultimoErroLogado = 0;

            while (_executando)
            {
                uint tamanho;
                if (!WinDivert.WinDivertRecv(handle, null, 0, out tamanho, endereco))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (!_executando || err == 232) break;
                    if (err != ultimoErroLogado)
                    {
                        _log("Aviso", "CamadaSocket: WinDivertRecv falhou, Win32Error=" + err);
                        ultimoErroLogado = err;
                    }
                    continue;
                }
                ultimoErroLogado = 0;

                try
                {
                    uint pid = WinDivertAddress.ProcessId(endereco);
                    ushort portaLocal = WinDivertAddress.PortaLocal(endereco);
                    EventoWinDivert evento = WinDivertAddress.Evento(endereco);
                    byte protocolo = WinDivertAddress.Protocolo(endereco);
                    bool ipv6 = WinDivertAddress.IPv6(endereco);

                    if (evento == EventoWinDivert.SocketClose)
                    {
                        if (portaLocal == 0) continue;

                        if (ipv6)
                        {
                            long d6;
                            _portasIpv6Liberadas.TryRemove(portaLocal, out d6);
                            uint p6;
                            if (_portasIpv6Bloqueadas.TryGetValue(portaLocal, out p6) && p6 == pid)
                                _portasIpv6Bloqueadas.TryRemove(portaLocal, out p6);
                        }
                        else if (protocolo == 17)
                        {
                            long du;
                            _portasUdpLiberadas.TryRemove(portaLocal, out du);
                            uint pu;
                            if (_portasUdpBloqueadas.TryGetValue(portaLocal, out pu) && pu == pid)
                                _portasUdpBloqueadas.TryRemove(portaLocal, out pu);
                        }
                        else if (protocolo == 6)
                        {
                            long dt;
                            _portasTcpLiberadas.TryRemove(portaLocal, out dt);
                            Conexao fechada;
                            if (_conexoes.TryGetValue(portaLocal, out fechada) && fechada.Pid == pid)
                            {
                                fechada.SocketFechado = true;
                                if (fechada.Estado != "erro")
                                    fechada.Estado = "fechada";
                                fechada.Marca = Kernel32.TickMs();
                            }
                        }
                        continue;
                    }

                    if (portaLocal == 0) continue;
                    if (evento != EventoWinDivert.SocketConnect && evento != EventoWinDivert.SocketBind) continue;

                    Instancia instancia;
                    bool ehAlvo = PidEhAlvo(pid, out instancia);

                    if (ehAlvo)
                    {
                        bool bloquear = instancia == null || !instancia.Viva || instancia.BloquearTrafego || instancia.ProxyAtual == null;

                        if (ipv6)
                        {
                            MarcarIpv6Bloqueada(portaLocal, pid);
                        }
                        else if (protocolo == 17)
                        {
                            MarcarUdpBloqueada(portaLocal, pid);
                        }
                        else if (protocolo == 6 && evento == EventoWinDivert.SocketConnect)
                        {
                            long dt;
                            _portasTcpLiberadas.TryRemove(portaLocal, out dt);

                            Conexao existente;
                            if (_conexoes.TryGetValue(portaLocal, out existente) && existente.Pid == pid &&
                                !existente.SocketFechado &&
                                existente.Estado != "fechada" && existente.Estado != "erro" &&
                                Kernel32.TickMs() - existente.CriadaEm < 2000)
                            {
                                if (bloquear) existente.Bloquear = true;
                                Avisar(AoResolverTcp);
                                continue;
                            }

                            _conexoes[portaLocal] = new Conexao
                            {
                                Pid = pid,
                                PortaLocal = portaLocal,
                                Bloquear = bloquear
                            };
                            Avisar(AoResolverTcp);
                        }
                    }
                    else
                    {
                        if (ipv6)
                        {
                            MarcarIpv6Liberada(portaLocal);
                        }
                        else if (protocolo == 17)
                        {
                            MarcarUdpLiberada(portaLocal);
                        }
                        else if (protocolo == 6 && evento == EventoWinDivert.SocketConnect)
                        {
                            MarcarTcpLiberada(portaLocal);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _log("Erro", "CamadaSocket: exceção: " + ex.Message);
                }
            }
        }

        private static void Avisar(Action cb)
        {
            if (cb != null) cb();
        }

        public void Parar()
        {
            lock (_trava)
            {
                if (_thread == null) return;
                _executando = false;
                WinDivert.WinDivertShutdown(_handle, ComoWinDivertShutdown.Recv);
                _thread.Join();
                WinDivert.WinDivertClose(_handle);
                _thread = null;
                _handle = IntPtr.Zero;
            }
        }
    }
}
