using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GProxy.Interop;
using GProxy.Modelos;
using GProxy.Motor;

namespace GProxy.Servicos
{
    internal sealed class ClienteResumo
    {
        public uint PidRaiz;
        public string NomeExe;
        public string ProxyChave;
        public int ConexoesAtivas;
        public int Falhas;
        public bool JaEstavaAberto;
        public string Status;
    }

    internal sealed class RegraCompilada
    {
        public string Processo;
        public string Modo;
        public List<ProxyCfg> Proxies;
    }

    internal sealed class Controlador : IDisposable
    {
        private const int CooldownProxyCaidoMs = 30000;
        private const int ValidadeCheckRecenteMs = 10000;

        private readonly object _trava = new object();
        private readonly Configuracao _cfg;
        private readonly MotorProxy _motor;
        private readonly Telemetria _telemetria;
        private readonly VigiaProcessos _vigia;

        private readonly Dictionary<string, RegraCompilada> _regrasPorExe = new Dictionary<string, RegraCompilada>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _ultimoUsoProxy = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, long> _proxiesCaidosAte = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, long> _proxiesSaudaveisEm = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, int> _falhasSaude = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _verificacoesProxyEmCurso = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<uint> _pidsFechando = new HashSet<uint>();

        private readonly System.Threading.Timer _timerSaude;
        private int _checandoSaude;

        public event Action Mudou;

        public Controlador(Configuracao cfg, MotorProxy motor, Telemetria log, VigiaProcessos vigia)
        {
            _cfg = cfg;
            _motor = motor;
            _telemetria = log;
            _vigia = vigia;

            RecarregarRegras();
            _motor.GarantirAlvo = GarantirAlvo;

            _motor.AoFalharProxy += AoFalharProxyNoMotor;
            _motor.AoUpstreamEncerrar += AoUpstreamEncerrarNoMotor;
            _motor.AoConfirmarProxySaudavel += AoConfirmarProxySaudavelNoMotor;
            _vigia.Nasceu += AoNascer;
            _vigia.Morreu += AoMorrer;

            ProcessarClientesJaAbertos();
            _vigia.Iniciar();

            _timerSaude = new System.Threading.Timer(delegate { VerificarSaudeEmBackground(); }, null, 5000, 4000);
        }

        public void RecarregarRegras()
        {
            List<uint> orfaos = null;
            lock (_trava)
            {
                _regrasPorExe.Clear();
                for (int i = 0; i < _cfg.Regras.Count; i++)
                {
                    var r = _cfg.Regras[i];
                    string proc = Configuracao.NormalizarProcesso(r.Processo);
                    if (proc.Length == 0) continue;

                    var listaProxies = new List<ProxyCfg>();
                    var vistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (r.Proxies != null)
                    {
                        for (int j = 0; j < r.Proxies.Count; j++)
                        {
                            ProxyCfg px;
                            string err;
                            if (TextoProxy.TentarLer(r.Proxies[j], out px, out err) && vistos.Add(px.Chave))
                            {
                                listaProxies.Add(px);
                            }
                        }
                    }

                    _regrasPorExe[proc] = new RegraCompilada
                    {
                        Processo = proc,
                        Modo = string.IsNullOrWhiteSpace(r.Modo) ? "DistribuirRepetindo" : r.Modo,
                        Proxies = listaProxies
                    };
                }

                // Se um cliente vivo perdeu sua regra ou o proxy atual dele foi removido da regra, bloqueia (e encerra se configurado)
                foreach (var inst in _motor.Instancias)
                {
                    if (!inst.Viva || inst.Pid != inst.PidRaiz) continue;
                    RegraCompilada regra;
                    bool valido = false;
                    if (_regrasPorExe.TryGetValue(inst.NomeExeRaiz ?? inst.NomeExe, out regra) && inst.ProxyAtual != null)
                    {
                        valido = regra.Proxies.Any(p => string.Equals(p.Chave, inst.ProxyAtual.Chave, StringComparison.OrdinalIgnoreCase));
                    }
                    if (!valido)
                    {
                        _motor.BloquearInstancia(inst.Pid);
                        if (_cfg.FecharSeFalharOuCair)
                        {
                            if (orfaos == null) orfaos = new List<uint>();
                            if (!orfaos.Contains(inst.PidRaiz)) orfaos.Add(inst.PidRaiz);
                        }
                    }
                }
            }

            _motor.LimparCachePidsIgnorados();

            if (orfaos != null)
            {
                for (int i = 0; i < orfaos.Count; i++)
                {
                    _log("Aviso", "Regra/proxy alterado ou removido -> encerrando cliente PID " + orfaos[i]);
                    FecharArvore(orfaos[i], "Regra ou proxy removido");
                }
            }

            if (_cfg.VincularClientesJaAbertos)
            {
                ProcessarClientesJaAbertos();
            }

            Avisar();
        }

