using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using GProxy.Interop;

namespace GProxy.Servicos
{
    internal static class NativoWinDivert
    {
        public static string Pasta
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "GProxy",
                    "WinDivert-2.2.2");
            }
        }

        public static void Preparar()
        {
            Directory.CreateDirectory(Pasta);
            Extrair("WinDivert.dll");
            Extrair("WinDivert64.sys");

            Kernel32.SetDllDirectoryW(Pasta);
            IntPtr mod = Kernel32.LoadLibraryW(Path.Combine(Pasta, "WinDivert.dll"));
            if (mod == IntPtr.Zero)
            {
                throw new InvalidOperationException("Não foi possível carregar WinDivert.dll de " + Pasta);
            }
        }

        private static void Extrair(string nome)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream recurso = asm.GetManifestResourceStream("nativo." + nome))
            {
                if (recurso == null)
                    throw new InvalidOperationException(nome + " não está embutido no executável.");

                byte[] conteudo = new byte[recurso.Length];
                int lidos = 0;
                while (lidos < conteudo.Length)
                {
                    int n = recurso.Read(conteudo, lidos, conteudo.Length - lidos);
                    if (n == 0) break;
                    lidos += n;
                }

                string destino = Path.Combine(Pasta, nome);
                if (File.Exists(destino))
                {
                    using (var sha = SHA256.Create())
                    {
                        byte[] h1 = sha.ComputeHash(File.ReadAllBytes(destino));
                        byte[] h2 = sha.ComputeHash(conteudo);
                        if (Iguais(h1, h2)) return;
                    }
                }

                try { File.WriteAllBytes(destino, conteudo); }
                catch (IOException)
                {
                    if (!File.Exists(destino)) throw;
                }
            }
        }

        private static bool Iguais(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }
    }
}
