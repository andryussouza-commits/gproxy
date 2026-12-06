using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;

namespace GProxy.Servicos
{
    internal static class InicializacaoWindows
    {
        private const string NomeTarefa = "GProxy";

        public static bool Sincronizar(bool ativar, bool iniciarMinimizado, out string erro)
        {
            erro = "";
            string tempXml = null;
            try
            {
                if (ativar)
                {
                    string exe = Application.ExecutablePath;
                    string userSid = "";
                    try
                    {
                        using (var id = WindowsIdentity.GetCurrent())
                        {
                            if (id != null && id.User != null)
                                userSid = id.User.Value;
                        }
                    }
                    catch { }

                    string userTag = string.IsNullOrEmpty(userSid)
                        ? ""
                        : "      <UserId>" + SecurityElement.Escape(userSid) + "</UserId>\r\n";

                    string argsXml = iniciarMinimizado
                        ? "      <Arguments>--minimizado</Arguments>\r\n"
                        : "";

                    string xml =
                        "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                        "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                        "  <Principals>\r\n" +
                        "    <Principal id=\"Author\">\r\n" +
                        userTag +
                        "      <LogonType>InteractiveToken</LogonType>\r\n" +
                        "      <RunLevel>HighestAvailable</RunLevel>\r\n" +
                        "    </Principal>\r\n" +
                        "  </Principals>\r\n" +
                        "  <Settings>\r\n" +
                        "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                        "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                        "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                        "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
                        "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
                        "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
                        "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
                        "    <Enabled>true</Enabled>\r\n" +
                        "    <Hidden>false</Hidden>\r\n" +
                        "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                        "    <Priority>7</Priority>\r\n" +
                        "  </Settings>\r\n" +
                        "  <Triggers>\r\n" +
                        "    <LogonTrigger>\r\n" +
                        "      <Enabled>true</Enabled>\r\n" +
                        "    </LogonTrigger>\r\n" +
                        "  </Triggers>\r\n" +
                        "  <Actions Context=\"Author\">\r\n" +
                        "    <Exec>\r\n" +
                        "      <Command>\"" + SecurityElement.Escape(exe) + "\"</Command>\r\n" +
                        argsXml +
                        "    </Exec>\r\n" +
                        "  </Actions>\r\n" +
                        "</Task>\r\n";

                    tempXml = Path.Combine(Path.GetTempPath(), "GProxy_task_" + Guid.NewGuid().ToString("N") + ".xml");
                    File.WriteAllText(tempXml, xml, Encoding.Unicode);

                    string args = string.Format("/Create /TN \"{0}\" /XML \"{1}\" /F", NomeTarefa, tempXml);
                    int code;
                    string saida = ExecutarSchtasks(args, out code);
                    if (code != 0)
                    {
                        erro = string.IsNullOrWhiteSpace(saida) ? "Código " + code : saida.Trim();
                        return false;
                    }
                    return true;
                }
                else
                {
                    int code;
                    string saida = ExecutarSchtasks("/Delete /TN \"" + NomeTarefa + "\" /F", out code);
                    // Código 1 significa que a tarefa já não existia — tudo ok
                    if (code != 0 && code != 1)
                    {
                        erro = string.IsNullOrWhiteSpace(saida) ? "Código " + code : saida.Trim();
                        return false;
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                erro = ex.Message;
                return false;
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempXml))
                {
                    try { if (File.Exists(tempXml)) File.Delete(tempXml); } catch { }
                }
            }
        }

        public static bool TarefaExiste()
        {
            try
            {
                int code;
                ExecutarSchtasks("/Query /TN \"" + NomeTarefa + "\"", out code);
                return code == 0;
            }
            catch
            {
                return false;
            }
        }

        private static string ExecutarSchtasks(string argumentos, out int exitCode)
        {
            var psi = new ProcessStartInfo("schtasks.exe", argumentos)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using (var p = Process.Start(psi))
            {
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                p.WaitForExit(5000);
                exitCode = p.ExitCode;
                return string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            }
        }
    }
}
