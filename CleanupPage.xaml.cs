using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace StraznikPracowni
{
    /// <summary>Zakładka „Czyszczenie”: przygotowanie komputera na nowy rok szkolny.</summary>
    public partial class CleanupPage : UserControl
    {
        private List<(CheckBox Box, LocalAccount Account)> _accounts = new List<(CheckBox, LocalAccount)>();

        public CleanupPage()
        {
            InitializeComponent();
            LoadAccounts();
            UpdateModeHint();
        }

        private Window Owner => Window.GetWindow(this);

        /// <summary>Lista kont uczniów (standardowych). Domyślnie nic nie jest zaznaczone – to celowe.</summary>
        private void LoadAccounts()
        {
            AccountsList.Children.Clear();
            _accounts.Clear();

            List<LocalAccount> students;
            try
            {
                students = AccountService.GetAccounts()
                    .Where(a => !a.IsAdmin && !a.IsCurrentUser && !a.IsBuiltInAdmin)
                    .ToList();
            }
            catch (Exception ex)
            {
                MessageDialog.Error(Owner, "Nie udało się odczytać listy kont:\n" + ex.Message);
                students = new List<LocalAccount>();
            }

            var loggedOn = CleanupService.LoggedOnSids();
            foreach (var account in students)
            {
                string label = account.Name + (account.FullName.Length > 0 ? $"  ·  {account.FullName}" : "");
                var content = new StackPanel { Orientation = Orientation.Horizontal };
                content.Children.Add(new TextBlock { Text = label });
                if (loggedOn.Contains(account.Sid))
                    content.Children.Add(new TextBlock
                    {
                        Text = "  ·  zalogowane – wyloguj przed czyszczeniem",
                        Foreground = (System.Windows.Media.Brush)FindResource("OrangeBrush"),
                    });

                var box = new CheckBox { Style = (Style)FindResource("Switch"), Content = content, Margin = new Thickness(0, 4, 0, 4) };
                AccountsList.Children.Add(box);
                _accounts.Add((box, account));
            }

            NoAccountsText.Visibility = students.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SelectAllButton.Visibility = students.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            bool all = _accounts.All(a => a.Box.IsChecked == true);
            foreach (var (box, _) in _accounts) box.IsChecked = !all;
            SelectAllButton.Content = all ? "Zaznacz wszystkie" : "Odznacz wszystkie";
        }

        private void Mode_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsInitialized || BrowserDataSwitch == null) return;
            UpdateModeHint();
        }

        private void UpdateModeHint()
        {
            bool delete = ModeDelete.IsChecked == true;
            BrowserDataSwitch.Visibility = delete ? Visibility.Collapsed : Visibility.Visible;
            ModeHint.Text = delete
                ? "Konto znika z komputera razem z folderem C:\\Users\\… (Pulpit, Dokumenty, Pobrane, ustawienia, programy zainstalowane przez ucznia)."
                : "Konto zostaje (z hasłem i ustawieniami), a z jego folderów znikają pliki: Pulpit, Dokumenty, Pobrane, Obrazy, Muzyka, Wideo.";
        }

        // ---------- Start ----------

        private void Run_Click(object sender, RoutedEventArgs e)
        {
            var options = new CleanupOptions
            {
                Accounts = _accounts.Where(a => a.Box.IsChecked == true).Select(a => a.Account).ToList(),
                DeleteAccounts = ModeDelete.IsChecked == true,
                BrowserData = BrowserDataSwitch.IsChecked == true,
                RecycleBin = RecycleBinSwitch.IsChecked == true,
                TempFiles = TempSwitch.IsChecked == true,
                PublicFiles = PublicSwitch.IsChecked == true,
            };

            var steps = new List<string>();
            if (options.Accounts.Count > 0)
            {
                string names = string.Join(", ", options.Accounts.Select(a => a.Name));
                steps.Add(options.DeleteAccounts
                    ? $"• USUNIĘCIE kont z plikami: {names}"
                    : $"• Wyczyszczenie plików kont: {names}" + (options.BrowserData ? " (także dane przeglądarek)" : ""));
            }
            if (options.RecycleBin) steps.Add("• Opróżnienie Kosza wszystkich kont");
            if (options.TempFiles) steps.Add("• Usunięcie plików tymczasowych");
            if (options.PublicFiles) steps.Add("• Wyczyszczenie folderów publicznych");

            if (steps.Count == 0)
            {
                MessageDialog.Warning(Owner, "Nic nie zaznaczono – wybierz konta albo opcje czyszczenia.");
                return;
            }

            if (!MessageDialog.Confirm(Owner, "Wyczyścić komputer?",
                    "Zostanie wykonane:\n\n" + string.Join("\n", steps) +
                    "\n\nUsuniętych plików i kont nie da się odzyskać. Programy zainstalowane dla całego komputera zostają.",
                    "Wyczyść", danger: true))
                return;

            RunButton.IsEnabled = false;
            Mouse.OverrideCursor = Cursors.Wait;

            // Czyszczenie trwa – w tle, a postęp pokazujemy obok przycisku.
            Task.Run(() =>
            {
                CleanupReport report = null;
                string error = null;
                try
                {
                    report = CleanupService.Run(options,
                        text => Dispatcher.BeginInvoke(new Action(() => ProgressText.Text = text)));
                }
                catch (Exception ex) { error = ex.Message; }
                Dispatcher.BeginInvoke(new Action(() => Finish(report, error)));
            });
        }

        private void Finish(CleanupReport report, string error)
        {
            Mouse.OverrideCursor = null;
            RunButton.IsEnabled = true;
            ProgressText.Text = "";
            LoadAccounts();

            if (error != null)
            {
                MessageDialog.Error(Owner, "Czyszczenie przerwane:\n" + error);
                return;
            }

            string summary = string.Join("\n", report.Done.Select(d => "✓ " + d)) +
                             $"\n\nUsunięte pliki: {report.Files:N0}  ·  zwolnione miejsce: {SystemInfo.FormatGb(report.Bytes)}";
            if (report.Skipped > 0)
                summary += $"\nPominięte (pliki w użyciu): {report.Skipped:N0}";
            if (report.Errors.Count > 0)
                summary += "\n\nProblemy:\n" + string.Join("\n", report.Errors.Select(x => "• " + x));

            MessageDialog.Show(Owner, report.Errors.Count > 0 ? DialogKind.Warning : DialogKind.Info,
                "Czyszczenie zakończone", summary);
        }
    }
}
