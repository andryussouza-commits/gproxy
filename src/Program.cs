using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using GProxy.Motor;
using GProxy.Servicos;

namespace GProxy
{
    internal static class Program
    {
        public const string Versao = "1.0.2";

        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool argMinimizado = args != null && Array.Exists(args, a => string.Equals(a, "--minimizado", StringComparison.OrdinalIgnoreCase));

            bool primeiro;
            using (var unico = new Mutex(true, @"Global\GProxy-unico", out primeiro))
            {
                if (!primeiro)
                {
                    if (!argMinimizado)
                        MessageBox.Show("O GProxy já está aberto neste PC.", "GProxy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                var log = new Telemetria(Path.Combine(Configuracao.PastaDoExe, "GProxy.log"));
                log.Registrar("Info", "GProxy v" + Versao + " iniciado.");

                Configuracao cfg;
                try
                {
                    cfg = Configuracao.Carregar();
                    cfg.Salvar();
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Erro ao ler/salvar GProxy.json:\n\n" + ex.Message, "GProxy", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                MotorProxy motor = null;
                Controlador controlador = null;
                try
                {
                    NativoWinDivert.Preparar();

                    string erroStartup;
                    if (cfg.IniciarComWindows)
                    {
                        if (!InicializacaoWindows.Sincronizar(true, true, out erroStartup))
                            log.Registrar("Aviso", "Não foi possível registrar inicialização com Windows: " + erroStartup);
                    }

                    motor = new MotorProxy(log.Registrar);
                    var vigia = new VigiaProcessos();
                    controlador = new Controlador(cfg, motor, log, vigia);

                    Application.Run(new MainForm(cfg, controlador, log, argMinimizado));
                }
                catch (Exception ex)
                {
                    string dica = "";
                    var w = ex as Win32Exception;
                    if (w != null)
                    {
                        if (w.NativeErrorCode == 5) dica = "\n\nExecute o GProxy como administrador.";
                        else if (w.NativeErrorCode == 577 || w.NativeErrorCode == 1275) dica = "\n\nO Windows/Antivírus bloqueou o driver WinDivert.";
                    }
                    MessageBox.Show("Não foi possível iniciar o motor de rede:\n\n" + ex.Message + dica, "GProxy", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                finally
                {
                    if (controlador != null) controlador.Dispose();
                    if (motor != null) motor.Dispose();
                }
            }
        }
    }
}
