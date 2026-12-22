using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace StraznikPracowni
{
    /// <summary>
    /// Zakładka „Pracownia” – konsola nauczyciela: komputery uczniów z agentem, ich stan i zdalne blokady.
    /// </summary>
    public partial class LabPage : UserControl
    {
        private readonly ObservableCollection<Station> _stations = new ObservableCollection<Station>();
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };

        // Obrazy ekranów na kafelkach: z agentem 2.14.2+ stałe połączenie (obrazek, gdy ekran się zmienił, najwyżej co 1 s),
        // ze starszym – zrzut co kilka sekund. Zegar pilnuje połączeń (start, ponowienie, zatrzymanie).
        private readonly DispatcherTimer _snapTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        private readonly Dictionary<Station, ScreenThumbs> _thumbs = new Dictionary<Station, ScreenThumbs>();
        private readonly Dictionary<Station, DateTime> _thumbRetry = new Dictionary<Station, DateTime>();
        private System.Security.Cryptography.X509Certificates.X509Certificate2 _thumbCert;
        private readonly HashSet<Station> _snapping = new HashSet<Station>();
        private readonly Dictionary<Station, DateTime> _snapPause = new Dictionary<Station, DateTime>();
        private bool _polling, _scanning, _started;
        private DateTime _lastScan = DateTime.MinValue;

        public LabPage()
        {
            InitializeComponent();
            Tiles.ItemsSource = _stations;
            _timer.Tick += async (s, e) => await PollAsync(scanIfDue: true);

            // Odświeżamy tylko wtedy, gdy zakładka jest widoczna.
            IsVisibleChanged += (s, e) =>
            {
                if (IsVisible) { _timer.Start(); _snapTimer.Start(); _ = PollAsync(scanIfDue: true); SnapAll(); }
                else { _timer.Stop(); _snapTimer.Stop(); StopThumbs(); }
            };
            _snapTimer.Tick += (s, e) => SnapAll();
            Loaded += (s, e) => { Start(); UpdateInstallerButton(); };
        }

        private void Start()
        {
            if (_started) return;
            _started = true;
            foreach (var st in LabStore.Load()) AddStation(st);
            (LabStore.View == "small" ? ViewSmall : LabStore.View == "list" ? ViewList : ViewLarge).IsChecked = true;
            UpdateCounts();
            _ = ScanAsync(); // od razu szukamy komputerów
        }

        // ---------- Lista ----------

        /// <summary>Widok komputerów: duże kafelki, małe kafelki albo lista (zapamiętywany w pracownia.json).</summary>
        private void View_Checked(object sender, RoutedEventArgs e)
        {
            string view = (string)((FrameworkElement)sender).Tag;
            Tiles.ItemTemplate = (DataTemplate)FindResource(view == "small" ? "StationTemplateSmall" : view == "list" ? "StationRowTemplate" : "StationTemplate");
            Tiles.ItemsPanel = (ItemsPanelTemplate)FindResource(view == "list" ? "ListItems" : "WrapItems");
            bool changed = LabStore.View != view;
            LabStore.View = view;
            if (_started && changed) LabStore.Save(_stations);
        }

        /// <summary>Pobiera zrzuty ekranów (gdy okno nie jest zminimalizowane).</summary>
        private void SnapAll()
        {
            var window = Window.GetWindow(this);
            if (!IsVisible || window == null || window.WindowState == WindowState.Minimized) { StopThumbs(); return; }

            // Połączenia z komputerami, które zniknęły z listy albo się wyłączyły.
            foreach (var st in _thumbs.Keys.Where(s => !s.IsOnline || !_stations.Contains(s)).ToList())
            {
                _thumbs[st].Stop();
                _thumbs.Remove(st);
            }

            foreach (var st in _stations.Where(s => s.IsOnline).ToList())
            {
                if (ScreenThumbs.Supported(st))
                {
                    if (_thumbs.TryGetValue(st, out var link))
                    {
                        if (link.Running) continue;
                        _thumbs.Remove(st); // zerwane – ponowimy za chwilę
                        _thumbRetry[st] = DateTime.Now.AddSeconds(link.Error != null ? 10 : 2);
                    }
                    if (_thumbRetry.TryGetValue(st, out var retry) && DateTime.Now < retry) continue;
                    if (_thumbCert == null) _thumbCert = LabKeys.ConsoleCertificate();
                    var station = st;
                    _thumbs[st] = ScreenThumbs.Start(st, jpeg => ShowJpeg(station, jpeg), _thumbCert);
                    continue;
                }
                if (_snapping.Contains(st)) continue;
                if (_snapPause.TryGetValue(st, out var until) && DateTime.Now < until) continue;
                _ = SnapAsync(st);
            }
        }

        private void StopThumbs()
        {
            foreach (var link in _thumbs.Values) link.Stop();
            _thumbs.Clear();
        }

        /// <summary>Obrazek z połączenia (wątek w tle): dekodowanie tutaj, pokazanie w wątku okna.</summary>
        private void ShowJpeg(Station st, byte[] jpeg)
        {
            try
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.StreamSource = new System.IO.MemoryStream(jpeg);
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                Dispatcher.BeginInvoke(new Action(() => st.SetScreen(bmp)));
            }
            catch { }
        }

        private async Task SnapAsync(Station st)
        {
            _snapping.Add(st);
            try
            {
                var reply = await StationClient.SendAsync(st, new Dictionary<string, object> { ["op"] = "screen.snap" }, 12000);
                string jpeg = reply.Ok ? reply.Data?.Str("jpeg") : null;
                if (jpeg == null)
                {
                    // Starszy agent (zaktualizuje się sam) albo brak obrazu – spróbujemy za chwilę.
                    _snapPause[st] = DateTime.Now.AddSeconds(reply.State == StationState.Online ? 30 : 10);
                    if (reply.State != StationState.Online) st.SetScreen(null);
                    return;
                }
                var image = await Task.Run(() =>
                {
                    var bmp = new System.Windows.Media.Imaging.BitmapImage();
                    bmp.BeginInit();
                    bmp.StreamSource = new System.IO.MemoryStream(Convert.FromBase64String(jpeg));
                    bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                });
                st.SetScreen(image);
            }
            catch { _snapPause[st] = DateTime.Now.AddSeconds(30); }
            finally { _snapping.Remove(st); }
        }

        private void AddStation(Station st)
        {
            st.SelectionChanged += (s, e) => UpdateCounts();
            // Porządek „naturalny”: PC-2 przed PC-10.
            int i = 0;
            while (i < _stations.Count && NaturalKey(_stations[i].Name).CompareTo(NaturalKey(st.Name)) < 0) i++;
            _stations.Insert(i, st);
        }

        private static string NaturalKey(string name) =>
            Regex.Replace(name.ToUpperInvariant(), @"\d+", m => m.Value.PadLeft(6, '0'));

        private void UpdateCounts()
        {
            int total = _stations.Count, online = _stations.Count(s => s.IsOnline);
            int selected = _stations.Count(s => s.IsSelected);

            CountText.Text = total == 0 ? "" :
                $"{total} {UiHelpers.Plural(total, "komputer", "komputery", "komputerów")}   ·   włączone: {online}";
            EmptyState.Visibility = total == 0 ? Visibility.Visible : Visibility.Collapsed;
            TilesScroll.Visibility = total == 0 ? Visibility.Collapsed : Visibility.Visible;

            SelectionText.Text = selected == 0 ? "Nic nie zaznaczono"
                : $"Zaznaczone: {selected} {UiHelpers.Plural(selected, "komputer", "komputery", "komputerów")}";
            SelectionHint.Text = selected == 0 ? "Kliknij kafelki, aby zaznaczyć komputery."
                : "Polecenie trafi tylko do zaznaczonych komputerów.";
            ActionButtons.IsEnabled = selected > 0;
            SelectAllButton.Content = total > 0 && selected == total ? "Odznacz wszystkie" : "Zaznacz wszystkie";
            SelectAllButton.IsEnabled = total > 0;
        }

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            bool all = _stations.All(s => s.IsSelected);
            foreach (var s in _stations) s.IsSelected = !all;
        }

        private void Remove_Click(object sender, RoutedEventArgs e)
        {
            var st = (Station)((MenuItem)sender).Tag;
            if (!MessageDialog.Confirm(Window.GetWindow(this), "Usunąć z listy?",
                    $"Komputer {st.Name} zniknie z listy. Jeśli agent nadal na nim działa, pojawi się znowu przy wyszukiwaniu.",
                    "Usuń z listy", danger: true)) return;
            _stations.Remove(st);
            LabStore.Save(_stations);
            UpdateCounts();
        }

        private async void TrustAgain_Click(object sender, RoutedEventArgs e)
        {
            var st = (Station)((MenuItem)sender).Tag;
            if (!MessageDialog.Confirm(Window.GetWindow(this), "Zaufać nowemu kluczowi?",
                    $"Agent na komputerze {st.Name} przedstawia się innym kluczem niż wcześniej. Tak się dzieje po ponownej " +
                    "instalacji Windows albo agenta od zera.\n\nJeśli nikt nie podmienił tego komputera, możesz zaufać nowemu kluczowi.",
                    "Zaufaj")) return;
            st.Pin = null;
            await PollStationAsync(st);
            LabStore.Save(_stations);
        }

        // ---------- Wyszukiwanie i odświeżanie ----------

        private async void Scan_Click(object sender, RoutedEventArgs e)
        {
            _updateSent.Clear(); // ręczne odświeżenie = od razu ponowna próba aktualizacji agentów
            await ScanAsync();
        }

        /// <summary>
        /// Odświeżanie: przycisk nie przyjmuje kliknięć, a ikona się obraca. Nie wyszarzamy go i nie zmieniamy napisu,
        /// żeby co kilkadziesiąt sekund (automatyczne odświeżanie) nic nie „skakało”.
        /// </summary>
        private void SetScanning(bool on)
        {
            ScanButton.IsHitTestVisible = !on;
            if (on)
            {
                var spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever };
                ScanIconRotation.BeginAnimation(RotateTransform.AngleProperty, spin);
            }
            else
            {
                // Dokręcamy do pełnego obrotu, żeby ikona nie zatrzymała się krzywo.
                double angle = ScanIconRotation.Angle % 360;
                var finish = new DoubleAnimation(angle, 360, TimeSpan.FromSeconds(0.9 * (360 - angle) / 360));
                finish.Completed += (s, e) => { if (!_scanning) { ScanIconRotation.BeginAnimation(RotateTransform.AngleProperty, null); ScanIconRotation.Angle = 0; } };
                ScanIconRotation.BeginAnimation(RotateTransform.AngleProperty, finish);
            }
        }

        private async Task ScanAsync()
        {
            if (_scanning) return;
            _scanning = true;
            SetScanning(true);
            try
            {
                var found = await Task.Run(() => LabClient.Discover());
                _lastScan = DateTime.Now;
                foreach (var pair in found)
                {
                    var st = _stations.FirstOrDefault(s => s.Name.Equals(pair.Key, StringComparison.OrdinalIgnoreCase));
                    if (st == null) AddStation(st = new Station { Name = pair.Key });
                    st.Address = pair.Value.ToString();
                }
                ScanInfo.Text = "";
                ScanButton.ToolTip = $"Odśwież listę komputerów{Environment.NewLine}Ostatnie odświeżenie: {DateTime.Now:HH:mm}  ·  odpowiedziało: {found.Count}";
                LabStore.Save(_stations);
                UpdateCounts();
            }
            catch (Exception ex)
            {
                ScanInfo.Text = "Nie udało się przeszukać sieci: " + ex.Message;
            }
            finally
            {
                _scanning = false;
                SetScanning(false);
            }
            await PollAsync(scanIfDue: false);
        }

        private async Task PollAsync(bool scanIfDue)
        {
            if (_polling || _stations.Count == 0) return;
            // Co minutę wyszukiwanie od nowa – komputery dostają adresy z DHCP, więc mogą się zmieniać.
            if (scanIfDue && DateTime.Now - _lastScan > TimeSpan.FromMinutes(1) && !_scanning)
            {
                await ScanAsync();
                return;
            }

            _polling = true;
            try { await Task.WhenAll(_stations.Where(s => !s.Busy).ToList().Select(PollStationAsync)); }
            finally { _polling = false; }
            UpdateCounts();
        }

        private async Task PollStationAsync(Station st)
        {
            var reply = await SendAsync(st, new Dictionary<string, object> { ["op"] = "status" });
            bool newPin = st.Pin == null && reply.Pin != null;
            st.Apply(reply);
            if (newPin) LabStore.Save(_stations);
            if (!st.IsOnline) return;

            // Agent już w nowej wersji (albo minął czas na restart) – koniec „Aktualizuję…”.
            if (st.Updating && (!BuildInfo.IsOlder(st.Build) ||
                                (_updateSent.TryGetValue(st.Name, out var sent) && DateTime.Now - sent > TimeSpan.FromMinutes(2))))
            {
                st.Updating = false;
                st.Changed();
            }

            if (st.Pending.Count > 0) await SendPendingAsync(st);
            if (!BuildInfo.IsOlder(st.Build))
            {
                if (st.ManualUpdate) { st.ManualUpdate = false; st.Changed(); }
            }
            else if (!st.Updating) await UpdateAgentAsync(st);
        }

        // ---------- Automatyczna aktualizacja agentów ----------

        private readonly Dictionary<string, DateTime> _updateSent = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static string _packageBase64;

        /// <summary>
        /// Agent ma starszą kompilację niż ta konsola → wysyłamy mu ten program (jak farma renderująca:
        /// zmiana na komputerze nauczyciela = agenci aktualizują się sami). Nie częściej niż co 3 minuty na komputer.
        /// </summary>
        private async Task UpdateAgentAsync(Station st)
        {
            if (_updateSent.TryGetValue(st.Name, out var last) && DateTime.Now - last < TimeSpan.FromMinutes(3)) return;
            _updateSent[st.Name] = DateTime.Now;

            if (_packageBase64 == null)
                _packageBase64 = await Task.Run(() => Convert.ToBase64String(AgentPackage.ProgramBytes(
                    System.IO.File.ReadAllBytes(Process.GetCurrentProcess().MainModule.FileName))));

            st.Updating = true;
            st.Changed();
            var reply = await SendAsync(st, new Dictionary<string, object>
            {
                ["op"] = "agent.update", ["exe"] = _packageBase64, ["build"] = BuildInfo.Stamp,
            });
            if (reply.State == StationState.Online && reply.Ok)
            {
                st.ManualUpdate = false;
            }
            else
            {
                st.Updating = false;
                // Agent z wersji 2.1 nie zna polecenia aktualizacji – jednorazowo trzeba go zainstalować z linku.
                st.ManualUpdate = reply.State == StationState.Online;
            }
            st.Changed();
        }

        // ---------- Polecenia czekające na włączenie komputera ----------

        /// <summary>Rodzaj polecenia, które warto dostarczyć później (nowsze zastępuje starsze tego samego rodzaju).</summary>
        private static string PendingKind(Dictionary<string, object> request)
        {
            string op = request.Str("op");
            return op == "web.block" || op == "web.unblock" ? "web"
                : op == "net.block" || op == "net.unblock" ? "net"
                : op == "usb.block" || op == "usb.unblock" ? "usb"
                : op == "wallpaper" ? "wallpaper"
                : op != null && op.StartsWith("personalize.") && op != "personalize.get" ? op.Substring("personalize.".Length)
                : null;
        }

        private async Task SendPendingAsync(Station st)
        {
            foreach (var pair in st.Pending.ToList())
            {
                var reply = await SendAsync(st, pair.Value);
                if (reply.State != StationState.Online) break;
                st.Pending.Remove(pair.Key); // wykonane (albo agent je odrzucił – nie ponawiamy w nieskończoność)
                if (reply.Data != null) st.ApplyStatus(reply.Data);
            }
            st.Changed();
            LabStore.Save(_stations);
        }

        /// <summary>Wysyła polecenie; gdy nie znamy adresu, próbujemy po nazwie komputera.</summary>
        private static Task<AgentReply> SendAsync(Station st, Dictionary<string, object> request) =>
            // Logowanie czeka, aż konto naprawdę się zaloguje (wylogowanie + ekran logowania) – do ok. 1,5 min.
            StationClient.SendAsync(st, request, request.Str("op") == "session.logon" ? 120000 : 30000);

        // ---------- Polecenia dla zaznaczonych ----------

        private List<Station> Selected() => _stations.Where(s => s.IsSelected).ToList();

        /// <summary>Komputer kliknięty prawym przyciskiem (menu kafelka) albo wszystkie zaznaczone (pasek akcji).</summary>
        private List<Station> Targets(object sender) =>
            (sender as FrameworkElement)?.Tag is Station one ? new List<Station> { one } : Selected();

        private async void BlockWeb_Click(object sender, RoutedEventArgs e)
        {
            var targets = Targets(sender);
            var initial = LabStore.LastAllowedDomains.Count > 0 ? LabStore.LastAllowedDomains : PolicyService.ReadAllowedDomains();
            var dlg = new RemoteWebWindow(targets.Count, initial) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() != true) return;

            LabStore.LastAllowedDomains = dlg.Domains;
            LabStore.Save(_stations);
            await RunAsync(targets, "Blokada stron", new Dictionary<string, object>
            {
                ["op"] = "web.block", ["domains"] = dlg.Domains, ["closeBrowsers"] = dlg.CloseBrowsers,
            });
        }

        private async void UnblockWeb_Click(object sender, RoutedEventArgs e)
        {
            var targets = Targets(sender);
            if (!MessageDialog.Confirm(Window.GetWindow(this), "Odblokować strony?",
                    $"Strony internetowe zostaną odblokowane na {targets.Count} " +
                    $"{UiHelpers.Plural(targets.Count, "komputerze", "komputerach", "komputerach")}.\n\n" +
                    "Chrome, Edge i Opera zauważą zmianę same; Firefox – po ponownym uruchomieniu.",
                    "Odblokuj strony")) return;
            await RunAsync(targets, "Odblokowanie stron", new Dictionary<string, object> { ["op"] = "web.unblock" });
        }

        private async void BlockNet_Click(object sender, RoutedEventArgs e)
        {
            var targets = Targets(sender);
            if (targets.Count == 0) return;
            if (!MessageDialog.Confirm(Window.GetWindow(this), "Zablokować cały internet?",
                    $"Zapora Windows na {targets.Count} {UiHelpers.Plural(targets.Count, "komputerze", "komputerach", "komputerach")} " +
                    "zablokuje każdy program łączący się z internetem – także przeglądarki z dozwolonymi stronami, gry i komunikatory.\n\n" +
                    "Sieć szkolna działa dalej: podgląd, prezentacja, pliki i drukarki.\n" +
                    "Wyłączone komputery dostaną blokadę po włączeniu.",
                    "Zablokuj internet")) return;
            await RunAsync(targets, "Blokada internetu", new Dictionary<string, object> { ["op"] = "net.block" });
        }

        private async void UnblockNet_Click(object sender, RoutedEventArgs e)
        {
            var targets = Targets(sender);
            if (targets.Count == 0) return;
            await RunAsync(targets, "Odblokowanie internetu", new Dictionary<string, object> { ["op"] = "net.unblock" });
        }

        private async void BlockUsb_Click(object sender, RoutedEventArgs e)
        {
            var targets = Targets(sender);
            if (targets.Count == 0) return;
            if (!MessageDialog.Confirm(Window.GetWindow(this), "Zablokować pamięci USB?",
                    $"Na {targets.Count} {UiHelpers.Plural(targets.Count, "komputerze", "komputerach", "komputerach")} " +
                    "pendrive'y, dyski zewnętrzne, telefony podłączone jako pamięć i płyty będą niedostępne dla wszystkich kont.\n\n" +
                    "Mysz, klawiatura, słuchawki i kamera działają normalnie.\n" +
                    "Wyłączone komputery dostaną blokadę po włączeniu.",
                    "Zablokuj USB")) return;
            await RunAsync(targets, "Blokada pamięci USB", new Dictionary<string, object> { ["op"] = "usb.block" });
        }

        private async void UnblockUsb_Click(object sender, RoutedEventArgs e)
        {
            var targets = Targets(sender);
            if (targets.Count == 0) return;
            await RunAsync(targets, "Odblokowanie pamięci USB", new Dictionary<string, object> { ["op"] = "usb.unblock" });
        }

        /// <summary>Okno „Personalizacja” – każda zakładka zapisuje swoje ustawienia, okno zostaje otwarte.</summary>
        private void Personalize_Click(object sender, RoutedEventArgs e)
        {
            var targets = Targets(sender);
            if (targets.Count == 0) return;
            RemotePersonalizeWindow dlg = null;
            dlg = new RemotePersonalizeWindow(targets, (title, request) => RunAsync(targets, title, request, owner: dlg))
                { Owner = Window.GetWindow(this) };
            dlg.ShowDialog();
        }

        /// <summary>Wysyła polecenie równolegle do wszystkich wskazanych komputerów i pokazuje podsumowanie.</summary>
        private async Task RunAsync(List<Station> targets, string title, Dictionary<string, object> request, bool quiet = false,
                                    Window owner = null)
        {
            foreach (var st in targets) { st.Busy = true; st.Changed(); }

            var results = await Task.WhenAll(targets.Select(async st =>
            {
                var reply = await SendAsync(st, request);
                st.Busy = false;
                st.Apply(reply);
                return (Station: st, Reply: reply);
            }));
            UpdateCounts();

            // Wyłączone komputery dostaną polecenie, gdy się włączą; nowsze polecenie zastępuje czekające.
            string kind = PendingKind(request);
            var queued = new List<Station>();
            if (kind != null)
            {
                foreach (var r in results)
                {
                    if (r.Reply.State == StationState.Offline) { r.Station.Pending[kind] = request; queued.Add(r.Station); }
                    else if (r.Reply.State == StationState.Online) r.Station.Pending.Remove(kind);
                    r.Station.Changed();
                }
                LabStore.Save(_stations);
            }

            var failed = results.Where(r => !(r.Reply.State == StationState.Online && r.Reply.Ok) && !queued.Contains(r.Station)).ToList();
            var warned = results.Where(r => r.Reply.Ok && r.Reply.Warnings.Count > 0).ToList();
            int ok = results.Length - failed.Count - queued.Count;
            if (quiet && failed.Count == 0 && warned.Count == 0 && queued.Count == 0) return; // wynik widać na kafelkach
            owner = owner ?? Window.GetWindow(this);

            string text = $"Gotowe na {ok} z {results.Length} {UiHelpers.Plural(results.Length, "komputera", "komputerów", "komputerów")}.";
            if (queued.Count > 0)
                text += $"\n\nWyłączone – wykonają polecenie po włączeniu: {string.Join(", ", queued.Select(s => s.Name))}.";
            if (failed.Count > 0 || warned.Count > 0)
                text += "\n\n" + string.Join("\n", failed.Select(r => $"• {r.Station.Name}: {r.Reply.Error ?? "nieznany błąd"}")
                    .Concat(warned.Select(r => $"• {r.Station.Name}: {string.Join("; ", r.Reply.Warnings)}")));
            MessageDialog.Show(owner, failed.Count > 0 ? DialogKind.Warning : DialogKind.Info, title, text);
        }

        // ---------- Otwórz stronę WWW ----------

        private async void OpenUrl_Click(object sender, RoutedEventArgs e)
        {
            var targets = Targets(sender);
            var online = targets.Where(s => s.IsOnline).ToList();
            if (online.Count == 0)
            {
                MessageDialog.Warning(Window.GetWindow(this), "Żaden z zaznaczonych komputerów nie jest teraz włączony.");
                return;
            }
            var dlg = new RemoteUrlWindow(online.Count, targets.Count - online.Count, online.Any(s => s.WebBlocked))
                { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() != true) return;
            LabStore.Save(_stations); // zapamiętuje ostatni adres
            await RunAsync(online, "Otwieranie strony", new Dictionary<string, object> { ["op"] = "web.open", ["url"] = dlg.Url });
        }

        // ---------- Zasilanie ----------

        private async void Power_Click(object sender, RoutedEventArgs e)
        {
            var targets = Targets(sender);
            var online = targets.Where(s => s.IsOnline).ToList();
            var offline = targets.Where(s => !s.IsOnline).ToList();
            var wakeable = offline.Where(s => s.Mac != null).ToList();
            var loggedIn = online.Where(s => s.User != null).ToList();

            var dlg = new RemotePowerWindow(targets.Count, online.Count, wakeable.Count, offline.Count - wakeable.Count, loggedIn.Count)
                { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() != true) return;

            if (dlg.Action == "wake")
            {
                Wake(wakeable, offline.Count - wakeable.Count);
                return;
            }
            if (dlg.Action == "logon")
            {
                await LogonAsync(online, targets.Count - online.Count);
                return;
            }
            string title = dlg.Action == "power.shutdown" ? "Wyłączanie"
                : dlg.Action == "power.restart" ? "Ponowne uruchomienie" : "Wylogowanie";
            // Zawsze od razu – bez odliczania i komunikatu dla ucznia.
            await RunAsync(dlg.Action == "power.logoff" ? loggedIn : online, title, new Dictionary<string, object>
            {
                ["op"] = dlg.Action, ["delay"] = 0,
            });
        }

        private void Wake_Click(object sender, RoutedEventArgs e) =>
            Wake(new List<Station> { (Station)((MenuItem)sender).Tag }, 0);

        /// <summary>Wysyła „magiczny pakiet” – komputer zgłosi się sam przy najbliższym sprawdzaniu stanu.</summary>
        private void Wake(List<Station> stations, int withoutMac)
        {
            var sent = stations.Where(s => WakeOnLan.Send(s.Mac, s.Address)).ToList();
            string text = sent.Count > 0
                ? $"Wysłano sygnał włączenia do: {string.Join(", ", sent.Select(s => s.Name))}.\n\n" +
                  "Komputer zwykle zgłasza się jako włączony po 1–2 minutach. Jeśli któryś się nie włączy, w jego BIOS/UEFI " +
                  "trzeba włączyć opcję „Wake on LAN” (bywa nazwana „Power On by PCI-E” lub „Resume by LAN”). " +
                  "Agent sam ustawia resztę w Windows (karta sieciowa, wyłączone szybkie uruchamianie)."
                : "Nie wysłano żadnego sygnału.";
            if (withoutMac > 0)
                text += $"\n\n{withoutMac} {UiHelpers.Plural(withoutMac, "komputer nie łączył", "komputery nie łączyły", "komputerów nie łączyło")} " +
                        "się jeszcze z tą wersją konsoli – nie znam ich adresu MAC (konsola zapisze go, gdy komputer będzie włączony).";
            MessageDialog.Show(Window.GetWindow(this), sent.Count > 0 ? DialogKind.Info : DialogKind.Warning, "Włączanie", text);
        }

        // ---------- Pliki ----------

        private void SendFiles_Click(object sender, RoutedEventArgs e)
        {
            var targets = Targets(sender);
            var online = targets.Where(s => s.IsOnline).ToList();
            if (online.Count == 0)
            {
                MessageDialog.Warning(Window.GetWindow(this), "Żaden z zaznaczonych komputerów nie jest teraz włączony.");
                return;
            }
            new RemoteSendWindow(online, targets.Count - online.Count) { Owner = Window.GetWindow(this) }.ShowDialog();
        }

        private void Collect_Click(object sender, RoutedEventArgs e)
        {
            var targets = Targets(sender);
            var online = targets.Where(s => s.IsOnline).ToList();
            if (online.Count == 0)
            {
                MessageDialog.Warning(Window.GetWindow(this), "Żaden z zaznaczonych komputerów nie jest teraz włączony.");
                return;
            }
            if (online.All(s => s.User == null))
            {
                MessageDialog.Warning(Window.GetWindow(this), "Na zaznaczonych komputerach nikt nie jest zalogowany – nie ma komu oddać pracy.");
                return;
            }
            // Bez ShowDialog: zbieranie trwa kilka minut, a w tym czasie można korzystać z konsoli.
            new CollectWindow(online, targets.Count - online.Count, () => LabStore.Save(_stations))
                { Owner = Window.GetWindow(this) }.Show();
        }

        // ---------- Logowanie ----------

        private async Task LogonAsync(List<Station> online, int offline)
        {
            var dlg = new RemoteLogonWindow(online, offline) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() != true) return;
            LabStore.Save(_stations); // zapamiętuje samą nazwę konta
            await RunAsync(online, "Logowanie", new Dictionary<string, object>
            {
                ["op"] = "session.logon", ["user"] = dlg.UserName, ["password"] = dlg.Password,
            });
        }

        // ---------- Menu „Strony WWW” na pasku ----------

        /// <summary>Przycisk z „▾” na pasku: otwiera swoje menu nad przyciskiem.</summary>
        private void DropMenu_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            var menu = button.ContextMenu;
            // Pozycje tylko dla jednego komputera (Programy) – aktywne, gdy zaznaczony jest dokładnie jeden.
            int selected = Selected().Count;
            foreach (var item in menu.Items.OfType<MenuItem>().Where(i => (i.Tag as string) == "single"))
            {
                item.IsEnabled = selected == 1;
                item.Header = selected == 1 ? "Programy…" : "Programy… (zaznacz jeden komputer)";
            }
            menu.PlacementTarget = button;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
            menu.IsOpen = true;
        }

        // ---------- Zarządzaj: zakładki konsoli na komputerach uczniów ----------

        /// <summary>Komputery z menu kafelka albo zaznaczone; tylko włączone (pozostałe – z informacją).</summary>
        private RemoteScope ManageScope(object sender, string what)
        {
            var targets = (sender as FrameworkElement)?.Tag is Station one ? new List<Station> { one } : Selected();
            if (targets.Count == 0)
            {
                MessageDialog.Warning(Window.GetWindow(this), "Zaznacz komputery na liście (albo kliknij prawym przyciskiem jeden z nich).");
                return null;
            }
            var online = targets.Where(s => s.IsOnline).ToList();
            if (online.Count == 0)
            {
                MessageDialog.Warning(Window.GetWindow(this), $"{what}: żaden z zaznaczonych komputerów nie jest teraz włączony.");
                return null;
            }
            if (online.Count < targets.Count)
                MessageDialog.Show(Window.GetWindow(this), DialogKind.Info, what,
                    "Wyłączone komputery zostaną pominięte: " + string.Join(", ", targets.Where(s => !s.IsOnline).Select(s => s.Name)) + ".");
            return new RemoteScope(online);
        }

        private void OpenManage(string title, RemoteScope scope, UserControl page) =>
            new RemoteManageWindow(title, page, scope) { Owner = Window.GetWindow(this) }.Show();

        private void ManageAccounts_Click(object sender, RoutedEventArgs e)
        {
            var scope = ManageScope(sender, "Konta użytkowników");
            if (scope != null) OpenManage("Konta użytkowników", scope, new AccountsPage(scope));
        }

        private void ManagePrograms_Click(object sender, RoutedEventArgs e)
        {
            var scope = ManageScope(sender, "Programy");
            if (scope == null) return;
            if (!scope.Single)
            {
                MessageDialog.Warning(Window.GetWindow(this), "Programy można przeglądać na jednym komputerze naraz – zaznacz jeden komputer (albo kliknij go prawym przyciskiem).");
                return;
            }
            OpenManage("Programy", scope, new ProgramsPage(scope.Stations[0]));
        }

        private void ManageDownloads_Click(object sender, RoutedEventArgs e)
        {
            var scope = ManageScope(sender, "Pobieranie");
            if (scope != null) OpenManage("Pobieranie", scope, new DownloadsPage((MainWindow)Window.GetWindow(this), scope));
        }

        private void ManageCleanup_Click(object sender, RoutedEventArgs e)
        {
            var scope = ManageScope(sender, "Czyszczenie");
            if (scope != null) OpenManage("Czyszczenie", scope, new CleanupPage(scope));
        }

        /// <summary>
        /// Przyciski paska w jednym wierszu: gdy się nie mieszczą – wersja ciaśniejsza. Najpierw szacunek z zapasem przy zmianie szerokości,
        /// potem kontrola po ułożeniu – zaokrąglanie do pikseli przy skalowaniu ekranu potrafi dodać kilka pikseli.
        /// </summary>
        private void ActionBar_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!e.WidthChanged) return;
            var bar = (Border)sender;
            double available = bar.ActualWidth - bar.Padding.Left - bar.Padding.Right - bar.BorderThickness.Left - bar.BorderThickness.Right;
            SetBarCompact(false);
            ActionButtons.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            SetBarCompact(ActionButtons.DesiredSize.Width + 24 > available);
        }

        /// <summary>Po ułożeniu: jeśli przyciski mimo wszystko zawinęły się do drugiego wiersza – same ikony.</summary>
        private void ActionButtons_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_barCompact) return;
            var buttons = ActionButtons.Children.OfType<Button>().Where(b => b.IsVisible).ToList();
            if (buttons.Count < 2) return;
            double first = buttons[0].TranslatePoint(new Point(), ActionButtons).Y;
            if (buttons.Any(b => Math.Abs(b.TranslatePoint(new Point(), ActionButtons).Y - first) > 2)) SetBarCompact(true);
        }

        private bool _barCompact;

        private void SetBarCompact(bool compact)
        {
            // Same napisy; gdy się nie mieszczą – ciaśniejsze przyciski i mniejsza czcionka.
            _barCompact = compact;
            foreach (var button in ActionButtons.Children.OfType<Button>())
            {
                button.Padding = compact ? new Thickness(7, 0, 7, 0) : new Thickness(12, 0, 12, 0);
                button.Margin = compact ? new Thickness(0, 8, 4, 0) : new Thickness(0, 8, 6, 0);
                button.FontSize = compact ? 12 : 12.5;
            }
        }

        private void Files_Click(object sender, RoutedEventArgs e)
        {
            var st = (sender as MenuItem)?.Tag as Station ?? Selected().FirstOrDefault();
            if (st == null) return;
            if (!st.IsOnline)
            {
                MessageDialog.Warning(Window.GetWindow(this), $"Komputer {st.Name} jest teraz niedostępny – pliki można przeglądać tylko na włączonym komputerze.");
                return;
            }
            new FileManagerWindow(st) { Owner = Window.GetWindow(this) }.Show();
        }

        // ---------- Podgląd ekranu na żywo (wersja testowa) ----------

        /// <summary>Miniatury wszystkich (albo zaznaczonych) komputerów w jednym oknie.</summary>
        private void Wall_Click(object sender, RoutedEventArgs e)
        {
            var list = Selected();
            if (list.Count == 0) list = _stations.ToList();
            var owner = Window.GetWindow(this);
            string error = ScreenWall.Open(list, (st, control) => Dispatcher.BeginInvoke(new Action(async () =>
            {
                var ip = st.Ip ?? await Task.Run(() => LabClient.Resolve(st.Name));
                string err = ip == null ? "Nie znam adresu komputera." : await ScreenViewer.OpenAsync(st, ip, hardwareEncoder: false, control: control);
                if (err != null) MessageDialog.Error(owner, $"{st.Name}: {err}");
            })));
            if (error != null) MessageDialog.Error(owner, error);
        }

        private void LiveView_Click(object sender, RoutedEventArgs e) => OpenLiveView(sender, control: false);
        private void LiveControl_Click(object sender, RoutedEventArgs e) => OpenLiveView(sender, control: true);

        private async void OpenLiveView(object sender, bool control)
        {
            var st = (sender as MenuItem)?.Tag as Station;
            if (st == null) return;
            var ip = st.Ip ?? await Task.Run(() => LabClient.Resolve(st.Name));
            string error = ip == null ? "Nie znam adresu komputera." : await ScreenViewer.OpenAsync(st, ip, hardwareEncoder: false, control: control);
            if (error != null) MessageDialog.Error(Window.GetWindow(this), $"{st.Name}: {error}");
        }

        // ---------- Ekran nauczyciela na stanowiskach, blokada ekranów ----------

        /// <summary>Prezentacja: wybór monitora albo okna, potem obraz na pełnym ekranie uczniów (z blokadą wejścia).</summary>
        private void Present_Click(object sender, RoutedEventArgs e)
        {
            var owner = Window.GetWindow(this);
            var all = Targets(sender);
            var targets = all.Where(s => s.IsOnline).ToList();
            if (targets.Count == 0)
            {
                MessageDialog.Warning(owner, "Żaden z wybranych komputerów nie jest teraz włączony.");
                return;
            }
            var dlg = new PresentWindow(targets.Count, all.Count - targets.Count) { Owner = owner };
            if (dlg.ShowDialog() != true) return;
            var source = dlg.Choice;

            PresentSources.PrepareWindow(source);
            string error = ScreenBroadcast.Start(targets, source, out var broadcast);
            if (error != null) { MessageDialog.Error(owner, error); return; }
            new BroadcastWindow(broadcast).Show();
            // Uczniowie mają widzieć pulpit, nie konsolę – gdy konsola leży na prezentowanym monitorze, chowamy ją.
            if (owner != null && PresentSources.IsOnMonitor(new System.Windows.Interop.WindowInteropHelper(owner).Handle, source))
                owner.WindowState = WindowState.Minimized;
            if (source.IsWindow) PresentSources.PrepareWindow(source); // okno na wierzch (nad okienkiem prezentacji też)
        }

        private async void LockScreen_Click(object sender, RoutedEventArgs e)
        {
            var targets = Targets(sender).Where(s => s.IsOnline).ToList();
            if (targets.Count == 0)
            {
                MessageDialog.Warning(Window.GetWindow(this), "Żaden z wybranych komputerów nie jest teraz włączony.");
                return;
            }
            await RunAsync(targets, "Blokada ekranu", new Dictionary<string, object> { ["op"] = "screen.lock" }, quiet: true);
        }

        private async void UnlockScreen_Click(object sender, RoutedEventArgs e)
        {
            var targets = Targets(sender).Where(s => s.IsOnline).ToList();
            if (targets.Count == 0) return;
            await RunAsync(targets, "Odblokowanie ekranu", new Dictionary<string, object> { ["op"] = "screen.unlock" }, quiet: true);
        }

        // ---------- Instalator ----------

        private void Installer_Click(object sender, RoutedEventArgs e)
        {
            new AgentInstallerWindow { Owner = Window.GetWindow(this) }.ShowDialog();
            UpdateInstallerButton();
        }

        /// <summary>Przycisk w nagłówku pokazuje, że link do instalatora jest aktywny.</summary>
        private void UpdateInstallerButton()
        {
            bool on = AgentDownloadServer.IsRunning;
            InstallerText.Text = on ? "Instalator: link aktywny" : "Instalator agenta";
            InstallerDot.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void UninstallAgent_Click(object sender, RoutedEventArgs e)
        {
            var st = (Station)((MenuItem)sender).Tag;
            if (!MessageDialog.Confirm(Window.GetWindow(this), "Odinstalować agenta?",
                    $"Agent zostanie usunięty z komputera {st.Name}, a wszystkie blokady Strażnika na tym komputerze " +
                    "(strony, tapeta, ekran, motyw, pasek zadań, programy) zostaną zdjęte. Komputer zniknie z listy.\n\n" +
                    "Ponowna instalacja wymaga uruchomienia instalatora na tym komputerze.",
                    "Odinstaluj", danger: true)) return;

            st.Busy = true; st.Changed();
            var reply = await SendAsync(st, new Dictionary<string, object> { ["op"] = "agent.uninstall" });
            st.Busy = false;
            if (reply.State == StationState.Online && reply.Ok)
            {
                _stations.Remove(st);
                LabStore.Save(_stations);
                UpdateCounts();
                MessageDialog.Show(Window.GetWindow(this), DialogKind.Info, "Odinstalowanie agenta",
                    $"Komputer {st.Name} usuwa agenta i zdejmuje blokady (potrwa to kilka sekund).");
            }
            else
            {
                st.Apply(reply);
                MessageDialog.Error(Window.GetWindow(this), $"{st.Name}: {reply.Error ?? "agent nie przyjął polecenia."}");
            }
        }
    }
}