        public void LimparProxiesCaidos()
        {
            _proxiesCaidosAte.Clear();
            _falhasSaude.Clear();
            _log("Info", "Lista de proxies marcados como offline foi limpa.");
            Avisar();
        }

        public List<ProxyCfg> ObterTodosProxiesUnicos()
        {
            var mapa = new Dictionary<string, ProxyCfg>(StringComparer.OrdinalIgnoreCase);
            lock (_trava)
            {
                foreach (var regra in _regrasPorExe.Values)
                {
                    for (int i = 0; i < regra.Proxies.Count; i++)
                    {
                        var px = regra.Proxies[i];
                        if (!mapa.ContainsKey(px.Chave))
                            mapa[px.Chave] = px;
                    }
                }
            }
            return mapa.Values.ToList();
        }

        public bool ProxyEstaOffline(string chave)
        {
            long ate;
            return _proxiesCaidosAte.TryGetValue(chave, out ate) && Kernel32.TickMs() < ate;
        }

        private void _log(string nivel, string msg)
        {
            _telemetria.Registrar(nivel, msg);
        }

        public void ReavaliarJaAbertos()
        {
            ProcessarClientesJaAbertos();
        }

        private void ProcessarClientesJaAbertos()
        {
            var snapshot = VigiaProcessos.Fotografar().Values.ToList();
            var iniciais = VigiaProcessos.OrdenarPaisPrimeiro(snapshot).ToList();

            lock (_trava)
            {
                for (int i = 0; i < iniciais.Count; i++)
                {
                    var p = iniciais[i];
                    if (_motor.Contem(p.Pid)) continue;

                    Instancia pai;
                    if (_motor.TentarObter(p.Pai, out pai))
                    {
                        _motor.Vincular(p.Pid, pai.PidRaiz, p.Nome, pai.NomeExeRaiz, pai.Nome + " > " + p.Nome, pai.ProxyAtual, true);
                        continue;
                    }

                    if (!EhClienteAlvo(p.Nome)) continue;

                    if (_cfg.VincularClientesJaAbertos)
                    {
                        ProxyCfg proxy = EscolherProxyBloqueado(p.Nome);
                        if (proxy == null)
                        {
                            _motor.Vincular(p.Pid, p.Pid, p.Nome, p.Nome, p.Nome, null, true, true);
                            if (_cfg.FecharSeFalharOuCair)
                            {
                                _log("Erro", p.Nome + " (PID " + p.Pid + ") já estava aberto, mas não há proxy disponível na regra dele -> bloqueado e fechando.");
                                AgendarMatarRaiz(p.Pid, "Sem proxy disponível");
                            }
                            else
                            {
                                _log("Aviso", p.Nome + " (PID " + p.Pid + ") já estava aberto, mas não há proxy disponível -> tráfego bloqueado.");
                            }
                            continue;
                        }

                        _motor.Vincular(p.Pid, p.Pid, p.Nome, p.Nome, p.Nome, proxy, true);
                        _log("Aviso", p.Nome + " (PID " + p.Pid + ") já estava aberto -> vinculado ao proxy " + proxy.Chave + " (novas conexões irão pelo proxy).");
                        VerificarProxyInicialAsync(p.Pid, proxy);
                    }
                    else
                    {
                        _log("Aviso", p.Nome + " (PID " + p.Pid + ") já estava aberto antes do GProxy e não foi vinculado.");
                    }
                }
            }
            Avisar();
        }

        private sealed class EloProcesso
        {
            public uint Pid;
            public uint Pai;
            public string Nome;
            public long Criacao;
        }

