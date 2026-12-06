using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace GProxy.Servicos
{
    internal sealed class RegraExeCfg
    {
        public string Processo { get; set; }
        // "DistribuirRepetindo", "MesmoPorExe", "Exclusivo"
        public string Modo { get; set; }
        public List<string> Proxies { get; set; }

        public RegraExeCfg()
        {
            Processo = "Ragexe.exe";
            Modo = "DistribuirRepetindo";
            Proxies = new List<string>();
        }
    }

    internal sealed class Configuracao
    {
        // Campos legados mantidos apenas para migração automática de GProxy.json antigo
        public string ModoAtribuicao { get; set; }
        public List<string> Processos { get; set; }
        public List<string> Proxies { get; set; }

        public bool FecharSeFalharOuCair { get; set; }
        public bool VincularClientesJaAbertos { get; set; }
        public bool MonitorarSaude { get; set; }
        public int IntervaloSaudeSeg { get; set; }
        public bool IniciarMinimizado { get; set; }
        public bool IniciarComWindows { get; set; }
        public List<RegraExeCfg> Regras { get; set; }

        public Configuracao()
        {
            FecharSeFalharOuCair = true;
            VincularClientesJaAbertos = true;
            MonitorarSaude = true;
            IntervaloSaudeSeg = 8;
            IniciarMinimizado = false;
            IniciarComWindows = true;
            Regras = new List<RegraExeCfg>();
        }

        public static string PastaDoExe
        {
            get { return AppDomain.CurrentDomain.BaseDirectory; }
        }

        public static string Caminho
        {
            get { return Path.Combine(PastaDoExe, "GProxy.json"); }
        }

        public static string NormalizarProcesso(string nome)
        {
            if (string.IsNullOrWhiteSpace(nome)) return "";
            nome = Path.GetFileName(nome.Trim());
            if (nome.Length == 0) return "";
            if (!nome.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                nome += ".exe";
            return nome;
        }

        public static Configuracao Carregar()
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024 };
            Configuracao cfg = null;
            if (File.Exists(Caminho))
            {
                try
                {
                    string json = File.ReadAllText(Caminho);
                    cfg = serializer.Deserialize<Configuracao>(json);
                }
                catch
                {
                    try { File.Copy(Caminho, Caminho + ".bak", true); } catch { }
                }
            }
            if (cfg == null) cfg = new Configuracao();
            if (cfg.Regras == null) cfg.Regras = new List<RegraExeCfg>();

            // Migra formato antigo (Processos + Proxies globais) para Regras individuais
            if (cfg.Regras.Count == 0 && cfg.Processos != null && cfg.Processos.Count > 0)
            {
                string modoLegado = string.IsNullOrWhiteSpace(cfg.ModoAtribuicao) ? "DistribuirRepetindo" : cfg.ModoAtribuicao;
                var proxiesLegados = cfg.Proxies ?? new List<string>();
                for (int i = 0; i < cfg.Processos.Count; i++)
                {
                    string proc = NormalizarProcesso(cfg.Processos[i]);
                    if (proc.Length == 0) continue;
                    cfg.Regras.Add(new RegraExeCfg
                    {
                        Processo = proc,
                        Modo = modoLegado,
                        Proxies = new List<string>(proxiesLegados)
                    });
                }
            }

            // Garante ao menos uma regra padrão
            if (cfg.Regras.Count == 0)
            {
                cfg.Regras.Add(new RegraExeCfg
                {
                    Processo = "Ragexe.exe",
                    Modo = "DistribuirRepetindo",
                    Proxies = cfg.Proxies != null ? new List<string>(cfg.Proxies) : new List<string>()
                });
            }

            // Normaliza todas as regras
            for (int i = 0; i < cfg.Regras.Count; i++)
            {
                var r = cfg.Regras[i];
                r.Processo = NormalizarProcesso(r.Processo);
                if (string.IsNullOrWhiteSpace(r.Modo)) r.Modo = "DistribuirRepetindo";
                if (r.Proxies == null) r.Proxies = new List<string>();
            }
            cfg.Regras.RemoveAll(r => r.Processo.Length == 0);

            // Limpa campos legados após migrar
            cfg.Processos = null;
            cfg.Proxies = null;
            cfg.ModoAtribuicao = null;

            if (cfg.IntervaloSaudeSeg < 3) cfg.IntervaloSaudeSeg = 3;
            return cfg;
        }

        public void Salvar()
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024 };
            string json = FormatarJson(serializer.Serialize(this));
            string tmp = Caminho + ".tmp";
            File.WriteAllText(tmp, json);
            if (File.Exists(Caminho))
                File.Replace(tmp, Caminho, null);
            else
                File.Move(tmp, Caminho);
        }

        private static string FormatarJson(string json)
        {
            var sb = new System.Text.StringBuilder(json.Length * 2);
            bool emString = false;
            bool escape = false;
            int indent = 0;
            for (int i = 0; i < json.Length; i++)
            {
                char ch = json[i];
                if (escape)
                {
                    sb.Append(ch);
                    escape = false;
                    continue;
                }
                if (ch == '\\' && emString)
                {
                    sb.Append(ch);
                    escape = true;
                    continue;
                }
                if (ch == '"')
                {
                    emString = !emString;
                    sb.Append(ch);
                    continue;
                }
                if (emString)
                {
                    sb.Append(ch);
                    continue;
                }
                if (ch == '{' || ch == '[')
                {
                    sb.Append(ch);
                    sb.Append(Environment.NewLine);
                    indent++;
                    sb.Append(' ', indent * 2);
                }
                else if (ch == '}' || ch == ']')
                {
                    sb.Append(Environment.NewLine);
                    indent = Math.Max(0, indent - 1);
                    sb.Append(' ', indent * 2);
                    sb.Append(ch);
                }
                else if (ch == ',')
                {
                    sb.Append(ch);
                    sb.Append(Environment.NewLine);
                    sb.Append(' ', indent * 2);
                }
                else if (ch == ':')
                {
                    sb.Append(": ");
                }
                else if (!char.IsWhiteSpace(ch))
                {
                    sb.Append(ch);
                }
            }
            return sb.ToString();
        }
    }
}
