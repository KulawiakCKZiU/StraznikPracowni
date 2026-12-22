using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace StraznikPracowni
{
    /// <summary>Zakładka „WWW”: blokada stron w przeglądarkach + wyjątki.</summary>
    public partial class WebPage : UserControl
    {
        public WebPage()
        {
            InitializeComponent();
            AllowBox.Text = string.Join(Environment.NewLine, PolicyService.ReadAllowedDomains());
            RefreshStatus();
        }

        private void BlockBrowsers_Click(object sender, RoutedEventArgs e)
        {
            var domains = AllowBox.Text
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(PolicyService.NormalizeDomain)
                .Where(d => d.Length > 0)
                .Distinct()
                .ToList();
            AllowBox.Text = string.Join(Environment.NewLine, domains);

            bool close = CloseBrowsers.IsChecked == true;
            Run(() =>
            {
                PolicyService.BlockBrowsers(domains);
                if (close) PolicyService.CloseBrowsers();
            });
        }

        private void UnblockBrowsers_Click(object sender, RoutedEventArgs e)
        {
            bool close = CloseBrowsers.IsChecked == true;
            Run(() =>
            {
                PolicyService.UnblockBrowsers();
                if (close) PolicyService.CloseBrowsers();
            });
        }

        private void Run(Action action)
        {
            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                action();
            }
            catch (Exception ex)
            {
                MessageDialog.Error(Window.GetWindow(this), "Nie udało się zapisać ustawień:\n" + ex.Message);
            }
            finally
            {
                Mouse.OverrideCursor = null;
                RefreshStatus();
            }
        }

        private void RefreshStatus() =>
            UiHelpers.SetPill(BrowserPill, BrowserPillText, PolicyService.AreBrowsersBlocked(),
                "Strony zablokowane", "Strony odblokowane");
    }
}