        public bool GarantirAlvo(uint pid)
        {
            if (pid == 0 || pid == 4) return false;

            bool mudou = false;
            Instancia raiz = null;

            lock (_trava)
            {
                if (_motor.Contem(pid)) return true;

                var cadeia = new List<EloProcesso>(6);
                var visitados = new HashSet<uint>();
                uint atual = pid;
                long criacaoFilho = long.MaxValue;

                for (int hop = 0; hop < 8 && atual != 0 && atual != 4; hop++)
                {
                    if (!visitados.Add(atual)) break;

                    string nome;
                    uint pai;
                    long criacao;
                    if (!Kernel32.TentarObterInfoRapida(atual, out nome, out pai, out criacao))
                        break;

                    if (criacao != 0 && criacaoFilho != long.MaxValue && criacao > criacaoFilho)
                        break; // PID do pai foi reutilizado após o filho nascer

                    cadeia.Add(new EloProcesso
                    {
                        Pid = atual,
                        Pai = pai,
                        Nome = nome,
                        Criacao = criacao
                    });

                    criacaoFilho = criacao == 0 ? long.MaxValue : criacao;
                    if (_motor.Contem(atual)) break;
                    atual = pai;
                }

                for (int i = cadeia.Count - 1; i >= 0; i--)
                {
                    var elo = cadeia[i];
                    Instancia existente;
                    if (_motor.TentarObter(elo.Pid, out existente))
                    {
                        raiz = existente;
                        continue;
                    }

                    if (raiz != null)
                    {
                        raiz = _motor.Vincular(
                            elo.Pid,
                            raiz.PidRaiz,
                            elo.Nome,
                            raiz.NomeExeRaiz,
                            raiz.Nome + " > " + elo.Nome,
                            raiz.ProxyAtual,
                            raiz.JaEstavaAberto,
                            raiz.BloquearTrafego);
                        mudou = true;
                        continue;
                    }

                    if (EhClienteAlvo(elo.Nome))
                    {
                        ProxyCfg proxy = EscolherProxyBloqueado(elo.Nome);
                        bool bloquear = proxy == null;
                        raiz = _motor.Vincular(elo.Pid, elo.Pid, elo.Nome, elo.Nome, elo.Nome, proxy, false, bloquear);
                        mudou = true;

                        if (bloquear)
                        {
                            if (_cfg.FecharSeFalharOuCair)
                            {
                                _log("Erro", elo.Nome + " (PID " + elo.Pid + ") bloqueado e fechado: nenhum proxy disponível/livre na regra desse .exe.");
                                AgendarMatarRaiz(elo.Pid, "Sem proxy disponível");
                            }
                            else
                            {
                                _log("Aviso", elo.Nome + " (PID " + elo.Pid + ") abriu sem proxy disponível -> tráfego bloqueado.");
                            }
                        }
                        else
                        {
                            VerificarProxyInicialAsync(elo.Pid, proxy);
                        }
                    }
                }
            }

            if (mudou) Avisar();
            return raiz != null;
        }

        private void AoNascer(InfoProcesso p)
        {
            lock (_trava)
            {
                if (_motor.Contem(p.Pid)) return;

                Instancia pai;
                if (_motor.TentarObter(p.Pai, out pai))
                {
                    _motor.Vincular(p.Pid, pai.PidRaiz, p.Nome, pai.NomeExeRaiz, pai.Nome + " > " + p.Nome, pai.ProxyAtual, pai.JaEstavaAberto, pai.BloquearTrafego);
                    return;
                }

                if (!EhClienteAlvo(p.Nome)) return;

                ProxyCfg proxy = EscolherProxyBloqueado(p.Nome);
                if (proxy == null)
                {
                    _motor.Vincular(p.Pid, p.Pid, p.Nome, p.Nome, p.Nome, null, false, true);
                    if (_cfg.FecharSeFalharOuCair)
                    {
                        _log("Erro", p.Nome + " (PID " + p.Pid + ") bloqueado e fechado: nenhum proxy disponível/livre na regra desse .exe.");
                        AgendarMatarRaiz(p.Pid, "Sem proxy disponível");
                    }
                    else
                    {
                        _log("Aviso", p.Nome + " (PID " + p.Pid + ") abriu sem proxy disponível -> tráfego bloqueado.");
                    }
                    return;
                }

                _motor.Vincular(p.Pid, p.Pid, p.Nome, p.Nome, p.Nome, proxy, false, false);
                VerificarProxyInicialAsync(p.Pid, proxy);
            }
            Avisar();
        }

        private void AoMorrer(uint pid)
        {
            _motor.RemoverPidIgnorado(pid);
            bool mudou = false;
            lock (_trava)
            {
                _pidsFechando.Remove(pid);
                if (_motor.Contem(pid))
                {
                    _motor.Soltar(pid, false);
                    mudou = true;
                }
            }
            if (mudou)
            {
                Kernel32.EnxugarMemoria();
                Avisar();
            }
        }

        private void AoConfirmarProxySaudavelNoMotor(ProxyCfg proxy)
        {
            if (proxy == null) return;
            _proxiesSaudaveisEm[proxy.Chave] = Kernel32.TickMs();
            _falhasSaude[proxy.Chave] = 0;
            long dummy;
            if (_proxiesCaidosAte.TryRemove(proxy.Chave, out dummy))
            {
                DesbloquearClientesDoProxy(proxy.Chave);
            }
        }

