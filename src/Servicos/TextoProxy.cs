using System;
using GProxy.Modelos;

namespace GProxy.Servicos
{
    internal static class TextoProxy
    {
        public static bool TentarLer(string texto, out ProxyCfg proxy, out string erro)
        {
            proxy = null;
            erro = "";
            texto = texto == null ? "" : texto.Trim();
            if (texto.Length == 0 || texto.StartsWith("#") || texto.StartsWith("//"))
            {
                erro = "linha vazia ou comentário";
                return false;
            }

            int idxEsquema = texto.IndexOf("://", StringComparison.Ordinal);
            if (idxEsquema >= 0)
            {
                string esquema = texto.Substring(0, idxEsquema).ToLowerInvariant();
                if (esquema == "http" || esquema == "https")
                {
                    erro = "proxy HTTP não serve, precisa ser SOCKS5";
                    return false;
                }
                texto = texto.Substring(idxEsquema + 3);
            }

            string usuario = null, senha = null;
            string hostPorta;
            int idxArroba = texto.LastIndexOf('@');
            if (idxArroba >= 0)
            {
                string credenciais = texto.Substring(0, idxArroba);
                hostPorta = texto.Substring(idxArroba + 1);
                int idxDoisPontos = credenciais.IndexOf(':');
                usuario = idxDoisPontos >= 0 ? credenciais.Substring(0, idxDoisPontos) : credenciais;
                senha = idxDoisPontos >= 0 ? credenciais.Substring(idxDoisPontos + 1) : "";
                if (hostPorta.Split(':').Length != 2)
                {
                    erro = "formato não reconhecido";
                    return false;
                }
            }
            else
            {
                string[] partes = texto.Split(new[] { ':' }, 4);
                if (partes.Length == 3)
                {
                    erro = "faltou a senha (host:porta:usuario:senha)";
                    return false;
                }
                hostPorta = partes[0] + ":" + (partes.Length > 1 ? partes[1] : "");
                if (partes.Length == 4)
                {
                    usuario = partes[2];
                    senha = partes[3];
                }
            }

            string[] hp = hostPorta.Split(':');
            if (hp.Length != 2 || hp[0].Length == 0)
            {
                erro = "formato não reconhecido";
                return false;
            }
            int porta;
            if (!int.TryParse(hp[1], out porta) || porta < 1 || porta > 65535)
            {
                erro = "porta inválida";
                return false;
            }

            proxy = new ProxyCfg(hp[0], porta, string.IsNullOrEmpty(usuario) ? null : usuario, senha);
            return true;
        }
    }
}
