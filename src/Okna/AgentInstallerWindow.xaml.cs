using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;

namespace StraznikPracowni
{
    /// <summary>Instalator agenta po stronie nauczyciela: link w sieci szkolnej albo folder na pendrive.</summary>
    public partial class AgentInstallerWindow : Window
    {
        public AgentInstallerWindow()
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            KeyText.Text = "Klucz tego komputera:  " + LabKeys.ShortFingerprint(LabKeys.Fingerprint(LabKeys.ConsoleCertificate()));
            ShareSwitch.IsChecked = AgentDownloadServer.IsRunning;
            UpdateLink();

            EventHandler onDownload = (s, e) => Dispatcher.BeginInvoke(new Action(UpdateLink));
            AgentDownloadServer.Downloaded += onDownload;
            Closed += (s, e) => AgentDownloadServer.Downloaded -= onDownload;
        }

        private void UpdateLink()
        {
            bool on = AgentDownloadServer.IsRunning;
            LinkPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (!on) return;

            var links = AgentDownloadServer.Links();
            string link = links.FirstOrDefault();
            LinkRun.Text = link ?? "brak połączenia z siecią";
            CommandBox.Text = link == null ? "" : AgentDownloadServer.InstallCommand(link);
            OtherLinks.Text = links.Count > 1 ? "Inne adresy tego komputera: " + string.Join(",  ", links.Skip(1)) : "";
            OtherLinks.Visibility = links.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            int n = AgentDownloadServer.Downloads;
            DownloadsText.Text = n == 0 ? "Czekam na pobrania…" : $"Pobrano: {n} {UiHelpers.Plural(n, "raz", "razy", "razy")}";
        }

        private void Share_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (ShareSwitch.IsChecked == true) AgentDownloadServer.Start();
                else AgentDownloadServer.Stop();
            }
            catch (Exception ex)
            {
                ShareSwitch.IsChecked = false;
                MessageDialog.Error(this, "Nie udało się udostępnić instalatora w sieci: " + ex.Message);
            }
            UpdateLink();
        }

        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            try { Clipboard.SetText(CommandBox.Text); CopyText.Text = "Skopiowano"; }
            catch { /* schowek zajęty przez inny program */ }
        }

        private void Folder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string folder = AgentInstaller.PrepareInstallerFolder();
                Process.Start("explorer.exe", "\"" + folder + "\"");
            }
            catch (Exception ex)
            {
                MessageDialog.Error(this, "Nie udało się przygotować folderu: " + ex.Message);
            }
        }
    }
}
