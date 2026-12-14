using System;
using System.Linq;
using System.Security.Principal;
using System.Windows;

namespace StraznikPracowni
{
    public partial class App : Application
    {
        public const string AppName = "Strażnik Pracowni";

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // Manifest wymusza UAC, ale sprawdzamy jeszcze raz (np. gdy UAC jest wyłączony).
            var principal = new WindowsPrincipal(WindowsIdentity.GetCurrent());
            if (!principal.IsInRole(WindowsBuiltInRole.Administrator))
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                MessageDialog.Show(null, DialogKind.Warning, "Brak uprawnień",
                    "Program wymaga uprawnień administratora. Uruchom go ponownie jako administrator.");
                Shutdown();
                return;
            }

            // Instalacja / usunięcie agenta na komputerze ucznia (pliki .cmd z folderu instalatora).
            bool install = HasArg(e, "/install"), uninstall = HasArg(e, "/uninstall");
            if (install || uninstall)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                bool quiet = HasArg(e, "/quiet");
                int code = 0;
                try
                {
                    string message = install ? AgentInstaller.Install() : AgentInstaller.Uninstall();
                    if (!quiet) MessageDialog.Show(null, DialogKind.Info, install ? "Agent zainstalowany" : "Agent usunięty", message);
                }
                catch (Exception ex)
                {
                    code = 1;
                    AgentLog.Write((install ? "Instalacja" : "Odinstalowanie") + " nieudane: " + ex.Message);
                    if (!quiet) MessageDialog.Show(null, DialogKind.Error, install ? "Instalacja nieudana" : "Usuwanie nieudane", ex.Message);
                }
                Shutdown(code);
                return;
            }

            // Plik pobrany z linku nauczyciela (z dopisanym kluczem konsoli) – okno instalacji agenta.
            if (e.Args.Length == 0 && AgentPackage.EmbeddedConsoleCert() != null)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                new AgentSetupWindow().ShowDialog();
                Shutdown();
                return;
            }

            MainWindow = new MainWindow();
            MainWindow.Show();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            // Link do instalatora działa tylko przy otwartym programie – sprzątamy regułę zapory.
            if (AgentDownloadServer.IsRunning) AgentDownloadServer.Stop();
            PilotPage.Shutdown();
            base.OnExit(e);
        }

        private static bool HasArg(StartupEventArgs e, string arg) =>
            e.Args.Any(a => a.Equals(arg, StringComparison.OrdinalIgnoreCase));
    }
}
