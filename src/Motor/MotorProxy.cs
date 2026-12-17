using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using GProxy.Interop;
using GProxy.Modelos;

namespace GProxy.Motor
{
    internal sealed class MotorProxy : IDisposable
    {
        private const long GracaFechamentoMs = 3000;
        private const long GracaSemSocketCloseMs = 300000;

        private readonly ConcurrentDictionary<uint, Instancia> _instancias = new ConcurrentDictionary<uint, Instancia>();
        private readonly ConcurrentDictionary<ushort, Conexao> _conexoes = new ConcurrentDictionary<ushort, Conexao>();

        private readonly RelaySocks5 _relay;
        private readonly CamadaSocket _camadaSocket;
        private readonly CamadaRede _camadaRede;
        private readonly CamadaBloqueioUdpIpv6 _camadaBloqueio;
        private readonly Action<string, string> _log;
        private readonly Timer _varredura;

        public event Action<uint, ProxyCfg, string> AoFalharProxy;
        public event Action<uint, ProxyCfg> AoUpstreamEncerrar;
        public event Action<ProxyCfg> AoConfirmarProxySaudavel;

        public Func<uint, bool> GarantirAlvo
        {
            set
            {
                _camadaSocket.GarantirAlvo = value;
                _camadaRede.GarantirAlvo = value;
                _camadaBloqueio.GarantirAlvo = value;
            }
        }

        public MotorProxy(Action<string, string> log)
        {
            _log = log;
            _relay = new RelaySocks5(_instancias, _conexoes, log);
            _relay.AoFalharProxy += delegate(uint pid, ProxyCfg px, string motivo)
            {
                Action<uint, ProxyCfg, string> cb = AoFalharProxy;
                if (cb != null) cb(pid, px, motivo);
            };
            _relay.AoUpstreamEncerrar += delegate(uint pid, ProxyCfg px)
            {
                Action<uint, ProxyCfg> cb = AoUpstreamEncerrar;
                if (cb != null) cb(pid, px);
            };
            _relay.AoConfirmarProxySaudavel += delegate(ProxyCfg px)
            {
                Action<ProxyCfg> cb = AoConfirmarProxySaudavel;
                if (cb != null) cb(px);
            };
            _relay.Iniciar();

            _camadaSocket = new CamadaSocket(_instancias, _conexoes, log);
            _camadaRede = new CamadaRede(_instancias, _conexoes, _camadaSocket, log, _relay.Porta);
            _camadaBloqueio = new CamadaBloqueioUdpIpv6(_instancias, _camadaSocket, log);

            _camadaSocket.AoResolverTcp = _camadaRede.AvisarConexaoRegistrada;
            _camadaSocket.AoResolverUdp = _camadaBloqueio.AvisarResolvido;
            _camadaSocket.AoResolverIpv6 = _camadaBloqueio.AvisarResolvido;
            _camadaSocket.Iniciar();

            _varredura = new Timer(delegate { Varrer(); }, null, 1500, 1500);
        }

        public ICollection<Instancia> Instancias { get { return _instancias.Values; } }
        public bool Contem(uint pid) { return _instancias.ContainsKey(pid); }
        public bool TentarObter(uint pid, out Instancia instancia) { return _instancias.TryGetValue(pid, out instancia); }

        public void LimparCachePidsIgnorados()
        {
            _camadaSocket.LimparCachePidsIgnorados();
        }

        public void RemoverPidIgnorado(uint pid)
        {
            _camadaSocket.RemoverPidIgnorado(pid);
        }

        public Instancia Lancar(string caminhoExe, string argumentos, string diretorio, string nomeExe, string nome, ProxyCfg proxy)
        {
            var startupInfo = new StartupInfo { cb = Marshal.SizeOf(typeof(StartupInfo)) };
            string linhaComando = string.IsNullOrEmpty(argumentos)
                ? "\"" + caminhoExe + "\""
                : "\"" + caminhoExe + "\" " + argumentos;

            ProcessInformation pi;
            if (!Kernel32.CreateProcess(null, linhaComando, IntPtr.Zero, IntPtr.Zero, false,
                    Kernel32.CREATE_SUSPENDED, IntPtr.Zero, diretorio, ref startupInfo, out pi))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcess falhou");
            }

            var instancia = Registrar((uint)pi.dwProcessId, (uint)pi.dwProcessId, nomeExe, nomeExe, nome, proxy, pi.hProcess, false, proxy == null);

            Kernel32.ResumeThread(pi.hThread);
            Kernel32.CloseHandle(pi.hThread);

            return instancia;
        }

