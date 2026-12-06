using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GProxy.Modelos;

namespace GProxy.Motor
{
    internal static class ClienteSocks5
    {
        public static async Task NegociarAsync(NetworkStream fluxo, ProxyCfg proxy, CancellationToken ct)
        {
            bool usaAuth = !string.IsNullOrEmpty(proxy.Usuario);
            byte[] negociacao = usaAuth ? new byte[] { 0x05, 0x01, 0x02 } : new byte[] { 0x05, 0x01, 0x00 };
            await fluxo.WriteAsync(negociacao, 0, negociacao.Length, ct).ConfigureAwait(false);

            byte[] respostaMetodo = new byte[2];
            await LerExatoAsync(fluxo, respostaMetodo, 2, ct).ConfigureAwait(false);
            if (respostaMetodo[0] == (byte)'H')
                throw new IOException("Porta HTTP, não SOCKS5");
            if (respostaMetodo[0] != 0x05)
                throw new IOException("Versão SOCKS5 inválida");
            if (respostaMetodo[1] == 0xFF)
                throw new IOException("Proxy recusou métodos de autenticação");

            if (respostaMetodo[1] == 0x02)
            {
                if (!usaAuth)
                    throw new IOException("Proxy exigiu usuário/senha");

                byte[] usuario = Encoding.ASCII.GetBytes(proxy.Usuario);
                byte[] senha = Encoding.ASCII.GetBytes(proxy.Senha ?? "");
                byte[] auth = new byte[3 + usuario.Length + senha.Length];
                auth[0] = 0x01;
                auth[1] = (byte)usuario.Length;
                Buffer.BlockCopy(usuario, 0, auth, 2, usuario.Length);
                auth[2 + usuario.Length] = (byte)senha.Length;
                Buffer.BlockCopy(senha, 0, auth, 3 + usuario.Length, senha.Length);
                await fluxo.WriteAsync(auth, 0, auth.Length, ct).ConfigureAwait(false);

                byte[] respostaAuth = new byte[2];
                await LerExatoAsync(fluxo, respostaAuth, 2, ct).ConfigureAwait(false);
                if (respostaAuth[0] != 0x01 || respostaAuth[1] != 0x00)
                    throw new IOException("Autenticação SOCKS5 falhou");
            }
            else if (respostaMetodo[1] != 0x00)
            {
                throw new IOException("Método SOCKS5 não suportado: 0x" + respostaMetodo[1].ToString("X2"));
            }
        }

        public static async Task ConectarAsync(NetworkStream fluxo, ProxyCfg proxy, uint ipDestino, ushort portaDestino, CancellationToken ct)
        {
            await NegociarAsync(fluxo, proxy, ct).ConfigureAwait(false);
            await PedirConnectAsync(fluxo, ipDestino, portaDestino, ct).ConfigureAwait(false);
        }

        public static async Task PedirConnectAsync(NetworkStream fluxo, uint ipDestino, ushort portaDestino, CancellationToken ct)
        {
            byte[] pedido = new byte[10];
            pedido[0] = 0x05;
            pedido[1] = 0x01; // CONNECT
            pedido[2] = 0x00;
            pedido[3] = 0x01; // IPv4
            pedido[4] = (byte)(ipDestino >> 24);
            pedido[5] = (byte)(ipDestino >> 16);
            pedido[6] = (byte)(ipDestino >> 8);
            pedido[7] = (byte)ipDestino;
            pedido[8] = (byte)(portaDestino >> 8);
            pedido[9] = (byte)portaDestino;
            await fluxo.WriteAsync(pedido, 0, pedido.Length, ct).ConfigureAwait(false);

            byte[] resposta = new byte[10];
            await LerExatoAsync(fluxo, resposta, 4, ct).ConfigureAwait(false);
            if (resposta[0] != 0x05)
                throw new IOException("Resposta SOCKS5 inválida no CONNECT");
            if (resposta[1] != 0x00)
                throw new IOException("Proxy recusou CONNECT, REP=0x" + resposta[1].ToString("X2"));

            byte atyp = resposta[3];
            if (atyp == 0x01)
            {
                await LerExatoAsync(fluxo, resposta, 6, ct).ConfigureAwait(false);
            }
            else if (atyp == 0x03)
            {
                byte[] lenBuf = new byte[1];
                await LerExatoAsync(fluxo, lenBuf, 1, ct).ConfigureAwait(false);
                byte[] resto = new byte[lenBuf[0] + 2];
                await LerExatoAsync(fluxo, resto, resto.Length, ct).ConfigureAwait(false);
            }
            else if (atyp == 0x04)
            {
                byte[] resto = new byte[18];
                await LerExatoAsync(fluxo, resto, resto.Length, ct).ConfigureAwait(false);
            }
        }

        private static async Task LerExatoAsync(NetworkStream fluxo, byte[] buffer, int quantidade, CancellationToken ct)
        {
            int lidos = 0;
            while (lidos < quantidade)
            {
                int n = await fluxo.ReadAsync(buffer, lidos, quantidade - lidos, ct).ConfigureAwait(false);
                if (n == 0) throw new IOException("Proxy fechou a conexão durante handshake");
                lidos += n;
            }
        }
    }
}
