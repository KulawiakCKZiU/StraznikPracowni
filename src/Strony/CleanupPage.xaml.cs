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
        private readonly RemoteScope _remote; // null = ten komputer

        public CleanupPage() : this(null) { }

        internal CleanupPage(RemoteScope remote)
        {
            InitializeComponent();
            _remote = remote;
            if (remote != null)
                PageCaption.Text = $"Przygotowanie komputerów uczniów ({remote.Describe}) na nowy rok szkolny: konta i pliki uczniów, Kosz, pliki tymczasowe. " +
                                   "Konta wybiera się po nazwie – na każdym komputerze czyszczone jest konto o tej nazwie.";
            if (remote != null)
            {
                NoAccountsText.Text = "Na tych komputerach nie ma kont uczniów (standardowych).";
                RunText.Text = remote.Single ? "Wyczyść komputer" : $"Wyczyść komputery ({remote.Stations.Count})";
            }
            LoadAccounts();
            UpdateModeHint();
        }

        private Window Owner => Window.GetWindow(this);

        /// <summary>Lista kont uczniów (standardowych). Domyślnie nic nie jest zaznaczone – to celowe.</summary>
        private async void LoadAccounts()
        {
            AccountsList.Children.Clear();
            _accounts.Clear();

            List<LocalAccount> students;
            // Konto → opis zalogowania (np. „zalogowane na 3 komputerach”); null = nikt.
            var loggedText = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var presence = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (_remote != null)
            {
                NoAccountsText.Visibility = Visibility.Collapsed;
                var results = await _remote.SendAllAsync(new Dictionary<string, object> { ["op"] = "accounts.list" });
                var ok = results.Where(r => RemoteScope.Succeeded(r.Reply)).ToList();
                var all = ok.SelectMany(r => Dto.FromList<LocalAccount>(r.Reply.Data?["accounts"])
                        .Where(a => !a.IsAdmin && !a.IsBuiltInAdmin).Select(a => (r.Station, Account: a))).ToList();
                students = all.GroupBy(x => x.Account.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(g =>
                    {
                        int n = g.Count();
                        if (n < ok.Count) presence[g.Key] = $"na {n} z {ok.Count}";
                        return g.First().Account;
                    })
                    .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                foreach (var r in ok)
                    foreach (string name in r.Reply.Data?["loggedOn"] is System.Collections.IEnumerable e ? e.Cast<object>().Select(o => o.ToString()) : Enumerable.Empty<string>())
                        loggedText[name] = loggedText.TryGetValue(name, out var prev) ? prev + ", " + r.Station.Name : r.Station.Name;
                var failed = results.Where(r => !RemoteScope.Succeeded(r.Reply)).Select(r => r.Station.Name).ToList();
                if (failed.Count > 0)
                    PageCaption.Text = PageCaption.Text.Split(new[] { "  Nie odpowiedziały" }, StringSplitOptions.None)[0] +
                                       "  Nie odpowiedziały (zostaną pominięte): " + string.Join(", ", failed) + ".";
            }
            else
            {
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
                foreach (var a in students.Where(a => loggedOn.Contains(a.Sid))) loggedText[a.Name] = "";
            }

            foreach (var account in students)
            {
                string label = account.Name + (account.FullName.Length > 0 ? $"  ·  {account.FullName}" : "")
                             + (presence.TryGetValue(account.Name, out var where) ? $"  ·  {where}" : "");
                var content = new StackPanel { Orientation = Orientation.Horizontal };
                content.Children.Add(new TextBlock { Text = label });
                if (loggedText.TryGetValue(account.Name, out var on))
                    content.Children.Add(new TextBlock
                    {
                        Text = on.Length == 0 ? "  ·  zalogowane – wyloguj przed czyszczeniem"
                                              : $"  ·  zalogowane ({on}) – wyloguj przed czyszczeniem",
                        Foreground = (System.Windows.Media.Brush)FindResource("OrangeBrush"),
                        TextWrapping = TextWrapping.Wrap,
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

            if (!MessageDialog.Confirm(Owner, _remote == null ? "Wyczyścić komputer?" : $"Wyczyścić {_remote.Describe}?",
                    (_remote == null ? "" : $"Komputery: {string.Join(", ", _remote.Stations.Select(s => s.Name))}\n\n") +
                    "Zostanie wykonane:\n\n" + string.Join("\n", steps) +
                    "\n\nUsuniętych plików i kont nie da się odzyskać. Programy zainstalowane dla całego komputera zostają.",
                    "Wyczyść", danger: true))
                return;

            RunButton.IsEnabled = false;
            Mouse.OverrideCursor = Cursors.Wait;

            if (_remote != null)
            {
                RunRemote(options);
                return;
            }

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

        /// <summary>Czyszczenie na wszystkich komputerach naraz; postęp = liczba zakończonych.</summary>
        private async void RunRemote(CleanupOptions options)
        {
            var request = new Dictionary<string, object>
            {
                ["op"] = "cleanup.run",
                ["accounts"] = options.Accounts.Select(a => a.Name).ToList(),
                ["deleteAccounts"] = options.DeleteAccounts, ["browserData"] = options.BrowserData,
                ["recycleBin"] = options.RecycleBin, ["tempFiles"] = options.TempFiles, ["publicFiles"] = options.PublicFiles,
            };
            int done = 0, total = _remote.Stations.Count;
            ProgressText.Text = $"Czyszczenie {_remote.Describe}… zakończone: 0 z {total}";
            var tasks = _remote.Stations.Select(async st =>
            {
                var reply = await StationClient.SendAsync(st, request, timeoutMs: 60 * 60 * 1000); // duże profile – nawet kilkanaście minut
                done++;
                ProgressText.Text = $"Czyszczenie {_remote.Describe}… zakończone: {done} z {total}";
                return (Station: st, Reply: reply);
            }).ToList();
            var results = await Task.WhenAll(tasks);

            Mouse.OverrideCursor = null;
            RunButton.IsEnabled = true;
            ProgressText.Text = "";
            LoadAccounts();

            long bytes = 0; int files = 0, skipped = 0;
            var lines = new List<string>();
            var problems = new List<string>();
            foreach (var (st, reply) in results)
            {
                if (!RemoteScope.Succeeded(reply)) { problems.Add($"• {st.Name}: {RemoteScope.Error(reply)}"); continue; }
                var report = Dto.FromDict<CleanupReport>(reply.Data);
                bytes += report.Bytes; files += report.Files; skipped += report.Skipped;
                lines.Add($"✓ {st.Name}: {report.Files:N0} plików, {SystemInfo.FormatGb(report.Bytes)}" +
                          (report.Skipped > 0 ? $" (pominięte w użyciu: {report.Skipped:N0})" : ""));
                problems.AddRange(report.Errors.Select(x => $"• {st.Name}: {x}"));
                problems.AddRange(report.Done.Where(d => d.StartsWith("Pominięte")).Select(d => $"• {st.Name}: {d}"));
            }
            string summary = string.Join("\n", lines) +
                             $"\n\nRazem: {files:N0} plików  ·  zwolnione miejsce: {SystemInfo.FormatGb(bytes)}" +
                             (skipped > 0 ? $"\nPominięte (pliki w użyciu): {skipped:N0}" : "") +
                             (problems.Count > 0 ? "\n\nProblemy:\n" + string.Join("\n", problems) : "");
            MessageDialog.Show(Owner, problems.Count > 0 ? DialogKind.Warning : DialogKind.Info, "Czyszczenie zakończone", summary);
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
