using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace StraznikPracowni
{
    /// <summary>Zakładka „Pilot”: hotspot Windows + strona pilota (PilotServer) + kody QR dla telefonu.</summary>
    public partial class PilotPage : UserControl
    {
        private static bool _startedHotspot; // hotspot włączył Strażnik → wyłączy go razem z pilotem
        private static PilotServer.Settings _settings;
        private static System.Threading.Timer _watchdog;
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        private bool _busy;

        public PilotPage()
        {
            InitializeComponent();
            _timer.Tick += (s, e) => Tick();
        }

        private void OnLoaded(object sender, RoutedEventArgs e) { ShowState(); _timer.Start(); }
        private void OnUnloaded(object sender, RoutedEventArgs e) => _timer.Stop();

        private async void Toggle_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            if (PilotServer.IsRunning) await TurnOffAsync();
            else await TurnOnAsync();
        }

        private async Task TurnOnAsync()
        {
            SetBusy("Włączam hotspot…", "Windows uruchamia sieć Wi-Fi – to trwa kilka sekund.");
            try
            {
                _settings = _settings ?? PilotServer.LoadSettings();
                var settings = _settings;
                var before = await Task.Run(() => MobileHotspot.Status());
                var state = await Task.Run(() => MobileHotspot.Start(settings.Ssid, settings.Password));
                if (state.Error != null) { Fail(state.Error); return; }
                _startedHotspot = _startedHotspot || !before.On;

                // Adres w sieci hotspotu pojawia się chwilę po włączeniu.
                string ip = null;
                for (int i = 0; i < 20 && (ip = MobileHotspot.HostAddress()) == null; i++) await Task.Delay(500);
                if (ip == null) { Fail("Hotspot działa, ale Windows nie nadał mu adresu. Spróbuj wyłączyć i włączyć pilota."); return; }

                PilotServer.Start(settings.Token);
                // Windows wyłącza hotspot po kilku minutach bez połączonych urządzeń (oszczędzanie energii) –
                // co 30 s sprawdzamy i włączamy go z powrotem, także gdy jest otwarta inna zakładka.
                _watchdog?.Dispose();
                _watchdog = new System.Threading.Timer(_ =>
                {
                    if (!PilotServer.IsRunning) return;
                    var s = MobileHotspot.Status();
                    if (!s.On && s.Error == null && PilotServer.IsRunning) MobileHotspot.Start(settings.Ssid, settings.Password);
                }, null, 30000, 30000);
            }
            catch (Exception ex) { Fail("Nie udało się włączyć pilota: " + ex.Message); return; }
            finally { _busy = false; ToggleButton.IsEnabled = true; }
            ShowState();
        }

        private async Task TurnOffAsync()
        {
            SetBusy("Wyłączam pilota…", "");
            _watchdog?.Dispose();
            _watchdog = null;
            PilotServer.Stop();
            if (_startedHotspot) { await Task.Run(() => MobileHotspot.Stop()); _startedHotspot = false; }
            _busy = false;
            ToggleButton.IsEnabled = true;
            ShowState();
        }

        /// <summary>Wyłączenie przy zamykaniu programu (App.OnExit).</summary>
        internal static void Shutdown()
        {
            _watchdog?.Dispose();
            if (!PilotServer.IsRunning) return;
            PilotServer.Stop();
            if (_startedHotspot) MobileHotspot.Stop();
        }

        private async void Reset_Click(object sender, RoutedEventArgs e)
        {
            if (!MessageDialog.Confirm(Window.GetWindow(this), "Nowe hasło i nowy kod?",
                    "Telefony połączone wcześniej przestaną działać – trzeba będzie zeskanować oba kody QR jeszcze raz.",
                    "Utwórz nowe")) return;
            bool wasOn = PilotServer.IsRunning;
            if (wasOn) await TurnOffAsync();
            _settings = PilotServer.LoadSettings(regenerate: true);
            if (wasOn) await TurnOnAsync();
            else ShowState();
        }

        private void Tick()
        {
            if (!PilotServer.IsRunning || _busy) return;
            PhoneState.Text = PilotServer.PhoneConnected ? "●  Pilot jest otwarty w telefonie" : "Telefon nie ma jeszcze otwartej strony pilota.";
            PhoneState.Foreground = (Brush)FindResource(PilotServer.PhoneConnected ? "GreenBrush" : "TextMutedBrush");
        }

        private void SetBusy(string title, string text)
        {
            _busy = true;
            ToggleButton.IsEnabled = false;
            StateTitle.Text = title;
            StateText.Text = text;
        }

        private void Fail(string error)
        {
            PilotServer.Stop();
            ShowState();
            StateText.Text = error;
            MessageDialog.Warning(Window.GetWindow(this), error);
        }

        private void ShowState()
        {
            bool on = PilotServer.IsRunning;
            ToggleText.Text = on ? "Wyłącz pilota" : "Włącz pilota";
            ToggleIcon.Text = on ? "" : "";
            Codes.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (!on)
            {
                StateTitle.Text = "Pilot jest wyłączony";
                StateText.Text = "Po włączeniu ten komputer utworzy własną sieć Wi-Fi dla telefonu (hotspot Windows).";
                return;
            }
            var s = _settings;
            string ip = MobileHotspot.HostAddress() ?? "192.168.137.1";
            StateTitle.Text = "Pilot jest włączony";
            StateText.Text = $"Sieć „{s.Ssid}” – telefon łączy się z tym komputerem bezpośrednio, bez szkolnego Wi-Fi.";
            SsidText.Text = s.Ssid;
            PasswordText.Text = s.Password;
            WifiQr.Source = QrImage($"WIFI:T:WPA;S:{s.Ssid};P:{s.Password};;");
            PageQr.Source = QrImage($"http://{ip}:{PilotServer.Port}/?k={s.Token}");
            Tick();
        }

        private static ImageSource QrImage(string text)
        {
            var qr = QrCode.FromText(text);
            var geometry = new GeometryGroup { FillRule = FillRule.Nonzero };
            for (int y = 0; y < qr.Size; y++)
                for (int x = 0; x < qr.Size; x++)
                    if (qr[x, y]) geometry.Children.Add(new RectangleGeometry(new Rect(x, y, 1, 1)));
            // Margines (strefa ciszy) daje białe obramowanie wokół obrazu.
            var drawing = new DrawingGroup();
            drawing.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(-2, -2, qr.Size + 4, qr.Size + 4))));
            drawing.Children.Add(new GeometryDrawing(Brushes.Black, null, geometry));
            var image = new DrawingImage(drawing);
            image.Freeze();
            return image;
        }
    }
}
