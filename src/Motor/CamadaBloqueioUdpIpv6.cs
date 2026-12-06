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
    internal sealed class CamadaBloqueioUdpIpv6
    {
        private const int TamanhoMaximoPacote = 40 + 0xFFFF;
        private const long RetencaoMaxMs = 45;

        private sealed class Retido
        {
            public byte[] Pacote;
            public uint Tamanho;
            public byte[] Endereco;
            public bool EhIpv6;
            public byte Protocolo;
            public uint IpOrigem4;
            public ushort PortaLocal;
            public long Prazo;
        }

        private readonly IntPtr _handle;
        private readonly Thread _thread;
        private readonly Thread _threadRetidos;
        private readonly ConcurrentDictionary<uint, Instancia> _instancias;
        private readonly CamadaSocket _camadaSocket;
        private readonly Action<string, string> _log;
        private readonly ConcurrentDictionary<string, long> _ultimoLogBloqueio = new ConcurrentDictionary<string, long>();
        private readonly ConcurrentQueue<Retido> _retidos = new ConcurrentQueue<Retido>();
        private readonly AutoResetEvent _sinalRetidos = new AutoResetEvent(false);
        private volatile bool _executando;

        public Func<uint, bool> GarantirAlvo { get; set; }

        public CamadaBloqueioUdpIpv6(
            ConcurrentDictionary<uint, Instancia> instancias,
            CamadaSocket camadaSocket,
            Action<string, string> log)
        {
            _instancias = instancias;
            _camadaSocket = camadaSocket;
            _log = log;

            const string filtro = "(udp or (ipv6 and tcp)) and outbound and not loopback";
            _handle = WinDivert.WinDivertOpen(filtro, CamadaWinDivert.Rede, -10, 0);
            if (_handle == new IntPtr(-1))
            {
                int erro = Marshal.GetLastWin32Error();
                _log("Erro", "CamadaBloqueioUdpIpv6: WinDivertOpen falhou, Win32Error=" + erro);
                throw new Win32Exception(erro, "WinDivertOpen (UDP/IPv6) falhou, Win32Error=" + erro);
            }
            _log("Info", "Bloqueio anti-vazamento UDP/IPv6 ativo para clientes selecionados.");

            _executando = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "CamadaBloqueio-UdpIpv6" };
            _thread.Start();
            _threadRetidos = new Thread(LoopRetidos) { IsBackground = true, Name = "CamadaBloqueio-Retidos" };
            _threadRetidos.Start();
        }

        public void AvisarResolvido()
        {
            _sinalRetidos.Set();
        }

        private void RegistrarBloqueio(uint pid, string proto)
        {
            long agora = Kernel32.TickMs();
            string chave = pid + ":" + proto;
            long ultimo;
            if (_ultimoLogBloqueio.TryGetValue(chave, out ultimo) && agora - ultimo < 15000)
                return;
            if (_ultimoLogBloqueio.Count > 512) _ultimoLogBloqueio.Clear();
            _ultimoLogBloqueio[chave] = agora;

            Instancia inst;
            string nome = _instancias.TryGetValue(pid, out inst) ? inst.Nome : ("PID " + pid);
            _log("Aviso", string.Format("Tráfego {0} bloqueado em {1} (PID {2}) para não vazar IP real.", proto, nome, pid));
        }

        private static bool ExtrairTransporteIpv6(byte[] pacote, uint tamanho, out byte proto, out ushort portaLocal)
        {
            proto = 0;
            portaLocal = 0;
            if (tamanho < 40) return false;

            byte nextHdr = pacote[6];
            int offset = 40;

            for (int hop = 0; hop < 8; hop++)
            {
                if (nextHdr == 6 || nextHdr == 17)
                {
                    proto = nextHdr;
                    if (tamanho < offset + 4) return false;
                    portaLocal = (ushort)((pacote[offset] << 8) | pacote[offset + 1]);
                    return true;
                }

                // Cabeçalhos de extensão padrão IPv6: HopByHop(0), Routing(43), Fragment(44), ESP/Auth(51), DestOpts(60)
                if (nextHdr == 0 || nextHdr == 43 || nextHdr == 60)
                {
                    if (tamanho < offset + 2) return false;
                    nextHdr = pacote[offset];
                    offset += (pacote[offset + 1] + 1) * 8;
                }
                else if (nextHdr == 44)
                {
                    if (tamanho < offset + 8) return false;
                    nextHdr = pacote[offset];
                    offset += 8;
                }
                else if (nextHdr == 51)
                {
                    if (tamanho < offset + 2) return false;
                    nextHdr = pacote[offset];
                    offset += (pacote[offset + 1] + 2) * 4;
                }
                else
                {
                    proto = nextHdr;
                    return false;
                }
            }

            return false;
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
                    uint pidBloq;
                    bool bloqueada = r.EhIpv6
                        ? _camadaSocket.PortaIpv6Bloqueada(r.PortaLocal, out pidBloq)
                        : _camadaSocket.PortaUdpBloqueada(r.PortaLocal, out pidBloq);
                    bool liberada = !bloqueada && (r.EhIpv6
                        ? _camadaSocket.PortaIpv6Liberada(r.PortaLocal)
                        : _camadaSocket.PortaUdpLiberada(r.PortaLocal));

                    if (!bloqueada && !liberada && agora < r.Prazo && _executando)
                        continue;

                    pendentes.RemoveAt(i);
                    if (!_executando) continue;

                    if (bloqueada)
                    {
                        RegistrarBloqueio(pidBloq, r.EhIpv6 ? "IPv6" : "UDP");
                        continue; // DROP
                    }

                    if (!liberada)
                    {
                        uint pidDono = 0;
                        bool achou = r.EhIpv6
                            ? (r.Protocolo == 6
                                ? IpHelper.TentarObterPidTcp6(r.PortaLocal, out pidDono)
                                : IpHelper.TentarObterPidUdp6(r.PortaLocal, out pidDono))
                            : IpHelper.TentarObterPidUdp4(r.IpOrigem4, r.PortaLocal, out pidDono);

                        if (!achou || pidDono == 0)
                        {
                            // Não foi possível confirmar que não pertence a um alvo -> DROP
                            continue;
                        }

                        Func<uint, bool> cb = GarantirAlvo;
                        if (cb != null && cb(pidDono))
                        {
                            if (r.EhIpv6) _camadaSocket.MarcarIpv6Bloqueada(r.PortaLocal, pidDono);
                            else _camadaSocket.MarcarUdpBloqueada(r.PortaLocal, pidDono);
                            RegistrarBloqueio(pidDono, r.EhIpv6 ? "IPv6" : "UDP");
                            continue; // DROP
                        }

                        if (r.EhIpv6) _camadaSocket.MarcarIpv6Liberada(r.PortaLocal);
                        else _camadaSocket.MarcarUdpLiberada(r.PortaLocal);
                    }

                    uint enviado;
                    WinDivert.WinDivertSend(_handle, r.Pacote, r.Tamanho, out enviado, r.Endereco);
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
                        _log("Aviso", "CamadaBloqueioUdpIpv6: WinDivertRecv Win32Error=" + erro);
                        ultimoErroRecv = erro;
                    }
                    continue;
                }
                ultimoErroRecv = 0;
                if (tamanho < 20) continue;

                int versao = (pacote[0] >> 4) & 0x0F;
                if (versao == 4)
                {
                    int ihl = (pacote[0] & 0x0F) * 4;
                    if (tamanho < ihl + 8 || pacote[9] != 17)
                    {
                        EnviarDireto(pacote, tamanho, endereco, ref ultimoErroSend);
                        continue;
                    }

                    uint ipDst = (uint)((pacote[16] << 24) | (pacote[17] << 16) | (pacote[18] << 8) | pacote[19]);
                    if (FaixaIp.EhIpLocalOuReservado(ipDst))
                    {
                        EnviarDireto(pacote, tamanho, endereco, ref ultimoErroSend);
                        continue;
                    }

                    ushort portaLocal = (ushort)((pacote[ihl] << 8) | pacote[ihl + 1]);
                    uint pidBloq;
                    if (_camadaSocket.PortaUdpBloqueada(portaLocal, out pidBloq))
                    {
                        RegistrarBloqueio(pidBloq, "UDP");
                        continue; // DROP
                    }

                    if (_camadaSocket.PortaUdpLiberada(portaLocal) || GarantirAlvo == null)
                    {
                        EnviarDireto(pacote, tamanho, endereco, ref ultimoErroSend);
                        continue;
                    }

                    uint ipSrc = (uint)((pacote[12] << 24) | (pacote[13] << 16) | (pacote[14] << 8) | pacote[15]);
                    EnfileirarRetido(pacote, tamanho, endereco, false, 17, ipSrc, portaLocal);
                }
                else if (versao == 6)
                {
                    if (tamanho < 40 || FaixaIp.EhIpv6Local(pacote, 24))
                    {
                        EnviarDireto(pacote, tamanho, endereco, ref ultimoErroSend);
                        continue;
                    }

                    byte proto;
                    ushort portaLocal;
                    if (!ExtrairTransporteIpv6(pacote, tamanho, out proto, out portaLocal) || portaLocal == 0)
                    {
                        // ICMPv6 / pacotes sem porta: se não há clientes rastreados deixa passar
                        if (_instancias.IsEmpty)
                            EnviarDireto(pacote, tamanho, endereco, ref ultimoErroSend);
                        continue;
                    }

                    uint pidBloq;
                    if (_camadaSocket.PortaIpv6Bloqueada(portaLocal, out pidBloq))
                    {
                        RegistrarBloqueio(pidBloq, "IPv6");
                        continue; // DROP
                    }

                    if (_camadaSocket.PortaIpv6Liberada(portaLocal) || GarantirAlvo == null)
                    {
                        EnviarDireto(pacote, tamanho, endereco, ref ultimoErroSend);
                        continue;
                    }

                    EnfileirarRetido(pacote, tamanho, endereco, true, proto, 0, portaLocal);
                }
                else
                {
                    EnviarDireto(pacote, tamanho, endereco, ref ultimoErroSend);
                }
            }
        }

        private void EnfileirarRetido(byte[] pacote, uint tamanho, byte[] endereco, bool ehIpv6, byte proto, uint ipOrigem4, ushort portaLocal)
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
                EhIpv6 = ehIpv6,
                Protocolo = proto,
                IpOrigem4 = ipOrigem4,
                PortaLocal = portaLocal,
                Prazo = Kernel32.TickMs() + RetencaoMaxMs
            });
            _sinalRetidos.Set();
        }

        private void EnviarDireto(byte[] pacote, uint tamanho, byte[] endereco, ref int ultimoErroSend)
        {
            uint enviado;
            if (!WinDivert.WinDivertSend(_handle, pacote, tamanho, out enviado, endereco))
            {
                int erro = Marshal.GetLastWin32Error();
                if (erro != ultimoErroSend)
                {
                    _log("Erro", "CamadaBloqueioUdpIpv6: WinDivertSend Win32Error=" + erro);
                    ultimoErroSend = erro;
                }
            }
            else
            {
                ultimoErroSend = 0;
            }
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
