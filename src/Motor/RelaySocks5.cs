using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using GProxy.Interop;
using GProxy.Modelos;

namespace GProxy.Motor
{
    internal sealed class RelaySocks5
    {
        private const ushort PortaBase = 34567;
        private const int MaxTentativasPorta = 100;
        private const int TimeoutConexaoProxyMs = 12000;
        private const int TamanhoBuffer = 16 * 1024;
        private const int MaxBuffersPool = 24;

        public ushort Porta { get; private set; }

        private TcpListener _listener;
        private readonly ConcurrentDictionary<uint, Instancia> _instancias;
        private readonly ConcurrentDictionary<ushort, Conexao> _conexoes;
        private readonly Action<string, string> _log;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly ConcurrentBag<byte[]> _poolBuffers = new ConcurrentBag<byte[]>();
        private int _qtdPool;

        public event Action<uint, ProxyCfg, string> AoFalharProxy;
        public event Action<uint, ProxyCfg> AoUpstreamEncerrar;

        public RelaySocks5(ConcurrentDictionary<uint, Instancia> instancias, ConcurrentDictionary<ushort, Conexao> conexoes, Action<string, string> log)
        {
            _instancias = instancias;
            _conexoes = conexoes;
            _log = log;
        }

        private byte[] AlugarBuffer()
        {
            byte[] buf;
            if (_poolBuffers.TryTake(out buf))
            {
                Interlocked.Decrement(ref _qtdPool);
                return buf;
            }
            return new byte[TamanhoBuffer];
        }

        private void DevolverBuffer(byte[] buf)
        {
            if (buf == null) return;
            if (Volatile.Read(ref _qtdPool) < MaxBuffersPool)
            {
                Interlocked.Increment(ref _qtdPool);
                _poolBuffers.Add(buf);
            }
        }

        private static void ConfigurarKeepAlive(Socket s, uint tempoMs, uint intervaloMs)
        {
            try
            {
                byte[] inVal = new byte[12];
                BitConverter.GetBytes((uint)1).CopyTo(inVal, 0);
                BitConverter.GetBytes(tempoMs).CopyTo(inVal, 4);
                BitConverter.GetBytes(intervaloMs).CopyTo(inVal, 8);
                s.IOControl(IOControlCode.KeepAliveValues, inVal, null);
            }
            catch { }
        }

        private static void CortarConexaoCliente(TcpClient cliente)
        {
            try
            {
                if (cliente != null && cliente.Client != null)
                    cliente.Client.LingerState = new LingerOption(true, 0);
            }
            catch { }
            try { if (cliente != null) cliente.Close(); } catch { }
        }

        public void Iniciar()
        {
            for (int i = 0; i < MaxTentativasPorta; i++)
            {
                ushort porta = (ushort)(PortaBase + i);
                var listener = new TcpListener(IPAddress.Any, porta);
                try
                {
                    listener.Start();
                }
                catch (SocketException ex)
                {
                    if (ex.SocketErrorCode == SocketError.AddressAlreadyInUse) continue;
                    throw;
                }
                _listener = listener;
                Porta = porta;
                if (porta != PortaBase)
                    _log("Info", "RelaySocks5: usando porta " + porta);
                var _ = Task.Run(delegate() { return AceitarLoopAsync(_cts.Token); });
                return;
            }

            throw new InvalidOperationException("Nenhuma porta livre encontrada para o RelaySocks5 (" + PortaBase + "-" + (PortaBase + MaxTentativasPorta - 1) + ").");
        }

        public void Parar()
        {
            try { _cts.Cancel(); } catch { }
            try { if (_listener != null) _listener.Stop(); } catch { }
        }

        private async Task AceitarLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient cliente;
                try
                {
                    cliente = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch
                {
                    if (ct.IsCancellationRequested) return;
                    return;
                }
                var c = cliente;
                var _ = Task.Run(delegate() { return AtenderAsync(c, ct); });
            }
        }

