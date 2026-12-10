using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace StraznikPracowni
{
    /// <summary>Wiersz tabeli programów.</summary>
    public sealed class ProgramItem : INotifyPropertyChanged
    {
        private bool _startupEnabled;

        internal InstalledProgram Program { get; }
        public ImageSource Icon { get; }

        internal ProgramItem(InstalledProgram program, ImageSource icon)
        {
            Program = program;
            Icon = icon;
            _startupEnabled = program.Startup.Any(s => s.Enabled);
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public string Name => Program.Name;
        public string Version => Program.Version.Length > 0 ? Program.Version : "—";
        public string SizeText => Program.SizeKb <= 0 ? "—"
            : Program.SizeKb >= 1024 * 1024 ? $"{Program.SizeKb / 1048576.0:0.0} GB"
            : Program.SizeKb >= 1024 ? $"{Program.SizeKb / 1024.0:0} MB"
            : $"{Program.SizeKb} KB";
        public string DateText => Program.InstallDate?.ToString("dd.MM.yyyy") ?? "—";

        public string Subtitle
        {
            get
            {
                string who = Program.Publisher.Length > 0 ? Program.Publisher
                    : Program.IsStartupOnly ? "Element autostartu" : "Nieznany wydawca";
                if (Program.IsStartupOnly && Program.Publisher.Length > 0) who += " · element autostartu";
                if (Program.PerUser) who += " · tylko Twoje konto";
                return who;
            }
        }

        public string PathTooltip => Program.InstallDir ?? Program.Startup.FirstOrDefault()?.Command;
        public Visibility FallbackIconVisibility => Icon == null ? Visibility.Visible : Visibility.Collapsed;

        // ---------- Autostart ----------

        public bool HasStartup => Program.Startup.Count > 0;
        /// <summary>Program bez autostartu, ale ze znanym plikiem .exe – można go dodać.</summary>
        public bool CanAddStartup => !HasStartup && Program.MainExe != null;
        public Visibility StartupVisibility => HasStartup || CanAddStartup ? Visibility.Visible : Visibility.Collapsed;
        public Visibility NoStartupVisibility => HasStartup || CanAddStartup ? Visibility.Collapsed : Visibility.Visible;

        public bool StartupEnabled
        {
            get => _startupEnabled;
            set { _startupEnabled = value; Notify(nameof(StartupEnabled)); }
        }

        public string StartupTooltip
        {
            get
            {
                if (CanAddStartup)
                    return "Kliknij, aby dodać do autostartu " +
                           (Program.PerUser ? "(tylko Twoje konto)" : "(wszystkie konta na komputerze)") +
                           "\n\n" + Program.MainExe;
                return (StartupEnabled ? "Uruchamia się przy logowaniu – kliknij, aby wyłączyć" : "Autostart wyłączony – kliknij, aby włączyć") +
                       "\n\n" + string.Join("\n", Program.Startup.Select(s => s.Command));
            }
        }

        // ---------- Blokada ----------

        public bool IsBlocked => Program.BlockedFolder != null;
        public bool CanToggleBlock => IsBlocked || Program.CannotBlockReason == null;
        public Visibility BlockedVisibility => IsBlocked ? Visibility.Visible : Visibility.Collapsed;
        public string BlockTooltip =>
            IsBlocked ? "Zablokowany – uruchomienie tylko jako administrator. Kliknij, aby odblokować."
            : Program.CannotBlockReason ?? "Kliknij, aby zablokować uruchamianie dla kont bez uprawnień administratora.";

        internal void RefreshBlockState()
        {
            Notify(nameof(IsBlocked));
            Notify(nameof(CanToggleBlock));
            Notify(nameof(BlockedVisibility));
            Notify(nameof(BlockTooltip));
        }

        internal void RefreshStartupState()
        {
            StartupEnabled = Program.Startup.Any(s => s.Enabled);
            Notify(nameof(StartupTooltip));
            Notify(nameof(HasStartup));
            Notify(nameof(CanAddStartup));
            Notify(nameof(StartupVisibility));
            Notify(nameof(NoStartupVisibility));
        }

        private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>Zakładka „Programy”.</summary>
    public partial class ProgramsPage : UserControl
    {
        private List<ProgramItem> _all = new List<ProgramItem>();
        private bool _loading;
        private readonly Station _station; // != null → programy komputera ucznia (zawsze jednego)

        public ProgramsPage() : this(null) { }

        internal ProgramsPage(Station station)
        {
            InitializeComponent();
            _station = station;
            if (station != null)
                PageCaption.Text = $"Programy komputera {station.Name}: autostart i blokada uruchamiania dla kont bez uprawnień administratora. " +
                                   "Dwuklik otwiera folder programu w oknie plików.";
            Reload();
        }

        /// <summary>Polecenie do komputera ucznia; błąd → wyjątek z opisem (obsługa jak przy zmianach lokalnych).</summary>
        private async Task<Dictionary<string, object>> RemoteAsync(Dictionary<string, object> request, int timeoutMs = 30000)
        {
            var reply = await StationClient.SendAsync(_station, request, timeoutMs);
            if (!RemoteScope.Succeeded(reply)) throw new InvalidOperationException(RemoteScope.Error(reply));
            return reply.Data;
        }

        private static ImageSource PngIcon(string base64)
        {
            if (base64 == null) return null;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.StreamSource = new System.IO.MemoryStream(Convert.FromBase64String(base64));
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }

        private Window Owner => Window.GetWindow(this);

        // ---------- Wczytywanie ----------

        private void Reload()
        {
            if (_loading) return;
            _loading = true;
            LoadingPanel.Visibility = Visibility.Visible;
            LoadingText.Text = "Wczytywanie listy programów…";
            ProgramList.ItemsSource = null;

            if (_station != null)
            {
                LoadingText.Text = $"Wczytywanie listy programów z komputera {_station.Name}…";
                RemoteAsync(new Dictionary<string, object> { ["op"] = "programs.list", ["icons"] = true }, 180000).ContinueWith(t =>
                {
                    if (t.IsFaulted) { ShowItems(new List<ProgramItem>(), t.Exception.InnerException?.Message); return; }
                    var raw = t.Result?["programs"] as System.Collections.IEnumerable;
                    var items = raw == null ? new List<ProgramItem>() : raw.Cast<Dictionary<string, object>>()
                        .Select(d => new ProgramItem(Dto.FromDict<InstalledProgram>(d), PngIcon(d.Str("_icon"))))
                        .ToList();
                    ShowItems(items, null);
                }, TaskScheduler.FromCurrentSynchronizationContext());
                return;
            }

            // Rejestr + ikony z plików .exe – w tle, żeby okno nie „zamarzło”. Wątek STA, bo pobieranie
            // ikon korzysta z funkcji powłoki Windows, które w zwykłym wątku puli potrafią się zawiesić.
            var thread = new Thread(() =>
            {
                try
                {
                    var items = ProgramService.GetPrograms()
                        .Select(p => new ProgramItem(p, LoadIcon(p.IconPath)))
                        .ToList();
                    Dispatcher.BeginInvoke(new Action(() => ShowItems(items, null)));
                }
                catch (Exception ex)
                {
                    Dispatcher.BeginInvoke(new Action(() => ShowItems(new List<ProgramItem>(), ex.Message)));
                }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        private void ShowItems(List<ProgramItem> items, string error)
        {
            _loading = false;
            _all = items;
            LoadingPanel.Visibility = error != null ? Visibility.Visible : Visibility.Collapsed;
            if (error != null) LoadingText.Text = "Nie udało się wczytać listy programów: " + error;
            ApplyFilter();
        }

        private static ImageSource LoadIcon(string path)
        {
            if (path == null) return null;
            try
            {
                using (var icon = System.Drawing.Icon.ExtractAssociatedIcon(path))
                {
                    if (icon == null) return null;
                    var source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    source.Freeze(); // obraz z wątku w tle musi być „zamrożony”, żeby okno mogło go użyć
                    return source;
                }
            }
            catch { return null; }
        }

        private void ApplyFilter()
        {
            if (!IsInitialized || ProgramList == null) return;
            string q = SearchBox.Text.Trim();
            SearchPlaceholder.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

            IEnumerable<ProgramItem> visible = _all;
            if (FilterStartup.IsChecked == true) visible = visible.Where(i => i.HasStartup);
            if (FilterBlocked.IsChecked == true) visible = visible.Where(i => i.IsBlocked);
            if (q.Length > 0)
                visible = visible.Where(i =>
                    i.Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
                    i.Program.Publisher.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0);

            ProgramList.ItemsSource = visible.ToList();
            UpdateCount();
        }

        private void UpdateCount()
        {
            int installed = _all.Count(i => !i.Program.IsStartupOnly);
            int startup = _all.Count(i => i.HasStartup && i.StartupEnabled);
            int blocked = _all.Count(i => i.IsBlocked);
            CountText.Text =
                $"{installed} {UiHelpers.Plural(installed, "program", "programy", "programów")} · " +
                $"{startup} w autostarcie · {blocked} {UiHelpers.Plural(blocked, "zablokowany", "zablokowane", "zablokowanych")}";
        }

        // ---------- Zdarzenia ----------

        private void Filter_Changed(object sender, RoutedEventArgs e) => ApplyFilter();

        private void Refresh_Click(object sender, RoutedEventArgs e) => Reload();

        private async void Startup_Click(object sender, RoutedEventArgs e)
        {
            var item = (ProgramItem)((FrameworkElement)sender).DataContext;
            bool enable = item.StartupEnabled; // przełącznik już zmienił wartość
            var program = item.Program;
            try
            {
                if (_station != null)
                {
                    var data = await RemoteAsync(new Dictionary<string, object>
                        { ["op"] = "programs.startup", ["program"] = Dto.ToDict(program), ["enable"] = enable });
                    program.Startup = Dto.FromDict<InstalledProgram>(data?["program"]).Startup;
                }
                else ProgramService.SetStartup(program, enable);
            }
            catch (Exception ex)
            {
                MessageDialog.Error(Owner, "Nie udało się zmienić autostartu:\n" + ex.Message);
            }
            item.RefreshStartupState();
            UpdateCount();
        }

        private async void Block_Click(object sender, RoutedEventArgs e)
        {
            var item = (ProgramItem)((FrameworkElement)sender).DataContext;
            var program = item.Program;

            try
            {
                if (item.IsBlocked)
                {
                    Mouse.OverrideCursor = Cursors.Wait;
                    if (_station != null)
                        await RemoteAsync(new Dictionary<string, object> { ["op"] = "programs.unblock", ["folder"] = program.BlockedFolder });
                    else ProgramService.Unblock(program.BlockedFolder);
                    SetBlockedFolder(program.BlockedFolder, null);
                    return;
                }

                // Inne programy z tego samego folderu też zostaną zablokowane – uprzedzamy o tym.
                var sharing = _all.Where(i => i != item && i.Program.InstallDir != null
                                              && string.Equals(i.Program.InstallDir, program.InstallDir, StringComparison.OrdinalIgnoreCase))
                                  .Select(i => i.Name).ToList();
                string message =
                    $"Konta bez uprawnień administratora nie uruchomią programu „{program.Name}” ani nie skopiują jego plików.\n\n" +
                    $"Folder: {program.InstallDir}\n\n" +
                    (sharing.Count > 0 ? "W tym samym folderze są też: " + string.Join(", ", sharing) + " – one również zostaną zablokowane.\n\n" : "") +
                    "Administrator uruchomi program przez „Uruchom jako administrator”. Już otwarte okna programu działają do zamknięcia.";
                if (!MessageDialog.Confirm(Owner, "Zablokować program?", message, "Zablokuj", danger: true)) return;

                Mouse.OverrideCursor = Cursors.Wait;
                if (_station != null)
                    await RemoteAsync(new Dictionary<string, object> { ["op"] = "programs.block", ["program"] = Dto.ToDict(program) });
                else ProgramService.Block(program);
                SetBlockedFolder(program.InstallDir, program.InstallDir);
            }
            catch (Exception ex)
            {
                Mouse.OverrideCursor = null;
                MessageDialog.Error(Owner, "Nie udało się zmienić blokady programu:\n" + ex.Message);
            }
            finally
            {
                Mouse.OverrideCursor = null;
                UpdateCount();
            }
        }

        /// <summary>Aktualizuje wszystkie wiersze korzystające z danego folderu.</summary>
        private void SetBlockedFolder(string folder, string blockedFolder)
        {
            foreach (var i in _all.Where(i => i.Program.InstallDir != null
                                              && string.Equals(i.Program.InstallDir, folder, StringComparison.OrdinalIgnoreCase)))
            {
                i.Program.BlockedFolder = blockedFolder;
                i.RefreshBlockState();
            }
        }

        /// <summary>Dwuklik na wierszu otwiera folder programu w Eksploratorze.</summary>
        private void ProgramList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (!(ItemsControl.ContainerFromElement(ProgramList, (DependencyObject)e.OriginalSource) is ListBoxItem row)) return;
            if (e.OriginalSource is DependencyObject source && FindParent<ButtonBase>(source) != null) return;

            string dir = ((ProgramItem)row.DataContext).Program.InstallDir;
            if (_station != null)
            {
                if (dir != null) new FileManagerWindow(_station) { Owner = Owner, RemoteStartPath = dir }.Show();
                return;
            }
            if (dir != null && System.IO.Directory.Exists(dir))
                Process.Start("explorer.exe", "\"" + dir + "\"");
        }

        private static T FindParent<T>(DependencyObject child) where T : DependencyObject
        {
            while (child != null && !(child is T)) child = VisualTreeHelper.GetParent(child);
            return child as T;
        }
    }
}
