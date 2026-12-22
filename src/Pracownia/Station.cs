using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Windows;
using System.Windows.Media;

namespace StraznikPracowni
{
    /// <summary>Komputer ucznia na liście w zakładce Pracownia (kafelek).</summary>
    internal sealed class Station : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        // Zapamiętywane między uruchomieniami (pracownia.json)
        public string Name;
        public string Address;  // ostatni znany adres IPv4 (DHCP – może się zmienić, odświeża go wyszukiwanie)
        public string Pin;      // odcisk klucza agenta (zapamiętany przy pierwszym połączeniu)
        public string Mac;      // adres MAC karty sieciowej (do Wake-on-LAN, gdy komputer jest wyłączony)
        public DateTime? LastSeen;

        // Stan na żywo
        public StationState State = StationState.Unknown;
        public string Error;
        public string User;
        public string Os;
        public string Version;
        public string Build;          // znacznik kompilacji agenta (BuildInfo.Stamp)
        public bool Updating;         // konsola wysłała nową wersję, agent się restartuje
        public bool ManualUpdate;     // agent jest za stary, żeby przyjąć aktualizację – trzeba go zainstalować ponownie
        // Polecenia czekające na włączenie komputera: rodzaj („web”, „wallpaper”) → polecenie.
        public Dictionary<string, Dictionary<string, object>> Pending = new Dictionary<string, Dictionary<string, object>>();
        public long UptimeSeconds;
        public int Cpu, Ram;
        public bool WebBlocked, WallpaperLocked, ScreenLocked;
        public bool NetBlocked, UsbBlocked; // cały internet (zapora), pamięci USB
        public bool DisplayLocked, ThemeLocked, TaskbarLocked; // blokady personalizacji (ekran i uśpienie, motyw, pasek zadań)
        public bool SessionLocked;    // ekran blokady Windows (np. po bezczynności)
        public string Wallpaper;
        public List<string> WebAllowed = new List<string>();
        public bool Busy; // trwa wykonywanie polecenia

        private bool _selected;
        public bool IsSelected
        {
            get => _selected;
            set { if (_selected == value) return; _selected = value; Changed(); SelectionChanged?.Invoke(this, EventArgs.Empty); }
        }
        public event EventHandler SelectionChanged;

        public IPAddress Ip => IPAddress.TryParse(Address, out var ip) ? ip : null;

        /// <summary>Odświeża wszystkie powiązania kafelka.</summary>
        public void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

        // ---------- Podgląd ekranu na dużym kafelku ----------

        /// <summary>Ostatni zrzut ekranu (JPEG ~480×270); null = brak.</summary>
        public System.Windows.Media.ImageSource Screen { get; private set; }
        public Visibility ScreenVisibility => Screen != null && IsOnline ? Visibility.Visible : Visibility.Collapsed;
        public Visibility NoScreenVisibility => Screen != null && IsOnline ? Visibility.Collapsed : Visibility.Visible;