        private async Task AtenderAsync(TcpClient cliente, CancellationToken ctGlobal)
        {
            using (cliente)
            {
                cliente.NoDelay = true;

                ushort portaLocal = (ushort)((IPEndPoint)cliente.Client.RemoteEndPoint).Port;
                Conexao conexao;
                Instancia instancia;
                if (!_conexoes.TryGetValue(portaLocal, out conexao) ||
                    conexao.Bloquear ||
                    !_instancias.TryGetValue(conexao.Pid, out instancia) ||
                    !instancia.Viva ||
                    instancia.BloquearTrafego ||
                    instancia.ProxyAtual == null)
                {
                    CortarConexaoCliente(cliente);
                    return;
                }

                conexao.Estado = "conectando";
                Interlocked.Increment(ref instancia.ConexoesAtivas);

                ProxyCfg proxy = instancia.ProxyAtual;
                using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ctGlobal, instancia.ObterTokenAtivo()))
                {
                    CancellationToken ct = linkedCts.Token;
                    try
                    {
                        using (var upstream = new TcpClient { NoDelay = true })
                        using (var connectTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            connectTimeoutCts.CancelAfter(TimeoutConexaoProxyMs);
                            CancellationToken ctConn = connectTimeoutCts.Token;

                            using (ctConn.Register(delegate() { try { upstream.Close(); } catch { } }))
                            {
                                try
                                {
                                    Task connectTask = upstream.ConnectAsync(proxy.Host, proxy.Porta);
                                    Task delayTask = Task.Delay(TimeoutConexaoProxyMs, ctConn);
                                    Task terminou = await Task.WhenAny(connectTask, delayTask).ConfigureAwait(false);
                                    if (terminou != connectTask)
                                        throw new TimeoutException("Timeout conectando ao proxy " + proxy.Chave);
                                    await connectTask.ConfigureAwait(false);

                                    // TCP Keep-Alive após 20s ocioso (intervalo 5s): detecta queda sem derrubar por micro-oscilação
                                    ConfigurarKeepAlive(upstream.Client, 20000, 5000);

                                    NetworkStream fluxoUpstream = upstream.GetStream();
                                    await ClienteSocks5.ConectarAsync(fluxoUpstream, proxy, conexao.IpDestino, conexao.PortaDestino, ctConn).ConfigureAwait(false);
                                }
                                catch (Exception)
                                {
                                    if (connectTimeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
                                        throw new TimeoutException("Timeout conectando ao proxy " + proxy.Chave);
                                    throw;
                                }
                            }

                            conexao.Estado = "ativa";
                            NetworkStream fluxoCliente = cliente.GetStream();
                            NetworkStream fluxoUp = upstream.GetStream();

                            using (ct.Register(delegate()
                            {
                                try { upstream.Close(); } catch { }
                                CortarConexaoCliente(cliente);
                            }))
                            {
                                var clienteFechou = new int[1];
                                var erroUpstream = new string[1];
                                var upstreamEncerrou = new int[1];

                                Task t1 = BombearParaUpstreamAsync(fluxoCliente, fluxoUp, conexao, clienteFechou, ct);
                                Task t2 = BombearParaClienteAsync(fluxoUp, fluxoCliente, conexao, clienteFechou, erroUpstream, upstreamEncerrou, ct);
                                await Task.WhenAny(t1, t2).ConfigureAwait(false);

                                if (erroUpstream[0] != null && instancia.Viva && !ct.IsCancellationRequested)
                                {
                                    CortarConexaoCliente(cliente);
                                    throw new IOException(erroUpstream[0]);
                                }

                                // Se o proxy fechou o túnel antes do cliente fechar, verifica imediatamente a saúde do proxy
                                if (Volatile.Read(ref upstreamEncerrou[0]) == 1 && Volatile.Read(ref clienteFechou[0]) == 0 && instancia.Viva && !ct.IsCancellationRequested)
                                {
                                    Action<uint, ProxyCfg> cbEnc = AoUpstreamEncerrar;
                                    if (cbEnc != null) cbEnc(instancia.Pid, proxy);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        CortarConexaoCliente(cliente);
                        if (instancia.Viva && !ct.IsCancellationRequested && !ctGlobal.IsCancellationRequested)
                        {
                            conexao.Estado = "erro";
                            Interlocked.Increment(ref instancia.Falhas);
                            string msg = ex.Message;
                            _log("Erro", string.Format("{0} ({1}:{2}) falhou via {3}: {4}",
                                instancia.Nome, FormatarIp(conexao.IpDestino), conexao.PortaDestino, proxy.Chave, msg));

                            Action<uint, ProxyCfg, string> cb = AoFalharProxy;
                            if (cb != null) cb(instancia.Pid, proxy, msg);
                        }
                    }
                    finally
                    {
                        Interlocked.Decrement(ref instancia.ConexoesAtivas);
                        if (conexao.Estado != "erro") conexao.Estado = "fechada";
                        conexao.Marca = Kernel32.TickMs();
                    }
                }
            }
        }

        private async Task BombearParaUpstreamAsync(NetworkStream origemCliente, NetworkStream destinoProxy, Conexao conexao, int[] clienteFechou, CancellationToken ct)
        {
            byte[] buffer = AlugarBuffer();
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int n = await origemCliente.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                    if (n == 0)
                    {
                        Volatile.Write(ref clienteFechou[0], 1);
                        break;
                    }
                    await destinoProxy.WriteAsync(buffer, 0, n, ct).ConfigureAwait(false);
                    Interlocked.Add(ref conexao.Enviados, n);
                    conexao.Marca = Kernel32.TickMs();
                }
            }
            catch
            {
                Volatile.Write(ref clienteFechou[0], 1);
            }
            finally
            {
                DevolverBuffer(buffer);
            }
        }

        private async Task BombearParaClienteAsync(NetworkStream origemProxy, NetworkStream destinoCliente, Conexao conexao, int[] clienteFechou, string[] erroUpstream, int[] upstreamEncerrou, CancellationToken ct)
        {
            byte[] buffer = AlugarBuffer();
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int n = await origemProxy.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                    if (n == 0)
                    {
                        if (Volatile.Read(ref clienteFechou[0]) == 0)
                        {
                            Volatile.Write(ref upstreamEncerrou[0], 1);
                        }
                        break;
                    }
                    await destinoCliente.WriteAsync(buffer, 0, n, ct).ConfigureAwait(false);
                    Interlocked.Add(ref conexao.Recebidos, n);
                    conexao.Marca = Kernel32.TickMs();
                }
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref clienteFechou[0]) == 0 && !ct.IsCancellationRequested)
                {
                    erroUpstream[0] = "Conexão com o proxy caiu: " + ex.Message;
                }
            }
            finally
            {
                DevolverBuffer(buffer);
            }
        }

        private static string FormatarIp(uint v)
        {
            return string.Format("{0}.{1}.{2}.{3}", (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
        }
    }
}
