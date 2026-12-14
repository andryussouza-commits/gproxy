using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GProxy.Modelos;
using GProxy.Motor;

namespace GProxy.Servicos
{
    internal sealed class ResultadoTesteProxy
    {
        public ProxyCfg Proxy;
        public bool Online;
        public int LatenciaMs;
        public string IpSaida;
        public string Erro;
    }

    internal static class TesteProxy
    {
        // Teste ultra-leve: apenas conecta TCP no proxy e valida handshake/autenticação SOCKS5.
        public static async Task<int> TestarHandshakeAsync(ProxyCfg proxy, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            using (var cliente = new TcpClient { NoDelay = true })
            using (var cts = new CancellationTokenSource(timeoutMs))
            {
                CancellationToken ct = cts.Token;
                using (ct.Register(delegate() { try { cliente.Close(); } catch { } }))
                {
                    try
                    {
                        Task connTask = cliente.ConnectAsync(proxy.Host, proxy.Porta);
                        Task delayTask = Task.Delay(timeoutMs, ct);
                        Task done = await Task.WhenAny(connTask, delayTask).ConfigureAwait(false);
                        if (done != connTask)
                            throw new TimeoutException("Timeout TCP (" + timeoutMs + " ms)");
                        await connTask.ConfigureAwait(false);

                        using (NetworkStream fluxo = cliente.GetStream())
                        {
                            await ClienteSocks5.NegociarAsync(fluxo, proxy, ct).ConfigureAwait(false);
                        }
                    }
                    catch (Exception)
                    {
                        if (ct.IsCancellationRequested)
                            throw new TimeoutException("Timeout handshake (" + timeoutMs + " ms)");
                        throw;
                    }
                }
            }
            return (int)sw.ElapsedMilliseconds;
        }

        public static async Task<string> DescobrirIpSaidaAsync(ProxyCfg proxy, int timeoutMs)
        {
            const string host = "api.ipify.org";
            using (var cts = new CancellationTokenSource(timeoutMs))
            {
                CancellationToken ct = cts.Token;
                IPAddress[] addrs = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
                IPAddress ipv4 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (ipv4 == null) throw new IOException("DNS sem IPv4 para " + host);

                byte[] b = ipv4.GetAddressBytes();
                uint ipHost = (uint)((b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3]);

                using (var cliente = new TcpClient { NoDelay = true })
                using (ct.Register(delegate() { try { cliente.Close(); } catch { } }))
                {
                    Task connTask = cliente.ConnectAsync(proxy.Host, proxy.Porta);
                    Task delayTask = Task.Delay(timeoutMs, ct);
                    if (await Task.WhenAny(connTask, delayTask).ConfigureAwait(false) != connTask)
                        throw new TimeoutException("Timeout conectando no proxy");
                    await connTask.ConfigureAwait(false);

                    using (NetworkStream fluxo = cliente.GetStream())
                    {
                        await ClienteSocks5.ConectarAsync(fluxo, proxy, ipHost, 80, ct).ConfigureAwait(false);
                        byte[] req = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: " + host + "\r\nConnection: close\r\n\r\n");
                        await fluxo.WriteAsync(req, 0, req.Length, ct).ConfigureAwait(false);

                        using (var ms = new MemoryStream())
                        {
                            byte[] buf = new byte[1024];
                            int fimCab = -1, tamCorpo = -1;
                            while (true)
                            {
                                int n = await fluxo.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
                                if (n == 0) break;
                                ms.Write(buf, 0, n);
                                string txt = Encoding.ASCII.GetString(ms.ToArray());
                                if (fimCab < 0)
                                {
                                    fimCab = txt.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                                    if (fimCab >= 0)
                                    {
                                        Match m = Regex.Match(txt.Substring(0, fimCab), @"Content-Length:\s*(\d+)", RegexOptions.IgnoreCase);
                                        if (m.Success) tamCorpo = int.Parse(m.Groups[1].Value);
                                    }
                                }
                                if (fimCab >= 0 && tamCorpo >= 0 && ms.Length >= fimCab + 4 + tamCorpo) break;
                            }
                            if (fimCab < 0) throw new IOException("Sem resposta HTTP");
                            byte[] tudo = ms.ToArray();
                            string corpo = Encoding.ASCII.GetString(tudo, fimCab + 4, tudo.Length - fimCab - 4).Trim();
                            IPAddress parsed;
                            if (!IPAddress.TryParse(corpo, out parsed))
                                throw new IOException("IP inválido retornado");
                            return corpo;
                        }
                    }
                }
            }
        }

        public static async Task<List<ResultadoTesteProxy>> TestarListaAsync(IList<ProxyCfg> proxies, bool verificarIpSaida, Action<ResultadoTesteProxy> aoTerminar)
        {
            var resultados = new List<ResultadoTesteProxy>(proxies.Count);
            using (var sem = new SemaphoreSlim(10))
            {
                var tarefas = proxies.Select(async delegate(ProxyCfg p)
                {
                    await sem.WaitAsync().ConfigureAwait(false);
                    var r = new ResultadoTesteProxy { Proxy = p };
                    try
                    {
                        r.LatenciaMs = await TestarHandshakeAsync(p, 5000).ConfigureAwait(false);
                        if (verificarIpSaida)
                        {
                            r.IpSaida = await DescobrirIpSaidaAsync(p, 7000).ConfigureAwait(false);
                        }
                        r.Online = true;
                    }
                    catch (Exception ex)
                    {
                        r.Online = false;
                        r.Erro = ex.Message;
                    }
                    finally
                    {
                        sem.Release();
                    }
                    lock (resultados) resultados.Add(r);
                    if (aoTerminar != null) aoTerminar(r);
                });
                await Task.WhenAll(tarefas).ConfigureAwait(false);
            }
            return resultados;
        }
    }
}