        private void AoUpstreamEncerrarNoMotor(uint pid, ProxyCfg proxy)
        {
            if (proxy == null) return;
            uint pidRaiz = pid;
            lock (_trava)
            {
                Instancia inst;
                if (_motor.TentarObter(pid, out inst))
                    pidRaiz = inst.PidRaiz;
            }
            VerificarProxyAposFalhaAsync(proxy, pidRaiz, "Proxy encerrou a conexão", _cfg.FecharSeFalharOuCair);
        }

        private void AoFalharProxyNoMotor(uint pid, ProxyCfg proxy, string motivo)
        {
            if (proxy == null) return;
            uint pidRaiz = pid;
            lock (_trava)
            {
                Instancia inst;
                if (_motor.TentarObter(pid, out inst))
                {
                    pidRaiz = inst.PidRaiz;
                    if (_cfg.FecharSeFalharOuCair)
                        inst.UltimoErro = motivo;
                }
            }

            if (_cfg.FecharSeFalharOuCair)
            {
                _log("Erro", "Proxy " + proxy.Chave + " falhou/caiu (" + motivo + ") -> fechando cliente PID " + pidRaiz);
                MarcarProxyCaido(proxy.Chave);
                FecharArvore(pidRaiz, motivo);
                return;
            }

            // Modo sem fechar: valida o proxy antes de pausar/bloquear o cliente inteiro por falha de 1 conexão.
            VerificarProxyAposFalhaAsync(proxy, pidRaiz, motivo, false);
        }

        private void VerificarProxyAposFalhaAsync(ProxyCfg proxy, uint pidRaizOrigem, string motivo, bool fecharSeCaido)
        {
            if (!_verificacoesProxyEmCurso.TryAdd(proxy.Chave, 1))
                return;

            Task.Run(async delegate()
            {
                try
                {
                    bool ok = false;
                    string erro = motivo;
                    for (int tentativa = 0; tentativa < 2; tentativa++)
                    {
                        try
                        {
                            await TesteProxy.TestarHandshakeAsync(proxy, 5500).ConfigureAwait(false);
                            ok = true;
                            break;
                        }
                        catch (Exception ex)
                        {
                            erro = ex.Message;
                        }
                        if (tentativa == 0)
                            await Task.Delay(1500).ConfigureAwait(false);
                    }

                    if (ok)
                    {
                        _proxiesSaudaveisEm[proxy.Chave] = Kernel32.TickMs();
                        _falhasSaude[proxy.Chave] = 0;
                        long dummy;
                        _proxiesCaidosAte.TryRemove(proxy.Chave, out dummy);
                        DesbloquearClientesDoProxy(proxy.Chave);
                        _log("Aviso", string.Format("Conexão de PID {0} falhou ({1}), mas o proxy {2} segue online — cliente mantido protegido.",
                            pidRaizOrigem, motivo, proxy.Chave));
                    }
                    else
                    {
                        MarcarProxyCaido(proxy.Chave);
                        if (fecharSeCaido)
                        {
                            _log("Erro", "Proxy " + proxy.Chave + " desconectou (" + erro + ") -> encerrando clientes.");
                            FecharClientesDoProxy(proxy.Chave, "Proxy desconectou: " + erro);
                        }
                        else
                        {
                            BloquearClientesDoProxy(proxy.Chave, "Proxy offline: " + erro, false);
                            _log("Aviso", string.Format("Proxy {0} offline ({1}) -> novas conexões pausadas (sem vazar IP) aguardando recuperação.",
                                proxy.Chave, erro));
                            Avisar();
                        }
                    }
                }
                catch { }
                finally
                {
                    byte dummy;
                    _verificacoesProxyEmCurso.TryRemove(proxy.Chave, out dummy);
                }
            });
        }