        public void SetScreen(System.Windows.Media.ImageSource image)
        {
            Screen = image;
            foreach (var name in new[] { nameof(Screen), nameof(ScreenVisibility), nameof(NoScreenVisibility) })
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        public void Apply(AgentReply reply)
        {
            State = reply.State;
            Error = reply.State == StationState.Online ? null : reply.Error;
            if (reply.State == StationState.Online)
            {
                LastSeen = DateTime.Now;
                if (Pin == null) Pin = reply.Pin;
            }
            if (reply.Data != null) ApplyStatus(reply.Data);
            Changed();
        }

        public void ApplyStatus(Dictionary<string, object> d)
        {
            User = d.Str("user");
            Os = d.Str("os");
            Version = d.Str("version");
            Build = d.Str("build");
            if (WakeOnLan.ParseMac(d.Str("mac")) != null) Mac = d.Str("mac");
            UptimeSeconds = d.Long("uptime");
            Cpu = (int)d.Long("cpu");
            Ram = (int)d.Long("ram");
            WebBlocked = d.Bool("webBlocked");
            WebAllowed = d.List("webAllowed");
            NetBlocked = d.Bool("netBlocked");
            UsbBlocked = d.Bool("usbBlocked");
            Wallpaper = d.Str("wallpaper");
            WallpaperLocked = d.Bool("wallpaperLocked");
            ScreenLocked = d.Bool("screenLocked");
            DisplayLocked = d.Bool("displayLocked");
            ThemeLocked = d.Bool("themeLocked");
            TaskbarLocked = d.Bool("taskbarLocked");
            SessionLocked = d.Bool("sessionLocked");
        }

        // ---------- Do wyświetlenia na kafelku ----------

        public string DisplayName => Name;
        public bool IsOnline => State == StationState.Online;
        public double TileOpacity => State == StationState.Online || State == StationState.Unknown ? 1 : 0.62;

        public string StatusText
        {
            get
            {
                if (Busy) return "Wykonuję…";
                if (Updating) return "Aktualizuję agenta…";
                switch (State)
                {
                    case StationState.Online: return "Włączony";
                    case StationState.Offline: return "Wyłączony";
                    case StationState.KeyChanged: return "Zmieniony klucz";
                    case StationState.Denied: return "Brak dostępu";
                    case StationState.Error: return "Błąd";
                    default: return "Sprawdzam…";
                }
            }
        }

        public Brush StatusBrush =>
            Busy || Updating ? Brushes2.Cyan
            : State == StationState.Online ? Brushes2.Green
            : State == StationState.Offline || State == StationState.Unknown ? Brushes2.Dim
            : State == StationState.KeyChanged ? Brushes2.Orange
            : Brushes2.Pink;

        public string UserText =>
            State == StationState.Online ? (User != null ? User + (SessionLocked ? " · ekran blokady Windows" : "") : "nikt nie jest zalogowany")
            : State == StationState.Offline ? (LastSeen is DateTime t ? "ostatnio: " + FormatWhen(t) : "jeszcze nie połączono")
            : State == StationState.Unknown ? "łączenie…"
            : Error ?? "";

        public FontStyle UserStyle => State == StationState.Online && User != null ? FontStyles.Normal : FontStyles.Italic;
        public Brush UserBrush => State == StationState.Online && User != null ? Brushes2.Text : Brushes2.Muted;
        public string UserGlyph => State == StationState.Online && User != null ? "" : "";

        public string AddressText => Address ?? "—";

        public string DetailsText =>
            State != StationState.Online ? ""
            : $"CPU {Cpu}%   ·   RAM {Ram}%   ·   {SystemInfo.FormatUptime(TimeSpan.FromSeconds(UptimeSeconds))}";

        public Visibility OnlineVisibility => State == StationState.Online ? Visibility.Visible : Visibility.Collapsed;
        public Visibility WakeVisibility => State != StationState.Online && Mac != null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility KeyChangedVisibility => State == StationState.KeyChanged ? Visibility.Visible : Visibility.Collapsed;

        // Etykieta blokad: zawsze wszystkie ikony (jak na stronie Personalizacja / w menu WWW), kolor = stan:
        // zielony – odblokowane, pomarańczowy – blokada częściowa, czerwony – pełna blokada.
        public Brush DisplayLockBrush => LockBrush(DisplayLocked);
        public Brush ThemeLockBrush => LockBrush(ThemeLocked);
        public Brush TaskbarLockBrush => LockBrush(TaskbarLocked);
        public Brush WallLockBrush => LockBrush(WallpaperLocked);
        /// <summary>Strony zablokowane z listą dozwolonych = blokada częściowa.</summary>
        /// Cały internet zablokowany zaporą = pełna blokada (niezależnie od blokady stron).
        public Brush WebLockBrush => NetBlocked ? Brushes2.Red
            : !WebBlocked ? Brushes2.Green : WebAllowed.Count > 0 ? Brushes2.Orange : Brushes2.Red;
        public Brush UsbLockBrush => LockBrush(UsbBlocked);

        public string DisplayLockTip => "Ekran i uśpienie: " + (DisplayLocked ? "zablokowane" : "odblokowane");
        public string ThemeLockTip => "Motyw: " + (ThemeLocked ? "zablokowany" : "odblokowany");
        public string TaskbarLockTip => "Pasek zadań: " + (TaskbarLocked ? "zablokowany" : "odblokowany");
        public string WallLockTip => "Tapeta: " + (WallpaperLocked ? "zablokowana" : "odblokowana");
        public string WebLockTip => (NetBlocked ? "Internet: zablokowany zaporą (wszystkie programy)\n" : "") +
            "Strony WWW: " + (!WebBlocked ? "odblokowane"
            : WebAllowed.Count > 0 ? $"zablokowane oprócz dozwolonych ({string.Join(", ", WebAllowed)})" : "wszystkie zablokowane");
        public string UsbLockTip => "Pamięci USB: " + (UsbBlocked ? "zablokowane" : "odblokowane");

        private static Brush LockBrush(bool locked) => locked ? Brushes2.Red : Brushes2.Green;

        public Visibility ScreenLockedVisibility => IsOnline && ScreenLocked ? Visibility.Visible : Visibility.Collapsed;

        public string Tooltip =>
            $"{Name}\nAdres: {AddressText}" +
            (Mac != null ? $"\nMAC: {Mac}" : "") +
            (Os != null ? $"\n{Os}" : "") +
            (Version != null ? $"\nWersja agenta: {BuildInfo.Describe(Version, Build)}" : "") +
            (Pin != null ? $"\nKlucz agenta: {LabKeys.ShortFingerprint(Pin)}" : "") +
            (Error != null ? $"\n\n{Error}" : "");

        public string PendingText =>
            ManualUpdate ? "Zaktualizuj agenta ręcznie (link)"
            : "Czeka na włączenie: " + string.Join(", ", Pending.Keys.Select(k => k == "web" ? "strony" : k == "wallpaper" ? "tapeta" : k == "screen" ? "ekran i uśpienie"
                : k == "theme" ? "motyw" : k == "taskbar" ? "pasek zadań" : k));
        public Visibility PendingVisibility => Pending.Count > 0 || ManualUpdate ? Visibility.Visible : Visibility.Collapsed;

        private static string FormatWhen(DateTime t) =>
            t.Date == DateTime.Today ? "dziś " + t.ToString("HH:mm")
            : t.Date == DateTime.Today.AddDays(-1) ? "wczoraj " + t.ToString("HH:mm")
            : t.ToString("d.MM.yyyy HH:mm");

        private static class Brushes2
        {
            public static readonly Brush Green = F(0x2E, 0xE6, 0xA6), Cyan = F(0x19, 0xC3, 0xFF), Orange = F(0xFF, 0xB5, 0x47),
                Pink = F(0xFF, 0x7A, 0xAE), Red = F(0xFF, 0x5C, 0x6C), Dim = F(0x6E, 0x6A, 0x9A), Text = F(0xFF, 0xFF, 0xFF), Muted = F(0xA2, 0x9E, 0xCB);

            private static Brush F(byte r, byte g, byte b, byte a = 0xFF)
            {
                var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
                brush.Freeze();
                return brush;
            }
        }
    }

