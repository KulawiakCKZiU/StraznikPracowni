using System;
using System.Windows;
using System.Windows.Input;

namespace StraznikPracowni
{
    /// <summary>Okno pobranego instalatora agenta (plik z dopisanym kluczem nauczyciela).</summary>
    public partial class AgentSetupWindow : Window
    {
        public AgentSetupWindow()
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            HeaderCaption.Text = "Komputer " + Environment.MachineName;
            KeyText.Text = LabKeys.ShortFingerprint(AgentInstaller.ConsoleFingerprintForInstall());

            bool installed = AgentInstaller.IsAgentInstalled();
            StateText.Text = installed ? "zainstalowany – zostanie zaktualizowany" : "nie jest zainstalowany";
            InstallButton.Content = installed ? "Zaktualizuj agenta" : "Zainstaluj agenta";
            UninstallButton.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Install_Click(object sender, RoutedEventArgs e) => Run(install: true);

        private void Uninstall_Click(object sender, RoutedEventArgs e)
        {
            if (!MessageDialog.Confirm(this, "Odinstalować agenta?",
                    "Agent zostanie usunięty, a wszystkie blokady Strażnika na tym komputerze (strony, tapeta, ekran, motyw, " +
                    "pasek zadań, programy) zostaną zdjęte.", "Odinstaluj", danger: true)) return;
            Run(install: false);
        }

        private void Run(bool install)
        {
            IsEnabled = false;
            Mouse.OverrideCursor = Cursors.Wait;
            try
            {
                string message = install ? AgentInstaller.Install() : AgentInstaller.Uninstall();
                Mouse.OverrideCursor = null;
                MessageDialog.Show(this, DialogKind.Info, install ? "Gotowe" : "Agent usunięty", message);
                Close();
            }
            catch (Exception ex)
            {
                Mouse.OverrideCursor = null;
                AgentLog.Write((install ? "Instalacja" : "Odinstalowanie") + " nieudane: " + ex.Message);
                MessageDialog.Show(this, DialogKind.Error, install ? "Instalacja nieudana" : "Usuwanie nieudane", ex.Message);
                IsEnabled = true;
            }
        }
    }
}