        private void VerificarProxyInicialAsync(uint pidRaiz, ProxyCfg proxy)
        {
            long agora = Kernel32.TickMs();
            long saudavelEm;
            if (_proxiesSaudaveisEm.TryGetValue(proxy.Chave, out saudavelEm) && agora - saudavelEm < ValidadeCheckRecenteMs)
                return;

            Task.Run(async delegate()
            {
                try
                {
                    await TesteProxy.TestarHandshakeAsync(proxy, 5000).ConfigureAwait(false);
                    _proxiesSaudaveisEm[proxy.Chave] = Kernel32.TickMs();
                    long dummy;
                    _proxiesCaidosAte.TryRemove(proxy.Chave, out dummy);
                    DesbloquearClientesDoProxy(proxy.Chave);
                }
                catch (Exception ex)
                {
                    _log("Erro", "Proxy " + proxy.Chave + " não respondeu ao iniciar para PID " + pidRaiz + ": " + ex.Message);
                    MarcarProxyCaido(proxy.Chave);
                    BloquearClientesDoProxy(proxy.Chave, "Proxy não conectou: " + ex.Message, _cfg.FecharSeFalharOuCair);
                    if (_cfg.FecharSeFalharOuCair)
                    {
                        FecharClientesDoProxy(proxy.Chave, "Proxy não conectou: " + ex.Message);
                    }
                    else
                    {
                        Avisar();
                    }
                }
            });
        }

        private void VerificarSaudeEmBackground()
        {
            if (_motor.Instancias.Count == 0) return;

            bool haPausados = false;
            foreach (var inst in _motor.Instancias)
            {
                if (inst.Viva && inst.BloquearTrafego)
                {
                    haPausados = true;
                    break;
                }
            }
            if (!_cfg.MonitorarSaude && !haPausados) return;
            if (Interlocked.CompareExchange(ref _checandoSaude, 1, 0) != 0) return;

            Task.Run(async delegate()
            {
                try
                {
                    long intervaloMs = _cfg.IntervaloSaudeSeg * 1000L;
                    var proxiesAtivos = new Dictionary<string, ProxyCfg>(StringComparer.OrdinalIgnoreCase);
                    var raizesSemProxy = new List<KeyValuePair<uint, List<ProxyCfg>>>();

                    lock (_trava)
                    {
                        foreach (var inst in _motor.Instancias)
                        {
                            if (!inst.Viva) continue;
                            if (inst.ProxyAtual != null)
                            {
                                if (!proxiesAtivos.ContainsKey(inst.ProxyAtual.Chave))
                                    proxiesAtivos[inst.ProxyAtual.Chave] = inst.ProxyAtual;
                            }
                            else if (inst.Pid == inst.PidRaiz && inst.BloquearTrafego)
                            {
                                RegraCompilada regra;
                                string nomeExe = inst.NomeExeRaiz ?? inst.NomeExe;
                                if (_regrasPorExe.TryGetValue(nomeExe, out regra) && regra.Proxies.Count > 0)
                                    raizesSemProxy.Add(new KeyValuePair<uint, List<ProxyCfg>>(inst.PidRaiz, new List<ProxyCfg>(regra.Proxies)));
                            }
                        }
                    }

                    foreach (var px in proxiesAtivos.Values)
                    {
                        bool temClienteBloqueadoNoProxy = false;
                        foreach (var inst in _motor.Instancias)
                        {
                            if (inst.Viva && inst.BloquearTrafego && inst.ProxyAtual != null &&
                                string.Equals(inst.ProxyAtual.Chave, px.Chave, StringComparison.OrdinalIgnoreCase))
                            {
                                temClienteBloqueadoNoProxy = true;
                                break;
                            }
                        }

                        long ultimoOk;
                        if (!temClienteBloqueadoNoProxy &&
                            _proxiesSaudaveisEm.TryGetValue(px.Chave, out ultimoOk) &&
                            Kernel32.TickMs() - ultimoOk < intervaloMs)
                            continue;

                        bool ok = false;
                        string erro = "";
                        for (int tentativa = 0; tentativa < 2; tentativa++)
                        {
                            bool falhou = false;
                            try
                            {
                                await TesteProxy.TestarHandshakeAsync(px, 6000).ConfigureAwait(false);
                                ok = true;
                                break;
                            }
                            catch (Exception ex)
                            {
                                erro = ex.Message;
                                falhou = true;
                            }
                            if (falhou && tentativa == 0)
                                await Task.Delay(1500).ConfigureAwait(false);
                        }

                        if (ok)
                        {
                            _proxiesSaudaveisEm[px.Chave] = Kernel32.TickMs();
                            _falhasSaude[px.Chave] = 0;
                            long dummy;
                            _proxiesCaidosAte.TryRemove(px.Chave, out dummy);
                            DesbloquearClientesDoProxy(px.Chave);
                        }
                        else
                        {
                            int falhas = _falhasSaude.AddOrUpdate(px.Chave, 1, delegate(string k, int atual) { return atual + 1; });
                            bool jaEstavaOffline = ProxyEstaOffline(px.Chave);

                            // No modo sem fechar, exige 2 ciclos consecutivos de falha antes de pausar por sondagem,
                            // evitando falso positivo por oscilação curta enquanto conexões de jogo estão ativas.
                            if (!_cfg.FecharSeFalharOuCair && !jaEstavaOffline && falhas < 2)
                                continue;

                            MarcarProxyCaido(px.Chave);
                            BloquearClientesDoProxy(px.Chave, "Proxy offline: " + erro, _cfg.FecharSeFalharOuCair);
                            if (!jaEstavaOffline)
                                _log("Erro", "Monitor de saúde: proxy " + px.Chave + " caiu (" + erro + ").");
                            if (_cfg.FecharSeFalharOuCair)
                            {
                                FecharClientesDoProxy(px.Chave, "Proxy caiu: " + erro);
                            }
                            else if (!jaEstavaOffline)
                            {
                                Avisar();
                            }
                        }
                    }

                    // Se algum cliente abriu enquanto o proxy estava fora do ar (sem proxy atribuído), tenta reatribuir quando voltar
                    for (int i = 0; i < raizesSemProxy.Count; i++)
                    {
                        uint pidRaiz = raizesSemProxy[i].Key;
                        List<ProxyCfg> candidatos = raizesSemProxy[i].Value;
                        for (int j = 0; j < candidatos.Count; j++)
                        {
                            var px = candidatos[j];
                            try
                            {
                                await TesteProxy.TestarHandshakeAsync(px, 4500).ConfigureAwait(false);
                                _proxiesSaudaveisEm[px.Chave] = Kernel32.TickMs();
                                long dummy;
                                _proxiesCaidosAte.TryRemove(px.Chave, out dummy);
                                AtribuirProxyEDesbloquearRaiz(pidRaiz, px);
                                break;
                            }
                            catch { }
                        }
                    }
                }
                catch { }
                finally
                {
                    Volatile.Write(ref _checandoSaude, 0);
                }
            });
        }

