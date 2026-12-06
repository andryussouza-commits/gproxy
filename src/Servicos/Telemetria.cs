using System;
using System.Collections.Generic;
using System.IO;

namespace GProxy.Servicos
{
    internal sealed class Telemetria
    {
        private const int MaxMemoria = 150;
        private readonly object _trava = new object();
        private readonly string _arquivo;
        private readonly LinkedList<string> _linhas = new LinkedList<string>();

        public event Action<string> NovaLinha;

        public Telemetria(string arquivo)
        {
            _arquivo = arquivo;
            Girar();
        }

        private void Girar()
        {
            try
            {
                if (File.Exists(_arquivo) && new FileInfo(_arquivo).Length > 2 * 1024 * 1024)
                    File.Copy(_arquivo, _arquivo + ".antigo", true);
                if (File.Exists(_arquivo) && new FileInfo(_arquivo).Length > 2 * 1024 * 1024)
                    File.WriteAllText(_arquivo, "");
            }
            catch { }
        }

        public void Registrar(string nivel, string mensagem)
        {
            string linha = string.Format("{0:HH:mm:ss} [{1}] {2}", DateTime.Now, nivel, mensagem);
            lock (_trava)
            {
                _linhas.AddLast(linha);
                while (_linhas.Count > MaxMemoria)
                    _linhas.RemoveFirst();

                try
                {
                    File.AppendAllText(_arquivo, linha + Environment.NewLine);
                }
                catch { }
            }

            Action<string> cb = NovaLinha;
            if (cb != null)
            {
                try { cb(linha); } catch { }
            }
        }

        public string[] ObterLinhas()
        {
            lock (_trava)
            {
                var arr = new string[_linhas.Count];
                _linhas.CopyTo(arr, 0);
                return arr;
            }
        }
    }
}