    /// <summary>Lista komputerów pracowni i ustawienia konsoli: %APPDATA%\StraznikPracowni\pracownia.json.</summary>
    internal static class LabStore
    {
        private static string File => Path.Combine(LabKeys.ConsoleFolder, "pracownia.json");

        public static List<string> LastAllowedDomains = new List<string>();
        public static string View = "large"; // widok w zakładce: large / small / list
        public static string LastUrl;        // ostatnio otwierana strona („Otwórz stronę WWW”)
        public static string LastLogonUser;  // ostatnie konto w „Zaloguj…” (bez hasła)
        public static string LastCollectFolder; // ostatni folder „Zbierz prace”

        public static List<Station> Load()
        {
            var list = new List<Station>();
            try
            {
                if (!System.IO.File.Exists(File)) return list;
                var root = LabProtocol.FromJson(System.IO.File.ReadAllText(File));
                LastAllowedDomains = root.List("allowedDomains");
                View = root.Str("view") ?? "large";
                LastUrl = root.Str("lastUrl");
                LastLogonUser = root.Str("lastLogonUser");
                LastCollectFolder = root.Str("lastCollectFolder");
                if (root.TryGetValue("stations", out var arr) && arr is System.Collections.ArrayList items)
                    foreach (var o in items.OfType<Dictionary<string, object>>())
                    {
                        var s = new Station { Name = o.Str("name"), Address = o.Str("address"), Pin = o.Str("pin"), Mac = o.Str("mac") };
                        if (DateTime.TryParse(o.Str("lastSeen"), System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.RoundtripKind, out var seen)) s.LastSeen = seen;
                        var pending = o.Dict("pending");
                        if (pending != null)
                            foreach (var kv in pending)
                                if (kv.Value is Dictionary<string, object> req) s.Pending[kv.Key] = req;
                        if (!string.IsNullOrEmpty(s.Name)) list.Add(s);
                    }
            }
            catch { /* uszkodzony plik – zaczynamy od pustej listy */ }
            return list;
        }

        public static void Save(IEnumerable<Station> stations)
        {
            try
            {
                Directory.CreateDirectory(LabKeys.ConsoleFolder);
                var root = new Dictionary<string, object>
                {
                    ["allowedDomains"] = LastAllowedDomains,
                    ["view"] = View,
                    ["lastUrl"] = LastUrl,
                    ["lastLogonUser"] = LastLogonUser,
                    ["lastCollectFolder"] = LastCollectFolder,
                    ["stations"] = stations.Select(s => new Dictionary<string, object>
                    {
                        ["name"] = s.Name,
                        ["address"] = s.Address,
                        ["pin"] = s.Pin,
                        ["mac"] = s.Mac,
                        ["lastSeen"] = s.LastSeen?.ToString("o"),
                        ["pending"] = s.Pending,
                    }).ToList(),
                };
                System.IO.File.WriteAllText(File, LabProtocol.ToJson(root), System.Text.Encoding.UTF8);
            }
            catch { /* brak zapisu nie może zatrzymać programu */ }
        }
    }
}