        private void BloquearClientesDoProxy(string chaveProxy, string motivo = null, bool cancelarAtivas = true)
        {
            lock (_trava)
            {
                foreach (var inst in _motor.Instancias)
                {
                    if (inst.Viva && inst.ProxyAtual != null &&
                        string.Equals(inst.ProxyAtual.Chave, chaveProxy, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrEmpty(motivo))
                            inst.UltimoErro = motivo;
                        if (!inst.BloquearTrafego)
                            _motor.BloquearInstancia(inst.Pid, cancelarAtivas);
                    }
                }
            }
        }

        private void DesbloquearClientesDoProxy(string chaveProxy)
        {
            var liberados = new Dictionary<uint, string>();
            lock (_trava)
            {
                foreach (var inst in _motor.Instancias)
                {
                    if (inst.Viva && inst.BloquearTrafego && inst.ProxyAtual != null &&
                        string.Equals(inst.ProxyAtual.Chave, chaveProxy, StringComparison.OrdinalIgnoreCase))
                    {
                        if (_motor.DesbloquearInstancia(inst.Pid) && !liberados.ContainsKey(inst.PidRaiz))
                            liberados[inst.PidRaiz] = inst.NomeExeRaiz ?? inst.NomeExe;
                    }
                }
            }

            if (liberados.Count > 0)
            {
                foreach (var kv in liberados)
                {
                    _log("Info", string.Format("Proxy {0} voltou online -> tráfego de {1} (PID {2}) liberado pelo proxy.",
                        chaveProxy, kv.Value, kv.Key));
                }
                Avisar();
            }
        }

        private void AtribuirProxyEDesbloquearRaiz(uint pidRaiz, ProxyCfg proxy)
        {
            string nomeExe = null;
            lock (_trava)
            {
                foreach (var inst in _motor.Instancias)
                {
                    if (inst.Viva && inst.PidRaiz == pidRaiz)
                    {
                        if (_motor.DesbloquearInstancia(inst.Pid, proxy) && nomeExe == null)
                            nomeExe = inst.NomeExeRaiz ?? inst.NomeExe;
                    }
                }
            }

            if (nomeExe != null)
            {
                _log("Info", string.Format("Proxy {0} disponível -> {1} (PID {2}) vinculado e liberado.",
                    proxy.Chave, nomeExe, pidRaiz));
                Avisar();
            }
        }

        private void FecharClientesDoProxy(string chaveProxy, string motivo)
        {
            List<uint> raizesParaFechar;
            lock (_trava)
            {
                raizesParaFechar = _motor.Instancias
                    .Where(i => i.Viva && i.ProxyAtual != null && string.Equals(i.ProxyAtual.Chave, chaveProxy, StringComparison.OrdinalIgnoreCase))
                    .Select(i => i.PidRaiz)
                    .Distinct()
                    .ToList();
            }
            for (int i = 0; i < raizesParaFechar.Count; i++)
            {
                FecharArvore(raizesParaFechar[i], motivo);
            }
        }

