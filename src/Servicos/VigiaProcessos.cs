using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using GProxy.Interop;

namespace GProxy.Servicos
{
    internal sealed class InfoProcesso
    {
        public uint Pid { get; private set; }
        public uint Pai { get; private set; }
        public string Nome { get; private set; }

        public InfoProcesso(uint pid, uint pai, string nome)
        {
            Pid = pid;
            Pai = pai;
            Nome = nome;
        }
    }

    internal sealed class VigiaProcessos : IDisposable
    {
        private const int IntervaloMs = 250;

        private readonly Thread _thread;
        private volatile bool _executando = true;
        private Dictionary<uint, InfoProcesso> _atuais;

        public event Action<InfoProcesso> Nasceu;
        public event Action<uint> Morreu;

        public VigiaProcessos()
        {
            _atuais = Fotografar();
            _thread = new Thread(Loop) { IsBackground = true, Name = "VigiaProcessos" };
        }

        public ICollection<InfoProcesso> Iniciais { get { return _atuais.Values; } }

        public void Iniciar()
        {
            _thread.Start();
        }

        public bool Existe(uint pid)
        {
            var snap = _atuais;
            return snap.ContainsKey(pid);
        }

        private void Loop()
        {
            while (_executando)
            {
                Thread.Sleep(IntervaloMs);
                if (!_executando) break;

                Dictionary<uint, InfoProcesso> novos;
                try { novos = Fotografar(); }
                catch { continue; }

                var antigos = _atuais;
                _atuais = novos;

                List<InfoProcesso> nascidos = null;
                foreach (var kv in novos)
                {
                    if (!antigos.ContainsKey(kv.Key))
                    {
                        if (nascidos == null) nascidos = new List<InfoProcesso>(4);
                        nascidos.Add(kv.Value);
                    }
                }

                if (nascidos != null)
                {
                    var ordenados = nascidos.Count == 1 ? (IEnumerable<InfoProcesso>)nascidos : OrdenarPaisPrimeiro(nascidos);
                    foreach (var p in ordenados)
                    {
                        Action<InfoProcesso> cb = Nasceu;
                        if (cb != null)
                        {
                            try { cb(p); } catch { }
                        }
                    }
                }

                foreach (uint pid in antigos.Keys)
                {
                    if (!novos.ContainsKey(pid))
                    {
                        Action<uint> cb = Morreu;
                        if (cb != null)
                        {
                            try { cb(pid); } catch { }
                        }
                    }
                }
            }
        }

        public static IEnumerable<InfoProcesso> OrdenarPaisPrimeiro(List<InfoProcesso> lista)
        {
            var pids = new HashSet<uint>(lista.Select(p => p.Pid));
            var emitidos = new HashSet<uint>();
            var restantes = new List<InfoProcesso>(lista);
            while (restantes.Count > 0)
            {
                var rodada = restantes.Where(p => !pids.Contains(p.Pai) || emitidos.Contains(p.Pai) || p.Pai == p.Pid).ToList();
                if (rodada.Count == 0) rodada = new List<InfoProcesso>(restantes);
                for (int i = 0; i < rodada.Count; i++)
                {
                    var p = rodada[i];
                    emitidos.Add(p.Pid);
                    restantes.Remove(p);
                    yield return p;
                }
            }
        }

        public static Dictionary<uint, InfoProcesso> Fotografar()
        {
            var resultado = new Dictionary<uint, InfoProcesso>(256);
            IntPtr snap = Kernel32.CreateToolhelp32Snapshot(Kernel32.TH32CS_SNAPPROCESS, 0);
            if (snap == new IntPtr(-1))
                throw new InvalidOperationException("CreateToolhelp32Snapshot falhou: " + Marshal.GetLastWin32Error());
            try
            {
                var entrada = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf(typeof(ProcessEntry32)) };
                if (!Kernel32.Process32FirstW(snap, ref entrada)) return resultado;
                do
                {
                    resultado[entrada.th32ProcessID] = new InfoProcesso(entrada.th32ProcessID, entrada.th32ParentProcessID, entrada.szExeFile);
                } while (Kernel32.Process32NextW(snap, ref entrada));
            }
            finally
            {
                Kernel32.CloseHandle(snap);
            }
            return resultado;
        }

        public void Dispose()
        {
            _executando = false;
            if (_thread.IsAlive) _thread.Join(1000);
        }
    }
}