        public Instancia Vincular(uint pid, uint pidRaiz, string nomeExe, string nomeExeRaiz, string nome, ProxyCfg proxy, bool jaEstavaAberto, bool bloquearTrafego = false)
        {
            IntPtr handle = Kernel32.OpenProcess(Kernel32.PROCESS_TERMINATE | Kernel32.SYNCHRONIZE, false, pid);
            var inst = Registrar(pid, pidRaiz, nomeExe, nomeExeRaiz, nome, proxy, handle, jaEstavaAberto, bloquearTrafego || proxy == null);
            if (jaEstavaAberto)
            {
                int encerradas = IpHelper.FecharConexoesTcp4Diretas(pid, FaixaIp.EhIpLocalOuReservado);
                if (encerradas > 0)
                {
                    _log("Aviso", string.Format("{0} (PID {1}): {2} conexão(ões) direta(s) pré-existente(s) encerrada(s) para impedir vazamento.", nome, pid, encerradas));
                }
            }
            return inst;
        }

        private Instancia Registrar(uint pid, uint pidRaiz, string nomeExe, string nomeExeRaiz, string nome, ProxyCfg proxy, IntPtr handle, bool jaEstavaAberto, bool bloquearTrafego)
        {
            var instancia = new Instancia
            {
                Pid = pid,
                PidRaiz = pidRaiz,
                NomeExe = nomeExe,
                NomeExeRaiz = nomeExeRaiz,
                Nome = nome,
                ProxyAtual = proxy,
                HandleProcesso = handle,
                FaixasPassthrough = FaixaIp.Locais,
                JaEstavaAberto = jaEstavaAberto,
                BloquearTrafego = bloquearTrafego
            };

            _instancias[pid] = instancia;
            _camadaSocket.RemoverPidIgnorado(pid);
            _camadaSocket.AtualizarFiltro();
            _log("Info", string.Format("{0} (PID {1}) -> {2}", nome, pid, bloquearTrafego || proxy == null ? "BLOQUEADO (sem proxy)" : ("proxy " + proxy.Chave)));
            return instancia;
        }

        public void BloquearInstancia(uint pid, bool cancelarAtivas = true)
        {
            Instancia instancia;
            if (_instancias.TryGetValue(pid, out instancia))
            {
                instancia.BloquearTrafego = true;
                if (cancelarAtivas)
                    instancia.CancelarConexoesAtivas();
            }
            if (cancelarAtivas)
            {
                foreach (var kv in _conexoes)
                {
                    if (kv.Value.Pid == pid)
                        kv.Value.Bloquear = true;
                }
            }
        }

        public bool DesbloquearInstancia(uint pid, ProxyCfg novoProxy = null)
        {
            Instancia instancia;
            if (!_instancias.TryGetValue(pid, out instancia) || !instancia.Viva)
                return false;

            if (novoProxy != null)
                instancia.ProxyAtual = novoProxy;

            if (instancia.ProxyAtual == null)
                return false;

            instancia.RenovarCts();
            instancia.UltimoErro = "";
            instancia.BloquearTrafego = false;
            return true;
        }

        public void Soltar(uint pid, bool matar)
        {
            Instancia instancia;
            if (!_instancias.TryRemove(pid, out instancia)) return;

            instancia.BloquearTrafego = true;
            instancia.Viva = false;
            instancia.CancelarConexoesAtivas();
            _camadaSocket.DesvincularPortasDoPid(pid);

            if (instancia.HandleProcesso != IntPtr.Zero)
            {
                if (matar)
                {
                    try { Kernel32.TerminateProcess(instancia.HandleProcesso, 1); } catch { }
                }
                Kernel32.CloseHandle(instancia.HandleProcesso);
            }
            instancia.DescartarCts();

            _camadaSocket.AtualizarFiltro();
            _log("Info", string.Format("{0} (PID {1}) {2}", instancia.Nome, pid, matar ? "fechado" : "saiu"));
        }

        private void Varrer()
        {
            long agora = Kernel32.TickMs();
            foreach (var kv in _conexoes)
            {
                string estado = kv.Value.Estado;
                if (estado != "fechada" && estado != "erro") continue;

                long idade = agora - kv.Value.Marca;
                if ((kv.Value.SocketFechado && idade > GracaFechamentoMs) || idade > GracaSemSocketCloseMs)
                {
                    Conexao removida;
                    _conexoes.TryRemove(kv.Key, out removida);
                }
            }
        }

        public void Dispose()
        {
            _varredura.Dispose();

            foreach (var instancia in _instancias.Values)
            {
                instancia.BloquearTrafego = true;
                instancia.Viva = false;
                instancia.CancelarConexoesAtivas();
                if (instancia.HandleProcesso != IntPtr.Zero)
                {
                    try { Kernel32.TerminateProcess(instancia.HandleProcesso, 1); } catch { }
                    Kernel32.CloseHandle(instancia.HandleProcesso);
                }
                instancia.DescartarCts();
            }
            _instancias.Clear();

            _relay.Parar();
            _camadaBloqueio.Parar();
            _camadaRede.Parar();
            _camadaSocket.Parar();
        }
    }
}