        private void MarcarProxyCaido(string chave)
        {
            _proxiesCaidosAte[chave] = Kernel32.TickMs() + CooldownProxyCaidoMs;
            long dummy;
            _proxiesSaudaveisEm.TryRemove(chave, out dummy);
        }

        // Deve ser chamado dentro de lock(_trava)
        private ProxyCfg EscolherProxyBloqueado(string nomeExe)
        {
            RegraCompilada regra;
            if (!_regrasPorExe.TryGetValue(nomeExe, out regra) || regra.Proxies.Count == 0)
                return null;

            long agora = Kernel32.TickMs();
            var disponiveis = new List<ProxyCfg>();
            for (int i = 0; i < regra.Proxies.Count; i++)
            {
                var p = regra.Proxies[i];
                long ate;
                if (!_proxiesCaidosAte.TryGetValue(p.Chave, out ate) || agora >= ate)
                    disponiveis.Add(p);
            }

            if (disponiveis.Count == 0)
                return null;

            // Conta quantos processos raiz vivos deste .exe estão usando cada proxy atualmente
            var usoNesteExe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var inst in _motor.Instancias)
            {
                if (!inst.Viva || inst.Pid != inst.PidRaiz || inst.ProxyAtual == null) continue;
                if (!string.Equals(inst.NomeExeRaiz ?? inst.NomeExe, regra.Processo, StringComparison.OrdinalIgnoreCase)) continue;
                int cnt;
                usoNesteExe.TryGetValue(inst.ProxyAtual.Chave, out cnt);
                usoNesteExe[inst.ProxyAtual.Chave] = cnt + 1;
            }

            string modo = regra.Modo ?? "DistribuirRepetindo";

            if (string.Equals(modo, "MesmoPorExe", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var inst in _motor.Instancias)
                {
                    if (inst.Viva && inst.Pid == inst.PidRaiz &&
                        string.Equals(inst.NomeExeRaiz ?? inst.NomeExe, regra.Processo, StringComparison.OrdinalIgnoreCase) &&
                        inst.ProxyAtual != null)
                    {
                        bool aindaDisponivel = disponiveis.Any(d => string.Equals(d.Chave, inst.ProxyAtual.Chave, StringComparison.OrdinalIgnoreCase));
                        if (aindaDisponivel)
                        {
                            _ultimoUsoProxy[inst.ProxyAtual.Chave] = agora;
                            return inst.ProxyAtual;
                        }
                    }
                }
            }
            else if (string.Equals(modo, "Exclusivo", StringComparison.OrdinalIgnoreCase))
            {
                var livres = disponiveis.Where(p =>
                {
                    int cnt;
                    return !usoNesteExe.TryGetValue(p.Chave, out cnt) || cnt == 0;
                }).ToList();
                if (livres.Count == 0) return null;
                disponiveis = livres;
            }

            // Escolhe o proxy com menor uso neste .exe (em empate, usado há mais tempo):
            // - Com 1 proxy e 3 clientes: os 3 pegam esse 1 proxy (no modo DistribuirRepetindo ou MesmoPorExe).
            // - Com 3 proxies e 3 clientes: cada um pega um dos 3 proxies diferentes!
            ProxyCfg escolhido = disponiveis[0];
            int melhorUso = int.MaxValue;
            long melhorTempo = long.MaxValue;

            for (int i = 0; i < disponiveis.Count; i++)
            {
                var p = disponiveis[i];
                int cnt;
                usoNesteExe.TryGetValue(p.Chave, out cnt);
                long tempo;
                _ultimoUsoProxy.TryGetValue(p.Chave, out tempo);

                if (cnt < melhorUso || (cnt == melhorUso && tempo < melhorTempo))
                {
                    escolhido = p;
                    melhorUso = cnt;
                    melhorTempo = tempo;
                }
            }

            _ultimoUsoProxy[escolhido.Chave] = agora;
            return escolhido;
        }

        private bool EhClienteAlvo(string nome)
        {
            if (string.IsNullOrEmpty(nome)) return false;
            return _regrasPorExe.ContainsKey(nome);
        }

        private void AgendarMatarRaiz(uint pid, string motivo)
        {
            if (_pidsFechando.Contains(pid)) return;
            _pidsFechando.Add(pid);
            _motor.BloquearInstancia(pid);
            Task.Run(delegate()
            {
                MatarProcessoForcado(pid, motivo);
                _motor.Soltar(pid, false);
                lock (_trava) { _pidsFechando.Remove(pid); }
                Kernel32.EnxugarMemoria();
                Avisar();
            });
        }

