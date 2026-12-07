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

            MainWindow = new MainWindow();
            MainWindow.Show();
        }
    }
}
