using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using GProxy.Interop;

namespace GProxy.Modelos
{
    internal sealed class ProxyCfg
    {
        public string Host { get; private set; }
        public int Porta { get; private set; }
        public string Usuario { get; private set; }
        public string Senha { get; private set; }
        public string Chave { get; private set; }

        public ProxyCfg(string host, int porta, string usuario, string senha)
        {
            Host = host;
            Porta = porta;
            Usuario = usuario;
            Senha = senha;
            Chave = host + ":" + porta;
        }

        public override string ToString()
        {
            return Chave;
        }
    }

    internal struct FaixaIp
    {
        public uint IpInicio { get; private set; }
        public uint IpFim { get; private set; }
        public ushort PortaInicio { get; private set; }
        public ushort PortaFim { get; private set; }

        private FaixaIp(uint ipInicio, uint ipFim, ushort portaInicio, ushort portaFim)
            : this()
        {
            IpInicio = ipInicio;
            IpFim = ipFim;
            PortaInicio = portaInicio;
            PortaFim = portaFim;
        }

        public static readonly FaixaIp[] Locais = CriarLocais();

        private static FaixaIp[] CriarLocais()
        {
            string[] cidrs = new[]
            {
                "0.0.0.0/8",
                "127.0.0.0/8",
                "10.0.0.0/8",
                "172.16.0.0/12",
                "192.168.0.0/16",
                "169.254.0.0/16",
                "224.0.0.0/4",
                "255.255.255.255/32"
            };
            var lista = new List<FaixaIp>(cidrs.Length);
            for (int i = 0; i < cidrs.Length; i++)
            {
                FaixaIp f;
                if (TentarAnalisar(cidrs[i], out f)) lista.Add(f);
            }
            return lista.ToArray();
        }

        public static bool EhIpLocalOuReservado(uint ip)
        {
            for (int i = 0; i < Locais.Length; i++)
                if (Locais[i].Contem(ip, 0)) return true;
            return false;
        }

        public static bool EhIpv6Local(byte[] pacote, int offsetIp16)
        {
            if (pacote == null || pacote.Length < offsetIp16 + 16) return false;

            // :: (não especificado) ou ::1 (loopback)
            bool primeiros15Zeros = true;
            for (int i = 0; i < 15; i++)
            {
                if (pacote[offsetIp16 + i] != 0)
                {
                    primeiros15Zeros = false;
                    break;
                }
            }
            if (primeiros15Zeros && (pacote[offsetIp16 + 15] == 0 || pacote[offsetIp16 + 15] == 1))
                return true;

            // ::ffff:0:0/96 (IPv4-mapeado em IPv6): só é local se o IPv4 embutido for local
            bool ehMapped4 = true;
            for (int i = 0; i < 10; i++)
            {
                if (pacote[offsetIp16 + i] != 0) { ehMapped4 = false; break; }
            }
            if (ehMapped4 && pacote[offsetIp16 + 10] == 0xFF && pacote[offsetIp16 + 11] == 0xFF)
            {
                uint ipv4 = (uint)((pacote[offsetIp16 + 12] << 24) |
                                   (pacote[offsetIp16 + 13] << 16) |
                                   (pacote[offsetIp16 + 14] << 8) |
                                    pacote[offsetIp16 + 15]);
                return EhIpLocalOuReservado(ipv4);
            }

            byte b0 = pacote[offsetIp16];
            byte b1 = pacote[offsetIp16 + 1];
            // fe80::/10 (link-local)
            if (b0 == 0xFE && (b1 & 0xC0) == 0x80) return true;
            // fc00::/7 (ULA privada)
            if ((b0 & 0xFE) == 0xFC) return true;
            // ff00::/8 (multicast)
            if (b0 == 0xFF) return true;

            return false;
        }

        public bool Contem(uint ip, ushort porta)
        {
            return ip >= IpInicio && ip <= IpFim && porta >= PortaInicio && porta <= PortaFim;
        }

        public static bool TentarAnalisar(string texto, out FaixaIp faixa)
        {
            faixa = default(FaixaIp);
            if (texto == null) return false;
            texto = texto.Trim();
            if (texto.Length == 0) return false;

            ushort portaInicio = 0, portaFim = 65535;
            int idxPorta = texto.IndexOf(':');
            if (idxPorta >= 0)
            {
                if (!TentarAnalisarPorta(texto.Substring(idxPorta + 1), out portaInicio, out portaFim)) return false;
                texto = texto.Substring(0, idxPorta).Trim();
            }

            uint ipInicio, ipFim;
            if (!TentarAnalisarIp(texto, out ipInicio, out ipFim)) return false;

            faixa = new FaixaIp(ipInicio, ipFim, portaInicio, portaFim);
            return true;
        }

