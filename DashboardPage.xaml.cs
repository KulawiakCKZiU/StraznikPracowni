using System;
using System.Linq;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace StraznikPracowni
{
    /// <summary>Zakładka „Pulpit”: najważniejsze informacje o komputerze i stan ochrony.</summary>
    public partial class DashboardPage : UserControl
    {
        private readonly MainWindow _main;
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        private readonly CpuSampler _cpu = new CpuSampler();
        private SystemSnapshot _snapshot;

        public DashboardPage(MainWindow main)
        {
            InitializeComponent();
            _main = main;

            int hour = DateTime.Now.Hour;
            string hello = hour < 5 || hour >= 18 ? "Dobry wieczór" : "Dzień dobry";
            Greeting.Text = $"{hello}! Oto najważniejsze informacje o tym komputerze.";

            ComputerName.Text = Environment.MachineName;
            UserPill.Text = WindowsIdentity.GetCurrent().Name.Split('\\').Last();
            IpPill.Text = "…";

            _timer.Tick += (s, e) => UpdateLive();
            LoadSnapshotAsync();
        }

        private void LoadSnapshotAsync()
        {
            // WMI bywa powolne – czytamy w tle, a wynik przekazujemy jawnie do wątku okna.
            Task.Run(() =>
            {
                var snapshot = SystemInfo.Load();
                Dispatcher.BeginInvoke(new Action(() => ApplySnapshot(snapshot)));
            });
        }

        private void ApplySnapshot(SystemSnapshot snapshot)
        {
            _snapshot = snapshot;

            ComputerName.Text = _snapshot.ComputerName;
            OsLine.Text = $"{_snapshot.OsName}  ·  {_snapshot.OsVersion}";
            IpPill.Text = _snapshot.IpAddress;
            bool hasNetwork = _snapshot.MacAddress != "—";
            IpButton.Tag = _snapshot.IpAddress;
            IpButton.IsEnabled = hasNetwork;
            CpuCaption.Text = _snapshot.CpuName;
            CpuCaption.ToolTip = _snapshot.CpuName;

            Details.Children.Clear();
            AddDetail("Producent i model", $"{_snapshot.Manufacturer} {_snapshot.Model}".Trim());
            AddDetail("Procesor", _snapshot.CpuName);
            AddDetail("Rdzenie / wątki", $"{_snapshot.Cores} / {_snapshot.Threads}");
            AddDetail("System", _snapshot.OsName);
            AddDetail("Wersja", _snapshot.OsVersion);
            AddDetail("Pamięć RAM", SystemInfo.FormatGb(_snapshot.TotalRam));
            AddDetail("Połączenie", $"{_snapshot.AdapterName} · {_snapshot.LinkSpeed}");
            AddDetail("Adres MAC", _snapshot.MacAddress, copyable: hasNetwork);
            AddDetail("Brama domyślna", _snapshot.Gateway, copyable: _snapshot.Gateway != "—");

            UpdateLive();
        }

        private void AddDetail(string label, string value, bool copyable = false)
        {
            value = string.IsNullOrWhiteSpace(value) ? "—" : value;
            var panel = new StackPanel { Margin = new Thickness(0, 6, 18, 12) };
            panel.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("Caption") });

            var valueText = new TextBlock { Text = value, Style = (Style)FindResource("Value"), ToolTip = value };
            if (!copyable)
            {
                panel.Children.Add(valueText);
            }
            else
            {
                // Ten sam układ co pigułka IP: [wartość][ikona kopiowania] – obsługuje go Copy_Click.
                valueText.Margin = new Thickness(0);
                valueText.ToolTip = null;
                var content = new StackPanel { Orientation = Orientation.Horizontal };
                content.Children.Add(valueText);
                content.Children.Add(new TextBlock
                {
                    Text = "",
                    Style = (Style)FindResource("Icon"),
                    FontSize = 12,
                    Opacity = 0.6,
                    Margin = new Thickness(10, 1, 0, 0),
                });
                var button = new Button
                {
                    Style = (Style)FindResource("CopyValue"),
                    Content = content,
                    Tag = value,
                    ToolTip = "Kliknij, aby skopiować",
                };
                button.Click += Copy_Click;
                panel.Children.Add(button);
            }
            Details.Children.Add(panel);
        }

        /// <summary>
        /// Kopiuje wartość z Tag przycisku do schowka i na chwilę pokazuje „Skopiowano!”.
        /// Zawartość przycisku: StackPanel, w którym przedostatni TextBlock to tekst, a ostatni – ikona.
        /// </summary>
        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            var parts = ((Panel)button.Content).Children.OfType<TextBlock>().ToList();
            TextBlock text = parts[parts.Count - 2], icon = parts[parts.Count - 1];
            if (text.Text == Copied) return; // potwierdzenie jeszcze widoczne

            try
            {
                Clipboard.SetText((string)button.Tag);
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // Schowek bywa chwilowo zajęty przez inny program – jedna ponowna próba.
                try { Clipboard.SetText((string)button.Tag); }
                catch { MessageDialog.Warning(Window.GetWindow(this), "Schowek jest zajęty przez inny program. Spróbuj ponownie."); return; }
            }

            string originalText = text.Text, originalIcon = icon.Text;
            text.Text = Copied;
            icon.Text = ""; // ✓

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            timer.Tick += (s, args) =>
            {
                timer.Stop();
                text.Text = originalText;
                icon.Text = originalIcon;
            };
            timer.Start();
        }

        private const string Copied = "Skopiowano!";

        /// <summary>Procesor, pamięć, dysk i czas pracy – odświeżane co 2 s, gdy zakładka jest widoczna.</summary>
        private void UpdateLive()
        {
            double cpu = _cpu.Next();
            CpuValue.Text = $"{cpu:0}%";
            CpuMeter.Value = cpu;

            var (total, used) = SystemInfo.GetMemory();
            if (total > 0)
            {
                double pct = used * 100.0 / total;
                RamValue.Text = $"{used / 1073741824.0:0.0} / {total / 1073741824.0:0} GB";
                RamMeter.Value = pct;
                RamCaption.Text = $"Wykorzystanie: {pct:0}%";
            }

            try
            {
                var (diskTotal, diskUsed) = SystemInfo.GetSystemDisk();
                DiskTitle.Text = $"Dysk {System.IO.Path.GetPathRoot(Environment.SystemDirectory).TrimEnd('\\')}";
                DiskValue.Text = $"{diskUsed / 1073741824.0:0} / {diskTotal / 1073741824.0:0} GB";
                DiskMeter.Value = diskUsed * 100.0 / diskTotal;
                DiskCaption.Text = $"Wolne: {SystemInfo.FormatGb(diskTotal - diskUsed)}";
            }
            catch { /* dysk niedostępny – zostawiamy poprzednie wartości */ }

            var uptime = SystemInfo.GetUptime();
            UptimeValue.Text = SystemInfo.FormatUptime(uptime);
            BootCaption.Text = $"Uruchomiony {DateTime.Now - uptime:dd.MM.yyyy, HH:mm}";
        }

        /// <summary>Stan blokad i liczba kont (wołane przy każdym wejściu na pulpit).</summary>
        public void RefreshStatus()
        {
            UiHelpers.SetPill(BrowserPill, BrowserPillText, PolicyService.AreBrowsersBlocked(),
                "Zablokowane", "Odblokowane");

            var (wallChoice, wallLocked) = PolicyService.GetWallpaperState();
            UiHelpers.SetPill(WallpaperPill, WallpaperPillText, wallLocked, "Zablokowana", "Odblokowana");
            WallpaperCaption.Text =
                wallChoice == null ? (wallLocked ? "Zmiana tapety zablokowana" : "Uczniowie mogą zmieniać tapetę")
                : wallChoice.StartsWith("#")
                    ? "Jednolity kolor" + (wallLocked ? " – wymuszony" : "")
                    : "Tapeta systemowa" + (wallLocked ? " – wymuszona" : "");

            try
            {
                var accounts = AccountService.GetAccounts().Where(a => a.Enabled).ToList();
                int admins = accounts.Count(a => a.IsAdmin), standard = accounts.Count - admins;
                AccountsCount.Text = accounts.Count.ToString();
                AccountsCaption.Text =
                    $"{admins} {UiHelpers.Plural(admins, "administrator", "administratorów", "administratorów")} · " +
                    $"{standard} {UiHelpers.Plural(standard, "standardowe", "standardowe", "standardowych")}";
            }
            catch
            {
                AccountsCount.Text = "—";
                AccountsCaption.Text = "Nie udało się odczytać kont";
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_snapshot != null) UpdateLive();
            _timer.Start();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e) => _timer.Stop();

        private void Web_Click(object sender, MouseButtonEventArgs e) => _main.ShowWeb();

        private void Personalization_Click(object sender, MouseButtonEventArgs e) => _main.ShowPersonalization();

        private void Accounts_Click(object sender, MouseButtonEventArgs e) => _main.ShowAccounts();
    }
}