        public void FecharCliente(uint pidRaiz)
        {
            FecharArvore(pidRaiz, "Fechado manualmente pelo usuário");
        }

        private void FecharArvore(uint pidRaiz, string motivo)
        {
            List<uint> pidsParaMatar;
            lock (_trava)
            {
                if (_pidsFechando.Contains(pidRaiz)) return;
                _pidsFechando.Add(pidRaiz);

                pidsParaMatar = _motor.Instancias
                    .Where(i => i.PidRaiz == pidRaiz)
                    .Select(i => i.Pid)
                    .ToList();

                if (!pidsParaMatar.Contains(pidRaiz))
                    pidsParaMatar.Add(pidRaiz);

                for (int i = 0; i < pidsParaMatar.Count; i++)
                {
                    _motor.BloquearInstancia(pidsParaMatar[i]);
                }
            }

            Task.Run(delegate()
            {
                for (int i = 0; i < pidsParaMatar.Count; i++)
                {
                    MatarProcessoForcado(pidsParaMatar[i], motivo);
                    _motor.Soltar(pidsParaMatar[i], false);
                }
                lock (_trava) { _pidsFechando.Remove(pidRaiz); }
                Kernel32.EnxugarMemoria();
                Avisar();
            });
            Avisar();
        }

        private void MatarProcessoForcado(uint pid, string motivo)
        {
            try
            {
                Process proc = Process.GetProcessById((int)pid);
                if (!proc.HasExited)
                {
                    proc.Kill();
                    proc.WaitForExit(300);
                }
            }
            catch { }

            try
            {
                Process check = Process.GetProcessById((int)pid);
                if (!check.HasExited)
                {
                    var psi = new ProcessStartInfo("taskkill", "/F /T /PID " + pid)
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    using (var tk = Process.Start(psi))
                    {
                        if (tk != null) tk.WaitForExit(1500);
                    }
                }
            }
            catch { }
        }

        public List<ClienteResumo> ObterClientesAtivos()
        {
            var mapa = new Dictionary<uint, ClienteResumo>();
            foreach (var inst in _motor.Instancias)
            {
                ClienteResumo r;
                if (!mapa.TryGetValue(inst.PidRaiz, out r))
                {
                    r = new ClienteResumo
                    {
                        PidRaiz = inst.PidRaiz,
                        NomeExe = inst.NomeExe + (inst.Pid != inst.PidRaiz ? " (filho)" : ""),
                        ProxyChave = inst.ProxyAtual != null ? inst.ProxyAtual.Chave : "-",
                        JaEstavaAberto = inst.JaEstavaAberto,
                        Status = inst.BloquearTrafego
                            ? (inst.ProxyAtual == null ? "Bloqueado (sem proxy)" : "Pausado (proxy offline)")
                            : (ProxyEstaOffline(inst.ProxyAtual != null ? inst.ProxyAtual.Chave : "") ? "Caindo/Offline" : "Protegido")
                    };
                    mapa[inst.PidRaiz] = r;
                }
                if (inst.Pid == inst.PidRaiz)
                {
                    r.NomeExe = inst.NomeExe;
                    r.JaEstavaAberto = inst.JaEstavaAberto;
                }
                r.ConexoesAtivas += inst.ConexoesAtivas;
                r.Falhas += inst.Falhas;
                if (!string.IsNullOrEmpty(inst.UltimoErro))
                    r.Status = "Erro: " + inst.UltimoErro;
            }
            return mapa.Values.OrderBy(c => c.PidRaiz).ToList();
        }

        private void Avisar()
        {
            Action cb = Mudou;
            if (cb != null)
            {
                try { cb(); } catch { }
            }
        }

        public void Dispose()
        {
            _timerSaude.Dispose();
            _vigia.Nasceu -= AoNascer;
            _vigia.Morreu -= AoMorrer;
            _motor.AoFalharProxy -= AoFalharProxyNoMotor;
            _motor.AoUpstreamEncerrar -= AoUpstreamEncerrarNoMotor;
            _motor.AoConfirmarProxySaudavel -= AoConfirmarProxySaudavelNoMotor;
            _vigia.Dispose();

            var raizes = _motor.Instancias.Select(i => i.PidRaiz).Distinct().ToList();
            for (int i = 0; i < raizes.Count; i++)
            {
                MatarProcessoForcado(raizes[i], "GProxy encerrando");
            }
        }
    }
}