        private static bool TentarAnalisarIp(string texto, out uint inicio, out uint fim)
        {
            inicio = fim = 0;

            if (texto.IndexOf('/') >= 0)
            {
                var partes = texto.Split(new[] { '/' }, 2);
                uint rede;
                int prefixo;
                if (!TentarConverterIp(partes[0], out rede)) return false;
                if (!int.TryParse(partes[1], out prefixo) || prefixo < 0 || prefixo > 32) return false;

                uint mascara = prefixo == 0 ? 0u : 0xFFFFFFFFu << (32 - prefixo);
                inicio = rede & mascara;
                fim = rede | ~mascara;
                return true;
            }

            if (texto.IndexOf('-') >= 0)
            {
                var partes = texto.Split(new[] { '-' }, 2);
                uint a, b;
                if (!TentarConverterIp(partes[0], out a)) return false;
                if (!TentarConverterIp(partes[1], out b)) return false;

                inicio = Math.Min(a, b);
                fim = Math.Max(a, b);
                return true;
            }

            uint unico;
            if (!TentarConverterIp(texto, out unico)) return false;
            inicio = fim = unico;
            return true;
        }

        private static bool TentarAnalisarPorta(string texto, out ushort inicio, out ushort fim)
        {
            inicio = fim = 0;
            texto = texto.Trim();

            if (texto.IndexOf('-') >= 0)
            {
                var partes = texto.Split(new[] { '-' }, 2);
                ushort a, b;
                if (!ushort.TryParse(partes[0].Trim(), out a)) return false;
                if (!ushort.TryParse(partes[1].Trim(), out b)) return false;

                inicio = Math.Min(a, b);
                fim = Math.Max(a, b);
                return true;
            }

            ushort unica;
            if (!ushort.TryParse(texto, out unica)) return false;
            inicio = fim = unica;
            return true;
        }

        private static bool TentarConverterIp(string texto, out uint valor)
        {
            valor = 0;
            IPAddress ip;
            if (!IPAddress.TryParse(texto.Trim(), out ip) || ip.AddressFamily != AddressFamily.InterNetwork)
                return false;

            var bytes = ip.GetAddressBytes();
            valor = (uint)((bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3]);
            return true;
        }
    }

    internal sealed class Conexao
    {
        public uint Pid { get; set; }
        public ushort PortaLocal { get; set; }
        public uint IpLocal;
        public volatile uint IpDestino;
        public ushort PortaDestino;
        public bool Passthrough;
        public volatile bool Bloquear;
        public volatile bool SocketFechado;
        public readonly long CriadaEm = Kernel32.TickMs();
        public long Enviados;
        public long Recebidos;
        public long Marca = Kernel32.TickMs();
        public volatile string Estado = "novo"; // novo|conectando|ativa|fechada|erro
    }

    internal sealed class Instancia
    {
        private readonly object _travaCts = new object();
        private CancellationTokenSource _cts = new CancellationTokenSource();
        private List<CancellationTokenSource> _ctsAntigos;

        public uint Pid { get; set; }
        public uint PidRaiz { get; set; }
        public string NomeExe { get; set; }
        public string NomeExeRaiz { get; set; }
        public string Nome { get; set; }
        public ProxyCfg ProxyAtual { get; set; }
        public IntPtr HandleProcesso { get; set; }
        public FaixaIp[] FaixasPassthrough { get; set; }
        public bool JaEstavaAberto { get; set; }

        public int ConexoesAtivas;
        public int Falhas;
        public volatile bool Viva = true;
        public volatile bool BloquearTrafego;
        public string UltimoErro = "";

        public CancellationToken ObterTokenAtivo()
        {
            lock (_travaCts)
            {
                return _cts.Token;
            }
        }

        public void CancelarConexoesAtivas()
        {
            lock (_travaCts)
            {
                try { _cts.Cancel(); } catch { }
            }
        }

        public void RenovarCts()
        {
            lock (_travaCts)
            {
                if (!Viva || !_cts.IsCancellationRequested) return;
                if (_ctsAntigos == null) _ctsAntigos = new List<CancellationTokenSource>();
                _ctsAntigos.Add(_cts);
                _cts = new CancellationTokenSource();
            }
        }

        public void DescartarCts()
        {
            lock (_travaCts)
            {
                try { _cts.Cancel(); } catch { }
                try { _cts.Dispose(); } catch { }
                if (_ctsAntigos != null)
                {
                    for (int i = 0; i < _ctsAntigos.Count; i++)
                    {
                        try { _ctsAntigos[i].Dispose(); } catch { }
                    }
                    _ctsAntigos.Clear();
                }
            }
        }
    }
}
