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
    internal sealed class CamadaRede
    {
        private const int TamanhoMaximoPacote = 40 + 0xFFFF;
        private const long RetencaoMaxMs = 80;

        private sealed class Retido
        {
            public byte[] Pacote;
            public uint Tamanho;
            public byte[] Endereco;
            public uint IpOrigem;
            public uint IpDestino;
            public ushort PortaLocal;
            public ushort PortaDestino;
            public long Prazo;
        }

        private readonly IntPtr _handle;
        private readonly Thread _thread;
        private readonly ConcurrentDictionary<uint, Instancia> _instancias;
        private readonly ConcurrentDictionary<ushort, Conexao> _conexoes;
        private readonly CamadaSocket _camadaSocket;
        private readonly Action<string, string> _log;
        private readonly ushort _portaRelay;
        private volatile bool _executando;

        private readonly ConcurrentQueue<Retido> _retidos = new ConcurrentQueue<Retido>();
        private readonly AutoResetEvent _sinalRetidos = new AutoResetEvent(false);
        private readonly Thread _threadRetidos;

        public Func<uint, bool> GarantirAlvo { get; set; }

        public CamadaRede(
            ConcurrentDictionary<uint, Instancia> instancias,
            ConcurrentDictionary<ushort, Conexao> conexoes,
            CamadaSocket camadaSocket,
            Action<string, string> log,
            ushort portaRelay)
        {
            _instancias = instancias;
            _conexoes = conexoes;
            _camadaSocket = camadaSocket;
            _log = log;
            _portaRelay = portaRelay;

            // Sem IP local fixo: funciona em qualquer interface e mesmo se o IP/VPN da máquina mudar
            string filtro =
                "ip and tcp and outbound and " +
                "(!loopback or tcp.SrcPort == " + _portaRelay + ")";

            _handle = WinDivert.WinDivertOpen(filtro, CamadaWinDivert.Rede, 0, 0);
            if (_handle == new IntPtr(-1))
            {
                int erro = Marshal.GetLastWin32Error();
                _log("Erro", "CamadaRede: WinDivertOpen falhou, Win32Error=" + erro);
                throw new Win32Exception(erro, "WinDivertOpen (NETWORK) falhou, Win32Error=" + erro);
            }
            _log("Info", "CamadaRede ativa (proteção anti-vazamento TCPv4, porta relay=" + _portaRelay + ")");

            _executando = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "CamadaRede" };
            _thread.Start();
            _threadRetidos = new Thread(LoopRetidos) { IsBackground = true, Name = "CamadaRede-SYN" };
            _threadRetidos.Start();
        }

        public void AvisarConexaoRegistrada()
        {
            _sinalRetidos.Set();
        }

        private static uint LerIp(byte[] pacote, int offset)
        {
            return (uint)((pacote[offset] << 24) | (pacote[offset + 1] << 16) | (pacote[offset + 2] << 8) | pacote[offset + 3]);
        }

        private static ushort LerPorta(byte[] pacote, int offset)
        {
            return (ushort)((pacote[offset] << 8) | pacote[offset + 1]);
        }

        private static void EscreverIp(byte[] pacote, int offset, uint ip)
        {
            pacote[offset] = (byte)(ip >> 24);
            pacote[offset + 1] = (byte)(ip >> 16);
            pacote[offset + 2] = (byte)(ip >> 8);
            pacote[offset + 3] = (byte)ip;
        }

        private static void EscreverPorta(byte[] pacote, int offset, ushort porta)
        {
            pacote[offset] = (byte)(porta >> 8);
            pacote[offset + 1] = (byte)porta;
        }

        private void LoopRetidos()
        {
            var pendentes = new List<Retido>();
            while (_executando || !_retidos.IsEmpty || pendentes.Count > 0)
            {
                _sinalRetidos.WaitOne(pendentes.Count > 0 ? 2 : Timeout.Infinite);
                Retido novo;
                while (_retidos.TryDequeue(out novo)) pendentes.Add(novo);

                long agora = Kernel32.TickMs();
                for (int i = pendentes.Count - 1; i >= 0; i--)
                {
                    Retido r = pendentes[i];
                    Conexao conexao;
                    bool temConexao = _conexoes.TryGetValue(r.PortaLocal, out conexao) && conexao.Estado != "fechada";
                    bool liberada = !temConexao && _camadaSocket.PortaTcpLiberada(r.PortaLocal);

                    if (!temConexao && !liberada && agora < r.Prazo && _executando)
                        continue;

                    pendentes.RemoveAt(i);
                    if (!_executando) continue;

                    bool deveEnviar = false;
                    bool reescrito = false;

                    if (!temConexao && !liberada)
                    {
                        // Timeout: consulta tabela TCP do kernel por PID (nunca libera cegamente para o IP real)
                        uint pidDono;
                        if (IpHelper.TentarObterPidTcp4(r.IpOrigem, r.PortaLocal, r.IpDestino, r.PortaDestino, out pidDono))
                        {
                            Func<uint, bool> cb = GarantirAlvo;
                            if (cb != null && cb(pidDono))
                            {
                                Instancia inst;
                                bool blq = !_instancias.TryGetValue(pidDono, out inst) || !inst.Viva || inst.BloquearTrafego || inst.ProxyAtual == null;
                                conexao = _camadaSocket.RegistrarConexaoTcpFallback(pidDono, r.PortaLocal, blq);
                                temConexao = true;
                            }
                            else
                            {
                                _camadaSocket.MarcarTcpLiberada(r.PortaLocal);
                                liberada = true;
                            }
                        }
                        else
                        {
                            // Não foi possível confirmar o dono do socket: descarta para impedir vazamento
                            continue;
                        }
                    }

                    if (liberada)
                    {
                        deveEnviar = true;
                    }
                    else if (temConexao)
                    {
                        Instancia inst;
                        if (conexao.Bloquear || !_instancias.TryGetValue(conexao.Pid, out inst) || !inst.Viva || inst.ProxyAtual == null)
                        {
                            conexao.Bloquear = true;
                            continue; // DROP
                        }

                        if (conexao.IpDestino == 0)
                        {
                            conexao.IpLocal = r.IpOrigem;
                            conexao.PortaDestino = r.PortaDestino;
                            conexao.Passthrough = EhPassthrough(conexao.Pid, r.IpDestino, r.PortaDestino);
                            conexao.IpDestino = r.IpDestino;
                        }

                        if (inst.BloquearTrafego && (conexao.Estado != "ativa" || conexao.Passthrough))
                        {
                            continue; // DROP temporário enquanto proxy offline (não fixa Bloquear na conexão nova)
                        }

                        deveEnviar = true;
                        if (!conexao.Passthrough)
                        {
                            int ihl = (r.Pacote[0] & 0x0F) * 4;
                            EscreverIp(r.Pacote, 16, conexao.IpLocal);
                            EscreverPorta(r.Pacote, ihl + 2, _portaRelay);
                            reescrito = true;
                        }
                    }

                    if (!deveEnviar) continue;

                    try
                    {
                        if (reescrito)
                            WinDivert.WinDivertHelperCalcChecksums(r.Pacote, r.Tamanho, r.Endereco, 0);
                        uint enviado;
                        WinDivert.WinDivertSend(_handle, r.Pacote, r.Tamanho, out enviado, r.Endereco);
                    }
                    catch (Exception ex)
                    {
                        _log("Erro", "CamadaRede SYN retido: " + ex.Message);
                    }
                }
            }
        }

        private void Loop()
        {
            byte[] pacote = new byte[TamanhoMaximoPacote];
            byte[] endereco = new byte[WinDivertAddress.Tamanho];
            int ultimoErroRecv = 0;
            int ultimoErroSend = 0;

            while (_executando)
            {
                uint tamanho;
                if (!WinDivert.WinDivertRecv(_handle, pacote, (uint)pacote.Length, out tamanho, endereco))
                {
                    if (!_executando) break;
                    int erro = Marshal.GetLastWin32Error();
                    if (erro != ultimoErroRecv)
                    {
                        _log("Aviso", "CamadaRede: WinDivertRecv Win32Error=" + erro);
                        ultimoErroRecv = erro;
                    }
                    continue;
                }
                ultimoErroRecv = 0;

                int ihl = (pacote[0] & 0x0F) * 4;
                if (tamanho < ihl + 20) continue;

                uint ipSrc = LerIp(pacote, 12);
                uint ipDst = LerIp(pacote, 16);
                ushort portaSrc = LerPorta(pacote, ihl);
                ushort portaDst = LerPorta(pacote, ihl + 2);
                byte flags = pacote[ihl + 13];
                bool ehSynPuro = (flags & 0x02) != 0 && (flags & 0x10) == 0;

                // 1. Resposta do RelaySocks5 voltando para o aplicativo alvo
                if (portaSrc == _portaRelay && ipSrc == ipDst)
                {
                    Conexao conexao;
                    if (_conexoes.TryGetValue(portaDst, out conexao))
                    {
                        if (conexao.Bloquear || conexao.IpDestino == 0 || conexao.Passthrough)
                            continue;

                        EscreverIp(pacote, 12, conexao.IpDestino);
                        EscreverPorta(pacote, ihl, conexao.PortaDestino);
                        try
                        {
                            WinDivert.WinDivertHelperCalcChecksums(pacote, tamanho, endereco, 0);
                            uint enviadoRelay;
                            WinDivert.WinDivertSend(_handle, pacote, tamanho, out enviadoRelay, endereco);
                        }
                        catch (Exception ex)
                        {
                            _log("Erro", "CamadaRede: exceção resposta relay: " + ex.Message);
                        }
                    }
                    continue;
                }

                // 2. Destinos locais/reservados nunca revelam IP público na internet
                if (FaixaIp.EhIpLocalOuReservado(ipDst))
                {
                    EnviarDireto(pacote, tamanho, endereco, ref ultimoErroSend);
                    continue;
                }

                // 3. Conexão já registrada para um processo alvo
                Conexao conn;
                if (_conexoes.TryGetValue(portaSrc, out conn))
                {
                    if ((conn.Estado == "fechada" || conn.Estado == "erro") && ehSynPuro)
                    {
                        // Porta foi reutilizada antes da limpeza da entrada fechada/erro
                        Conexao removida;
                        _conexoes.TryRemove(portaSrc, out removida);
                    }
                    else
                    {
                        Instancia inst;
                        if (conn.Bloquear || !_instancias.TryGetValue(conn.Pid, out inst) || !inst.Viva || inst.ProxyAtual == null)
                        {
                            conn.Bloquear = true;
                            continue; // DROP: não deixa vazar quando processo fecha ou perde proxy
                        }

                        if (conn.IpDestino == 0)
                        {
                            conn.IpLocal = ipSrc;
                            conn.PortaDestino = portaDst;
                            conn.Passthrough = EhPassthrough(conn.Pid, ipDst, portaDst);
                            conn.IpDestino = ipDst;
                        }

                        // Se o proxy está temporariamente pausado, bloqueia conexões novas/passthrough,
                        // mas preserva túneis já estabelecidos no proxy para não derrubar sessões ativas por oscilação.
                        if (inst.BloquearTrafego && (conn.Estado != "ativa" || conn.Passthrough))
                        {
                            continue;
                        }

                        if (!conn.Passthrough)
                        {
                            EscreverIp(pacote, 16, conn.IpLocal);
                            EscreverPorta(pacote, ihl + 2, _portaRelay);
                            try
                            {
                                WinDivert.WinDivertHelperCalcChecksums(pacote, tamanho, endereco, 0);
                            }
                            catch (Exception ex)
                            {
                                _log("Erro", "CamadaRede: exceção checksum: " + ex.Message);
                                continue;
                            }
                        }

                        EnviarDireto(pacote, tamanho, endereco, ref ultimoErroSend);
                        continue;
                    }
                }

                // 4. Porta já confirmada como de processo não-alvo
                if (_camadaSocket.PortaTcpLiberada(portaSrc))
                {
                    EnviarDireto(pacote, tamanho, endereco, ref ultimoErroSend);
                    continue;
                }

                // 5. Novo SYN ainda não resolvido pelo CamadaSocket: retém (até quando _instancias está vazia!)
                if (ehSynPuro && GarantirAlvo != null)
                {
                    byte[] copiaPacote = new byte[tamanho];
                    Buffer.BlockCopy(pacote, 0, copiaPacote, 0, (int)tamanho);
                    byte[] copiaEnd = new byte[endereco.Length];
                    Buffer.BlockCopy(endereco, 0, copiaEnd, 0, endereco.Length);

                    _retidos.Enqueue(new Retido
                    {
                        Pacote = copiaPacote,
                        Tamanho = tamanho,
                        Endereco = copiaEnd,
                        IpOrigem = ipSrc,
                        IpDestino = ipDst,
                        PortaLocal = portaSrc,
                        PortaDestino = portaDst,
                        Prazo = Kernel32.TickMs() + RetencaoMaxMs
                    });
                    _sinalRetidos.Set();
                    continue;
                }

                // 6. Pacote não-SYN de conexão pré-existente desconhecida (ex.: cliente já estava aberto antes do GProxy)
                if (!_instancias.IsEmpty && GarantirAlvo != null)
                {
                    // Permite RST solto de encerramento sem dados
                    if ((flags & 0x04) != 0)
                    {
                        EnviarDireto(pacote, tamanho, endereco, ref ultimoErroSend);
                        continue;
                    }

                    uint pidDono;
                    if (IpHelper.TentarObterPidTcp4(ipSrc, portaSrc, ipDst, portaDst, out pidDono))
                    {
                        if (GarantirAlvo(pidDono))
                        {
                            // Bloqueia e derruba conexão direta pré-existente do programa alvo
                            _camadaSocket.RegistrarConexaoTcpFallback(pidDono, portaSrc, true);
                            continue;
                        }
                        _camadaSocket.MarcarTcpLiberada(portaSrc);
                        EnviarDireto(pacote, tamanho, endereco, ref ultimoErroSend);
                        continue;
                    }
                    // Se não foi possível identificar o dono enquanto há clientes alvo, não arrisca vazar
                    continue;
                }

                EnviarDireto(pacote, tamanho, endereco, ref ultimoErroSend);
            }
        }

        private void EnviarDireto(byte[] pacote, uint tamanho, byte[] endereco, ref int ultimoErroSend)
        {
            uint enviado;
            if (!WinDivert.WinDivertSend(_handle, pacote, tamanho, out enviado, endereco))
            {
                int erro = Marshal.GetLastWin32Error();
                if (erro != ultimoErroSend)
                {
                    _log("Erro", "CamadaRede: WinDivertSend Win32Error=" + erro);
                    ultimoErroSend = erro;
                }
            }
            else
            {
                ultimoErroSend = 0;
            }
        }

        private bool EhPassthrough(uint pid, uint ipDestino, ushort portaDestino)
        {
            Instancia instancia;
            if (!_instancias.TryGetValue(pid, out instancia)) return false;

            var faixas = instancia.FaixasPassthrough;
            if (faixas == null) return false;
            for (int i = 0; i < faixas.Length; i++)
                if (faixas[i].Contem(ipDestino, portaDestino)) return true;
            return false;
        }

        public void Parar()
        {
            _executando = false;
            WinDivert.WinDivertShutdown(_handle, ComoWinDivertShutdown.Recv);
            _thread.Join();
            _sinalRetidos.Set();
            _threadRetidos.Join();
            WinDivert.WinDivertClose(_handle);
            _sinalRetidos.Dispose();
        }
    }
}
