using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace StraznikPracowni
{
    /// <summary>Zakładka „Pobieranie”: skróty do oficjalnych stron pobierania programów do zajęć.</summary>
    public partial class DownloadsPage : UserControl
    {
        /// <summary>
        /// Program na liście: nazwa, opis, oficjalna strona, oznaczenie kafelka i nazwa do wykrycia instalacji.
        /// <see cref="Variants"/> – zamiast jednego „Pobierz” kilka przycisków (np. Sublime Text 3 / 4).
        /// </summary>
        private sealed class Download
        {
            public string Name, Description, Url, Letters, Gradient;
            public string InstalledMatch;          // nazwy do wykrycia instalacji, rozdzielone „|” (całe słowa); null = nie sprawdzamy
            public string ButtonLabel = "Pobierz"; // np. „Otwórz stronę” dla usług w przeglądarce
            public (string Label, string Url)[] Variants;
            /// <summary>
            /// Opis wydania (latest.yml, electron-builder) – na komputerach uczniów zamiast „Pobierz” jest „Zainstaluj”:
            /// agent pobiera najnowszą wersję i instaluje ją po cichu na koncie zalogowanego ucznia.
            /// </summary>
            public string InstallManifest;
            /// <summary>
            /// Program instalowany dla wszystkich kont (agent na koncie systemowym) – identyfikator z listy agenta
            /// („programs.installMachine”); na komputerach uczniów zamiast „Pobierz” jest „Zainstaluj”.
            /// </summary>
            public string MachineInstall;
            /// <summary>Ikona wbudowana w Strażnika (EmbeddedResource) – gdy programu nie ma na tym komputerze.</summary>
            public string BuiltInIcon;
            /// <summary>Ikona jest już kafelkiem (własne tło i zaokrąglenie) – bez naszego tła, na całą powierzchnię.</summary>
            public bool IconIsTile;
            /// <summary>Usługa w przeglądarce (praca na stronie, a nie pobieranie programu) – ikona „otwórz stronę”.</summary>
            public bool WebLink;
            public bool Compact;  // mały kafelek (programy Adobe)
            public Border StatusPill;
            public TextBlock StatusText;
            public Border Tile;   // kafelek z literami – podmieniany na prawdziwą ikonę, gdy ją mamy
            public double TileSize;
        }

        /// <summary>
        /// Ikony z oficjalnych stron – dla programów, których nie ma na komputerze (zainstalowane mają
        /// ikonę z własnego pliku .exe). Sprawdzone 2026-12; gdy adres przestanie działać, zostaje kafelek z literami.
        /// </summary>
        private static readonly Dictionary<string, string> SiteIcons = new Dictionary<string, string>
        {
            ["LibreOffice"] = "https://www.libreoffice.org/favicon.ico",
            ["Google Workspace"] = "https://www.gstatic.com/images/branding/googleg_gradient/1x/googleg_gradient_standard_32dp.png",
            ["Scratch"] = "https://scratch.mit.edu/favicon.ico",
            ["Python"] = "https://www.python.org/static/apple-touch-icon-144x144-precomposed.png",
            ["Visual Studio Code"] = "https://code.visualstudio.com/assets/apple-touch-icon.png",
            ["VirtualBox"] = "https://www.virtualbox.org/favicon.ico",
            ["Cisco Packet Tracer"] = "https://www.netacad.com/favicon.ico",
            ["GitHub"] = "https://github.githubassets.com/favicons/favicon.png",
            ["Sublime Text"] = "https://www.sublimetext.com/images/icon.png",
            ["XAMPP"] = "https://www.apachefriends.org/images/favicon-18f9bd42.png",
            ["Audacity"] = "https://www.audacityteam.org/apple-touch-icon.png",
            ["Veyon"] = "https://veyon.io/apple-touch-icon.png",
            ["WinSCP"] = "https://winscp.net/favicon.ico",
            ["PuTTY"] = "https://www.chiark.greenend.org.uk/~sgtatham/putty/putty.ico",
            ["WinRAR"] = "https://www.win-rar.com/favicon.ico",
            ["7-Zip"] = "https://www.7-zip.org/favicon.ico",
        };

        // Programy, których plik ma gorszą ikonę niż strona (Python: ikona instalatora, Veyon: mała ikona w ramce).
        private static readonly HashSet<string> PreferSiteIcon = new HashSet<string> { "Python", "Veyon" };

        // Wczytane ikony (ścieżka pliku albo adres → obraz) – na czas działania programu, bez zapisu na dysk.
        private static readonly Dictionary<string, ImageSource> IconCache = new Dictionary<string, ImageSource>();

        private static readonly Download CreativeCloud =
            new Download { Name = "Adobe Creative Cloud", Description = "Aplikacja, przez którą instaluje się i aktualizuje wszystkie programy Adobe. Zainstaluj ją najpierw i zaloguj się kontem Adobe.",
                           Url = "https://www.adobe.com/download/creative-cloud", Letters = "Cc", Gradient = "PinkGradient", InstalledMatch = "Adobe Creative Cloud",
                           ButtonLabel = "Pobierz Creative Cloud" };

        private static readonly Download[] Adobe =
        {
            new Download { Name = "Photoshop", Description = "Grafika rastrowa",
                           Url = "https://www.adobe.com/download/photoshop", Letters = "Ps", Gradient = "CyanGradient", InstalledMatch = "Photoshop" },
            new Download { Name = "Illustrator", Description = "Grafika wektorowa",
                           Url = "https://www.adobe.com/download/illustrator", Letters = "Ai", Gradient = "OrangeGradient", InstalledMatch = "Illustrator" },
            new Download { Name = "Lightroom", Description = "Zdjęcia",
                           Url = "https://www.adobe.com/download/lightroom", Letters = "Lr", Gradient = "CyanGradient", InstalledMatch = "Lightroom" },
            new Download { Name = "Audition", Description = "Dźwięk",
                           Url = "https://www.adobe.com/download/audition", Letters = "Au", Gradient = "GreenGradient", InstalledMatch = "Audition" },
            new Download { Name = "Podcast", Description = "Dźwięk",
                           Url = "https://podcast.adobe.com/", Letters = "Pc", Gradient = "PrimaryGradient",
                           BuiltInIcon = "podcast.png", IconIsTile = true, WebLink = true },
            new Download { Name = "Premiere", Description = "Filmy",
                           Url = "https://www.adobe.com/download/premiere-pro", Letters = "Pr", Gradient = "PrimaryGradient", InstalledMatch = "Premiere" },
            new Download { Name = "Media Encoder", Description = "Filmy",
                           Url = "https://www.adobe.com/download/media-encoder", Letters = "Me", Gradient = "PrimaryGradient", InstalledMatch = "Media Encoder" },
        };

        private static readonly Download[] Others =
        {
            new Download { Name = "Blender", Description = "Grafika i animacja 3D (bezpłatny)",
                           Url = "https://www.blender.org/download/", Letters = "B", Gradient = "OrangeGradient", InstalledMatch = "Blender" },
            new Download { Name = "Audacity", Description = "Nagrywanie i edycja dźwięku (bezpłatny)",
                           Url = "https://www.audacityteam.org/download/", Letters = "A", Gradient = "PrimaryGradient", InstalledMatch = "Audacity" },
            new Download { Name = "Ścieżki", Description = "Ćwiczenia z grafiki wektorowej: pióro Béziera i łączenie kształtów",
                           Url = "https://github.com/KulawiakCKZiU/Curves/releases/latest", Letters = "Ś", Gradient = "PinkGradient",
                           InstalledMatch = "Ścieżki", BuiltInIcon = "sciezki.ico",
                           InstallManifest = "https://github.com/KulawiakCKZiU/Curves/releases/latest/download/latest.yml" },
        };

        // ---------- Informatyka (sekcje w podanej kolejności) ----------

        private static readonly (string Title, string Caption, Download[] Items)[] ItSections =
        {
            ("Aplikacje biurowe", null, new[]
            {
                new Download { Name = "Microsoft Office", Description = "Word, PowerPoint, Excel – instalacja po zalogowaniu kontem Microsoft (szkolnym)",
                               Url = "https://www.microsoft.com/pl-pl/microsoft-365/download-office", Letters = "O", Gradient = "OrangeGradient",
                               InstalledMatch = "Microsoft 365|Microsoft Office" },
                new Download { Name = "LibreOffice", Description = "Bezpłatne odpowiedniki: Writer, Impress, Calc",
                               Url = "https://www.libreoffice.org/download/download-libreoffice/?lang=pl", Letters = "Lo", Gradient = "GreenGradient",
                               InstalledMatch = "LibreOffice" },
                new Download { Name = "Google Workspace", Description = "for Education – Dokumenty, Prezentacje, Arkusze w przeglądarce",
                               Url = "https://edu.google.com/workspace-for-education/editions/education-fundamentals/", Letters = "G", Gradient = "CyanGradient",
                               ButtonLabel = "Otwórz stronę", WebLink = true },
            }),
            ("Programowanie", null, new[]
            {
                new Download { Name = "Scratch", Description = "Programowanie blokowe – aplikacja na komputer (bezpłatna)",
                               Url = "https://scratch.mit.edu/download", Letters = "S", Gradient = "OrangeGradient", InstalledMatch = "Scratch" },
                new Download { Name = "Python", Description = "Język programowania + edytor IDLE. Przy instalacji zaznacz „Add python.exe to PATH”",
                               Url = "https://www.python.org/downloads/", Letters = "Py", Gradient = "CyanGradient", InstalledMatch = "Python" },
                new Download { Name = "Visual Studio Code", Description = "Edytor kodu do Pythona, HTML/CSS i innych języków (bezpłatny)",
                               Url = "https://code.visualstudio.com/download", Letters = "VS", Gradient = "PrimaryGradient",
                               InstalledMatch = "Microsoft Visual Studio Code|Visual Studio Code" },
            }),
            ("Sieci komputerowe i systemy operacyjne", null, new[]
            {
                new Download { Name = "VirtualBox", Description = "Oracle VM – maszyny wirtualne do nauki systemów (bezpłatny)",
                               Url = "https://www.virtualbox.org/wiki/Downloads", Letters = "Vb", Gradient = "CyanGradient", InstalledMatch = "VirtualBox" },
                new Download { Name = "Cisco Packet Tracer", Description = "Symulator sieci – pobranie po zalogowaniu bezpłatnym kontem Cisco NetAcad",
                               Url = "https://www.netacad.com/resources/lab-downloads", Letters = "Pt", Gradient = "PrimaryGradient", InstalledMatch = "Packet Tracer" },
            }),
            ("Inne", null, new[]
            {
                new Download { Name = "GitHub", Description = "GitHub Desktop (graficzny) albo sam Git (wiersz poleceń)",
                               Letters = "Gh", Gradient = "PrimaryGradient", InstalledMatch = "GitHub Desktop|Git",
                               Variants = new[] { ("Desktop", "https://desktop.github.com/download/"), ("Git", "https://git-scm.com/downloads/win") } },
                SublimeText(),
                new Download { Name = "XAMPP", Description = "Serwer Apache + MySQL + PHP do nauki stron WWW",
                               Url = "https://www.apachefriends.org/pl/download.html", Letters = "X", Gradient = "OrangeGradient", InstalledMatch = "XAMPP" },
            }),
        };

        private static readonly Download Veyon =
            new Download { Name = "Veyon", Description = "Podgląd i sterowanie komputerami uczniów, prezentacja ekranu (bezpłatny). Zainstaluj na komputerze nauczyciela (Veyon Master) i na każdym stanowisku ucznia (Veyon Service).",
                           Url = "https://veyon.io/en/download/", Letters = "V", Gradient = "GreenGradient", InstalledMatch = "Veyon",
                           ButtonLabel = "Pobierz Veyon" };

        private static readonly Download[] Connection =
        {
            new Download { Name = "WinSCP", Description = "Przesyłanie plików na serwery i inne komputery (SFTP, FTP, SCP) – bezpłatny",
                           Url = "https://winscp.net/eng/download.php", Letters = "Ws", Gradient = "CyanGradient", InstalledMatch = "WinSCP" },
            new Download { Name = "PuTTY", Description = "Zdalny terminal SSH i Telnet, połączenia z urządzeniami sieciowymi – bezpłatny",
                           Url = "https://www.chiark.greenend.org.uk/~sgtatham/putty/latest.html", Letters = "Pu", Gradient = "PrimaryGradient", InstalledMatch = "PuTTY" },
        };

        private static readonly Download[] Utilities =
        {
            new Download { Name = "WinRAR", Description = "Pakowanie i rozpakowywanie archiwów (RAR, ZIP, 7z i inne) – polska wersja. Bezpłatny okres próbny, w szkole wymagana licencja",
                           Url = "https://www.win-rar.com/download.html?&L=9", Letters = "R", Gradient = "PrimaryGradient", InstalledMatch = "WinRAR",
                           MachineInstall = "winrar" },
            new Download { Name = "7-Zip", Description = "Pakowanie i rozpakowywanie archiwów (7z, ZIP, RAR i inne), z polskim menu – bezpłatny, także w szkołach",
                           Url = "https://www.7-zip.org/download.html", Letters = "7z", Gradient = "GreenGradient", InstalledMatch = "7-Zip",
                           MachineInstall = "7zip" },
        };

        private static Download SublimeText() =>
            new Download { Name = "Sublime Text", Description = "Edytor kodu (HTML, CSS) – wersja 3 lub nowsza 4",
                           Letters = "St", Gradient = "OrangeGradient", InstalledMatch = "Sublime Text",
                           Variants = new[] { ("ST 3", "https://www.sublimetext.com/3"), ("ST 4", "https://www.sublimetext.com/download") } };

        private IEnumerable<Download> All => new[] { CreativeCloud }.Concat(Adobe).Concat(Others)
            .Concat(ItSections.SelectMany(s => s.Items)).Concat(new[] { Veyon }).Concat(Utilities).Concat(Connection);

        private readonly MainWindow _main;
        private readonly RemoteScope _remote; // != null → komputery uczniów: stan instalacji u nich, strony otwierane u nich

        public DownloadsPage(MainWindow main) : this(main, null) { }

        internal DownloadsPage(MainWindow main, RemoteScope remote)
        {
            InitializeComponent();
            _main = main;
            _remote = remote;
            if (remote != null)
                PageCaption.Text = $"Oprogramowanie do zajęć {remote.On}: przy każdym programie widać, gdzie jest zainstalowany, " +
                                   "a „Pobierz” otwiera oficjalną stronę producenta w przeglądarce uczniów (na włączonych komputerach).";
            CreativeCloudHost.Content = MakeHeroCard(CreativeCloud);
            foreach (var d in Adobe) AdobeCards.Children.Add(MakeCompactCard(d));
            foreach (var d in Others) OtherCards.Children.Add(MakeCard(d));
            BuildSections(ITPanel, ItSections);
            var manageHeader = T("Zarządzanie pracownią", "H2");
            manageHeader.Margin = new Thickness(0, 24, 0, 10);
            ManagePanel.Children.Add(manageHeader);
            ManagePanel.Children.Add(MakeHeroCard(Veyon)); // duży kafelek jak Creative Cloud

            // Narzędzia wbudowane w Strażnika (bez pobierania z internetu) – instalowane na komputerze nauczyciela.
            if (remote == null) AddTools();

            // Programy narzędziowe – na komputerach uczniów instalowane jednym przyciskiem dla wszystkich kont.
            var utilitiesHeader = T("Programy narzędziowe", "H2");
            utilitiesHeader.Margin = new Thickness(0, 24, 0, 10);
            ManagePanel.Children.Add(utilitiesHeader);
            var utilities = new UniformGrid { Columns = 2, Margin = new Thickness(-7, 0, -7, 0) };
            foreach (var d in Utilities) utilities.Children.Add(MakeCard(d));
            ManagePanel.Children.Add(utilities);

            // Łączność – zwykłe kafelki pobierania, w siatce 2 kolumn (jak „Narzędzia pracowni”).
            var connectionHeader = T("Łączność", "H2");
            connectionHeader.Margin = new Thickness(0, 24, 0, 10);
            ManagePanel.Children.Add(connectionHeader);
            var connection = new UniformGrid { Columns = 2, Margin = new Thickness(-7, 0, -7, 0) };
            foreach (var d in Connection) connection.Children.Add(MakeCard(d));
            ManagePanel.Children.Add(connection);

            // Stan farmy (działa / nie działa) zmienia się poza Strażnikiem – odświeżamy, gdy zakładka jest widoczna.
            _farmTimer.Tick += (s, e) => { if (IsVisible && ManagePanel.IsVisible) RefreshRenderFarm(); };
            IsVisibleChanged += (s, e) => { if (IsVisible && _remote == null) _farmTimer.Start(); else _farmTimer.Stop(); };
            Loaded += (s, e) => Refresh();
        }

        private void AddTools()
        {
            var toolsHeader = T("Narzędzia pracowni", "H2");
            toolsHeader.Margin = new Thickness(0, 24, 0, 4);
            ManagePanel.Children.Add(toolsHeader);
            var toolsCaption = T("Instaluj na komputerze nauczyciela. Instalacja jednym kliknięciem.", "Caption");
            toolsCaption.TextWrapping = TextWrapping.Wrap;
            toolsCaption.Margin = new Thickness(0, 0, 0, 10);
            ManagePanel.Children.Add(toolsCaption);
            var tools = new UniformGrid { Columns = 2, Margin = new Thickness(-7, 0, -7, 0) }; // dwa kafelki na całą szerokość
            tools.Children.Add(MakeVeyonHostsCard());
            tools.Children.Add(MakeRenderFarmCard());
            ManagePanel.Children.Add(tools);
        }

        private void BuildSections(Panel host, (string Title, string Caption, Download[] Items)[] sections)
        {
            foreach (var (title, caption, items) in sections)
            {
                var header = T(title, "H2");
                header.Margin = new Thickness(0, 24, 0, caption == null ? 10 : 4);
                host.Children.Add(header);
                if (caption != null)
                {
                    var c = T(caption, "Caption");
                    c.TextWrapping = TextWrapping.Wrap;
                    c.Margin = new Thickness(0, 0, 0, 10);
                    host.Children.Add(c);
                }
                var grid = new UniformGrid { Columns = 3, Margin = new Thickness(-7, 0, -7, 0) };
                foreach (var d in items) grid.Children.Add(MakeCard(d));
                host.Children.Add(grid);
            }
        }

        // ---------- Farma renderująca Blender ----------

        private readonly System.Windows.Threading.DispatcherTimer _farmTimer =
            new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        private Border _farmPill;
        private TextBlock _farmStatus;
        private UniformGrid _farmButtons;
        private string _farmBusy; // != null → trwa instalacja/odinstalowanie (tekst postępu)
        private string _farmButtonsState;

        private Border MakeRenderFarmCard()
        {
            var tool = _farmTool = new Download { Name = RenderFarmService.Name, Letters = "Bl", Gradient = "OrangeGradient" };
            return MakeToolCard(tool,
                "Dzieli renderowanie z Blendera (animacje i obrazy) między komputery w sali. Uruchamiana ręcznie skrótem z pulpitu – " +
                "nie startuje z systemem. Wymaga Pythona (farma zaproponuje instalację).",
                out _farmPill, out _farmStatus, out _farmButtons, RefreshRenderFarm);
        }

        private void RefreshRenderFarm()
        {
            if (_farmButtons == null) return;
            bool installed = RenderFarmService.IsInstalled, running = installed && RenderFarmService.IsRunning;

            if (_farmBusy != null) SetPill(_farmPill, _farmStatus, "●  " + _farmBusy, Color.FromRgb(0xFF, 0xB5, 0x47));
            else if (!installed) SetPill(_farmPill, _farmStatus, "●  Nie zainstalowana · pobierana z GitHuba", Color.FromRgb(0xA2, 0x9E, 0xCB));
            else if (running) SetPill(_farmPill, _farmStatus, "●  Zainstalowana · farma działa", Color.FromRgb(0x2E, 0xE6, 0xA6));
            else SetPill(_farmPill, _farmStatus, "●  Zainstalowana · wyłączona", Color.FromRgb(0x2E, 0xE6, 0xA6));

            // Przyciski przebudowujemy tylko przy zmianie stanu (odświeżanie co 3 s nie może „mrugać”).
            string state = _farmBusy != null ? "busy" : !installed ? "none" : running ? "running" : "stopped";
            if (state == _farmButtonsState) return;
            _farmButtonsState = state;
            _farmButtons.Children.Clear();

            if (state == "busy") return;
            if (state == "none")
            {
                _farmButtons.Children.Add(ToolButton("Zainstaluj", "", "GhostButton", InstallRenderFarm));
                return;
            }
            _farmButtons.Children.Add(running
                ? ToolButton("Otwórz panel", "", "GhostButton", StartRenderFarm)
                : ToolButton("Włącz", "", "GhostButton", StartRenderFarm));
            var remove = ToolButton("Odinstaluj", "", "GhostButton", UninstallRenderFarm);
            remove.Margin = new Thickness(8, 0, 0, 0);
            _farmButtons.Children.Add(remove);
        }

        private void InstallRenderFarm()
        {
            _farmBusy = "Instalowanie…";
            RefreshRenderFarm();
            Task.Run(() =>
            {
                string error = null;
                try { RenderFarmService.Install(text => Dispatcher.BeginInvoke(new Action(() => { _farmBusy = text; RefreshRenderFarm(); }))); }
                catch (Exception ex) { error = ex.Message; }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _farmBusy = null;
                    RefreshRenderFarm();
                    if (error != null)
                        MessageDialog.Error(Window.GetWindow(this), "Nie udało się zainstalować farmy:\n" + error +
                                                                   "\n\nSprawdź połączenie z internetem (strony mogą być zablokowane w zakładce WWW).");
                    else
                        MessageDialog.Show(Window.GetWindow(this), DialogKind.Info, "Farma zainstalowana",
                            "Na pulpicie jest skrót „Farma renderujaca”. Farma nie uruchamia się sama – włącz ją skrótem albo przyciskiem „Włącz”, gdy będzie potrzebna.\n\n" +
                            "Przy pierwszym włączeniu farma skonfiguruje ten komputer (zapora, agent renderujący) – Windows zapyta o zgodę administratora.");
                }));
            });
        }

        private void StartRenderFarm()
        {
            RenderFarmService.Start();
            _farmTimer.Stop(); _farmTimer.Start(); // stan „działa” pojawi się przy najbliższym odświeżeniu
        }

        private void UninstallRenderFarm()
        {
            if (!MessageDialog.Confirm(Window.GetWindow(this), "Odinstalować farmę?",
                    "Zostanie zatrzymana i usunięta z tego komputera: program, skrót na pulpicie, agent renderujący tego komputera (z pobranym Blenderem) i reguły zapory.\n\n" +
                    "Folder „data” z renderami i hasłem stanowisk ZOSTANIE – po ponownej instalacji stanowiska uczniów połączą się bez reinstalacji.\n\n" +
                    "Uwaga: jeśli farma działa też z innego folderu na tym komputerze, straci ona agenta tego komputera.",
                    "Odinstaluj", danger: true))
                return;

            _farmBusy = "Odinstalowywanie…";
            RefreshRenderFarm();
            Task.Run(() =>
            {
                string kept = null, error = null;
                try { kept = RenderFarmService.Uninstall(); }
                catch (Exception ex) { error = ex.Message; }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _farmBusy = null;
                    RefreshRenderFarm();
                    if (error != null) MessageDialog.Error(Window.GetWindow(this), "Nie udało się odinstalować farmy:\n" + error);
                    else MessageDialog.Show(Window.GetWindow(this), DialogKind.Info, "Farma odinstalowana",
                        kept != null ? "Zachowano dane farmy (rendery, ustawienia):\n" + kept : "Farma została usunięta z tego komputera.");
                }));
            });
        }

        // ---------- Wspólny kafelek narzędzia ----------

        private Border MakeToolCard(Download tool, string description, out Border pill, out TextBlock status,
                                    out UniformGrid buttons, Action refresh)
        {
            // Grid zamiast poziomego StackPanel – tylko tak dłuższa nazwa zawija się zamiast obcinać.
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.Children.Add(MakeTile(tool, 44, 15));
            var title = T(tool.Name, "H2");
            title.Margin = new Thickness(14, 0, 0, 0);
            title.VerticalAlignment = VerticalAlignment.Center;
            title.TextWrapping = TextWrapping.Wrap;
            Grid.SetColumn(title, 1);
            header.Children.Add(title);

            status = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            pill = new Border { Style = (Style)FindResource("Pill"), Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 10, 0, 0), Child = status };
            buttons = new UniformGrid { Rows = 1, Margin = new Thickness(0, 14, 0, 0), VerticalAlignment = VerticalAlignment.Bottom };

            var body = new StackPanel();
            body.Children.Add(header);
            body.Children.Add(new TextBlock
            {
                Text = description, Style = (Style)FindResource("Caption"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0),
            });
            body.Children.Add(pill);

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(body);
            Grid.SetRow(buttons, 1);
            grid.Children.Add(buttons);

            var card = new Border { Style = (Style)FindResource("Card"), Margin = new Thickness(7), Padding = new Thickness(20), Child = grid };
            refresh();
            return card;
        }

        private static void SetPill(Border pill, TextBlock status, string text, Color color)
        {
            status.Text = text;
            status.Foreground = new SolidColorBrush(color);
            pill.Background = new SolidColorBrush(Color.FromArgb(0x2E, color.R, color.G, color.B));
        }

        // ---------- Adresy stanowisk Veyon (wbudowane) ----------

        private Border _veyonHostsPill;
        private TextBlock _veyonHostsStatus;
        private UniformGrid _veyonHostsButtons;

        private Border MakeVeyonHostsCard()
        {
            var tool = _veyonHostsTool = new Download { Name = VeyonHostsService.Name, Letters = "IP", Gradient = "CyanGradient" };
            return MakeToolCard(tool,
                "Co 3 minuty odszukuje stanowiska po adresie MAC i wpisuje ich aktualne IP do pliku hosts – Veyon nie gubi komputerów, gdy zmienia im się adres. Działa w tle od startu komputera.",
                out _veyonHostsPill, out _veyonHostsStatus, out _veyonHostsButtons, RefreshVeyonHosts);
        }

        private void RefreshVeyonHosts()
        {
            if (_veyonHostsButtons == null) return;
            bool installed = VeyonHostsService.IsInstalled;
            bool update = VeyonHostsService.UpdateAvailable;

            Color color;
            if (!installed)
            {
                _veyonHostsStatus.Text = "●  Nie zainstalowany · wersja " + VeyonHostsService.BundledVersion;
                color = Color.FromRgb(0xA2, 0x9E, 0xCB);
            }
            else if (update)
            {
                _veyonHostsStatus.Text = $"●  Dostępna aktualizacja: {VeyonHostsService.InstalledVersion} → {VeyonHostsService.BundledVersion}";
                color = Color.FromRgb(0xFF, 0xB5, 0x47);
            }
            else
            {
                _veyonHostsStatus.Text = "●  Zainstalowany · " + VeyonHostsService.InstalledVersion +
                                         (VeyonHostsService.IsTaskActive ? " · wyszukiwanie wł." : " · wyszukiwanie wył.");
                color = Color.FromRgb(0x2E, 0xE6, 0xA6);
            }
            _veyonHostsStatus.Foreground = new SolidColorBrush(color);
            _veyonHostsPill.Background = new SolidColorBrush(Color.FromArgb(0x2E, color.R, color.G, color.B));

            _veyonHostsButtons.Children.Clear();
            if (!installed)
                _veyonHostsButtons.Children.Add(ToolButton("Zainstaluj", "", "GhostButton", VeyonHostsService.Install));
            else
            {
                _veyonHostsButtons.Children.Add(update
                    ? ToolButton("Aktualizuj", "", "GhostButton", VeyonHostsService.Install)
                    : ToolButton("Otwórz", "", "GhostButton", VeyonHostsService.Open));
                var remove = ToolButton("Odinstaluj", "", "GhostButton", VeyonHostsService.Uninstall);
                remove.Margin = new Thickness(8, 0, 0, 0);
                _veyonHostsButtons.Children.Add(remove);
            }
        }

        /// <summary>Przycisk uruchamiający skrypt; po jego zamknięciu odświeżamy stan kafelka.</summary>
        private Button ToolButton(string label, string glyph, string style, Func<Process> action) =>
            ToolButton(label, glyph, style, () =>
            {
                var process = action();
                // Instalacja zapisuje plik od razu – odświeżamy teraz i jeszcze raz po zamknięciu okna skryptu.
                RefreshVeyonHosts();
                process.Exited += (ps, pe) => Dispatcher.BeginInvoke(new Action(RefreshVeyonHosts));
            });

        private Button ToolButton(string label, string glyph, string style, Action action)
        {
            var button = new Button
            {
                Style = (Style)FindResource(style),
                Height = 40,
                Padding = new Thickness(8, 0, 8, 0),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = glyph, Style = (Style)FindResource("Icon") },
                        new TextBlock { Text = label, Margin = new Thickness(8, 0, 0, 0) },
                    },
                },
            };
            button.Click += (s, e) =>
            {
                try { action(); }
                catch (Exception ex) { MessageDialog.Error(Window.GetWindow(this), "Nie udało się wykonać operacji:\n" + ex.Message); }
            };
            return button;
        }

        /// <summary>Wołane przy każdym wejściu na zakładkę: stan blokady stron i wykrycie zainstalowanych programów.</summary>
        public void Refresh()
        {
            if (_remote != null)
            {
                RefreshRemote();
                return;
            }
            RefreshVeyonHosts();
            BlockedBanner.Visibility = PolicyService.AreBrowsersBlocked() ? Visibility.Visible : Visibility.Collapsed;

            var items = All.ToList();
            // Wątek STA – ikony plików pobieramy funkcjami powłoki Windows (w puli wątków potrafią się zawiesić).
            var thread = new Thread(() =>
            {
                List<InstalledProgram> installed;
                try { installed = ProgramService.GetPrograms().Where(p => !p.IsStartupOnly).ToList(); }
                catch { installed = new List<InstalledProgram>(); }
                var matches = items.ToDictionary(d => d, d => FindInstalled(d, installed));
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    foreach (var d in items) ShowStatus(d, matches[d]);
                }));

                // Ikony: zainstalowany program → z jego pliku; inaczej → z oficjalnej strony (w pamięci).
                foreach (var d in items)
                {
                    var icon = LoadIcon(d, matches[d]);
                    if (icon != null) Dispatcher.BeginInvoke(new Action(() => SetIcon(d, icon, d.IconIsTile ? Brushes.Transparent : null, d.IconIsTile ? 1.0 : 0.68)));
                }

                // Narzędzia pracowni: farma – ikona jej aplikacji (zainstalowanej albo wbudowanej w Strażnika),
                // adresy stanowisk – ikona Konfiguratora Veyon (tak jak skrót tworzony przez sam skrypt).
                var farmIcon = ShellIcons.Load(RenderFarmService.ExePath, 96) ?? EmbeddedIcon("farma.ico");
                var veyonIcon = ShellIcons.Load(System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Veyon\veyon-configurator.exe"), 96);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_farmTool != null) SetIcon(_farmTool, farmIcon);
                    // Ikona konfiguratora to ciemny rysunek na przezroczystym tle – na ciemnym kafelku byłaby niewidoczna.
                    if (_veyonHostsTool != null) SetIcon(_veyonHostsTool, veyonIcon, LightIconBackground, scale: 1.05);
                }));
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        // ---------- Tryb zdalny ----------

        private async void RefreshRemote()
        {
            int blocked = _remote.Stations.Count(s => s.IsOnline && s.WebBlocked);
            BlockedBanner.Visibility = blocked > 0 ? Visibility.Visible : Visibility.Collapsed;
            BannerTitle.Text = $"Strony internetowe są zablokowane na {blocked} {UiHelpers.Plural(blocked, "komputerze", "komputerach", "komputerach")}";
            BannerText.Text = "Na czas pobierania odblokuj strony – instalatory pobierają pliki także z innych serwerów producenta.";
            BannerButton.Content = "Odblokuj strony";

            var items = All.ToList();
            // Ikony z oficjalnych stron (albo litery) – pliki programów są na komputerach uczniów.
            _ = Task.Run(() =>
            {
                foreach (var d in items)
                {
                    var icon = LoadIcon(d, null);
                    if (icon != null) Dispatcher.BeginInvoke(new Action(() => SetIcon(d, icon, d.IconIsTile ? Brushes.Transparent : null, d.IconIsTile ? 1.0 : 0.68)));
                }
            });

            var online = _remote.Stations.Where(s => s.IsOnline).ToList();
            var results = await _remote.SendAllAsync(new Dictionary<string, object> { ["op"] = "programs.list" }, online, timeoutMs: 120000);
            var perStation = results.Where(r => RemoteScope.Succeeded(r.Reply))
                .Select(r => (r.Station, Programs: Dto.FromList<InstalledProgram>(r.Reply.Data?["programs"]).Where(p => !p.IsStartupOnly).ToList()))
                .ToList();
            foreach (var d in items)
            {
                if (d.InstalledMatch == null) continue;
                var found = perStation.Select(p => (p.Station, Match: FindInstalled(d, p.Programs))).Where(x => x.Match != null).ToList();
                ShowRemoteStatus(d, found, perStation.Select(p => p.Station).ToList());
            }
        }

        /// <summary>„Zainstalowany na 12 z 14” (podpowiedź: wersje i komputery bez programu).</summary>
        private static void ShowRemoteStatus(Download d, List<(Station Station, InstalledProgram Match)> found, List<Station> checkedStations)
        {
            if (found.Count == 0 || checkedStations.Count == 0) { d.StatusPill.Visibility = Visibility.Collapsed; return; }
            d.StatusPill.Visibility = Visibility.Visible;
            bool all = found.Count == checkedStations.Count;
            d.StatusText.Text = d.Compact ? $"●  {found.Count}/{checkedStations.Count}"
                : all ? $"●  Zainstalowany na wszystkich ({found.Count})" : $"●  Zainstalowany na {found.Count} z {checkedStations.Count}";
            var missing = checkedStations.Where(st => !found.Any(f => f.Station == st)).Select(st => st.Name).ToList();
            d.StatusPill.ToolTip = string.Join("\n", found.GroupBy(f => f.Match.Name + (f.Match.Version.Length > 0 ? " " + f.Match.Version : ""))
                    .Select(g => $"{g.Key}: {string.Join(", ", g.Select(x => x.Station.Name))}"))
                + (missing.Count > 0 ? "\n\nBrak na: " + string.Join(", ", missing) : "");
        }

        private static InstalledProgram FindInstalled(Download d, List<InstalledProgram> installed)
        {
            if (d.InstalledMatch == null) return null;
            // Całe słowa: „Git” nie może pasować do „Dell Digital…”, a „Scratch” do „ScratchJr”.
            var patterns = d.InstalledMatch.Split('|')
                .Select(n => new System.Text.RegularExpressions.Regex(
                    @"(?<![\p{L}\p{N}])" + System.Text.RegularExpressions.Regex.Escape(n) + @"(?![\p{L}\p{N}])",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                .ToList();
            return installed
                .Where(p => patterns.Any(r => r.IsMatch(p.Name)))
                .OrderByDescending(p => p.Version)
                .FirstOrDefault();
        }

        private static ImageSource LoadIcon(Download d, InstalledProgram match)
        {
            var sources = new List<string>();
            SiteIcons.TryGetValue(d.Name, out string url);
            if (url != null && PreferSiteIcon.Contains(d.Name)) sources.Add(url);
            if (match != null)
            {
                if (match.MainExe != null) sources.Add(match.MainExe);
                if (match.IconPath != null) sources.Add(match.IconPath);
            }
            if (url != null && !sources.Contains(url)) sources.Add(url);
            if (d.BuiltInIcon != null) sources.Add("res:" + d.BuiltInIcon);

            foreach (var source in sources)
            {
                lock (IconCache)
                    if (IconCache.TryGetValue(source, out var cached)) { if (cached != null) return cached; continue; }

                ImageSource icon = source.StartsWith("https://") ? DownloadIcon(source)
                    : source.StartsWith("res:") ? EmbeddedIcon(source.Substring(4)) : ShellIcons.Load(source, 96);
                lock (IconCache) IconCache[source] = icon;
                if (icon != null) return icon;
            }
            return null;
        }

        private Download _farmTool, _veyonHostsTool;

        /// <summary>Ikona wbudowana w Strażnika (EmbeddedResource) – największa klatka pliku .ico.</summary>
        private static ImageSource EmbeddedIcon(string name)
        {
            try
            {
                using (var stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
                {
                    var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    var best = decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
                    best.Freeze();
                    return best;
                }
            }
            catch { return null; }
        }

        /// <summary>Ikona ze strony (PNG albo ICO – bierzemy największą klatkę). Tylko w pamięci.</summary>
        private static ImageSource DownloadIcon(string url)
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.UserAgent = "StraznikPracowni";
                request.Timeout = request.ReadWriteTimeout = 8000;
                byte[] data;
                using (var response = request.GetResponse())
                using (var stream = response.GetResponseStream())
                using (var memory = new System.IO.MemoryStream())
                {
                    stream.CopyTo(memory);
                    if (memory.Length > 512 * 1024) return null; // to nie jest ikona
                    data = memory.ToArray();
                }
                var decoder = BitmapDecoder.Create(new System.IO.MemoryStream(data),
                    BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var best = decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
                best.Freeze();
                return best;
            }
            catch { return null; } // brak internetu / zablokowane strony → zostają litery
        }

        private static void ShowStatus(Download d, InstalledProgram match)
        {
            if (d.InstalledMatch == null) return;
            if (match == null)
            {
                d.StatusPill.Visibility = Visibility.Collapsed;
                return;
            }
            d.StatusPill.Visibility = Visibility.Visible;
            // Małe kafelki Adobe: sama wersja (pełny opis w podpowiedzi), żeby nic się nie obcinało.
            d.StatusText.Text = d.Compact && match.Version.Length > 0
                ? "●  " + match.Version
                : "●  Zainstalowany" + (match.Version.Length > 0 ? " · " + match.Version : "");
            d.StatusPill.ToolTip = "Zainstalowany: " + match.Name + (match.Version.Length > 0 ? " " + match.Version : "");
        }

        // ---------- Karty programów ----------

        private TextBlock T(string text, string style) => new TextBlock { Text = text, Style = (Style)FindResource(style) };

        /// <summary>Kafelek z literami; gdy wczytamy prawdziwą ikonę programu, <see cref="SetIcon"/> go podmienia.</summary>
        private Border MakeTile(Download d, double size, double fontSize)
        {
            d.Tile = new Border
            {
                Style = (Style)FindResource("IconTile"),
                Width = size, Height = size, CornerRadius = new CornerRadius(size * 0.3),
                Background = (Brush)FindResource(d.Gradient),
                Child = new TextBlock
                {
                    Text = d.Letters, FontWeight = FontWeights.Bold, FontSize = fontSize, Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            d.TileSize = size;
            return d.Tile;
        }

        private static readonly Brush IconBackground = Frozen(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
        private static readonly Brush LightIconBackground = Frozen(Color.FromRgb(0xF2, 0xF2, 0xF7));

        private static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        /// <param name="background">tło kafelka; domyślnie półprzezroczyste (dla ciemnych ikon – jasne)</param>
        /// <param name="scale">część kafelka zajęta przez ikonę (ikony z dużym pustym marginesem – więcej)</param>
        private static void SetIcon(Download d, ImageSource icon, Brush background = null, double scale = 0.68)
        {
            if (d.Tile == null || icon == null) return;
            d.Tile.Background = background ?? IconBackground;
            d.Tile.Child = new Image
            {
                Source = icon,
                Width = d.TileSize * scale, Height = d.TileSize * scale,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            RenderOptions.SetBitmapScalingMode(d.Tile.Child, BitmapScalingMode.HighQuality);
        }

        /// <summary>Zielona etykieta „Zainstalowany · wersja” (ukryta, dopóki nie wykryjemy programu).</summary>
        private Border MakeStatus(Download d, Thickness margin)
        {
            d.StatusText = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("GreenBrush"),
                                           TextTrimming = TextTrimming.CharacterEllipsis };
            d.StatusPill = new Border
            {
                Style = (Style)FindResource("Pill"),
                Background = new SolidColorBrush(Color.FromArgb(0x2E, 0x2E, 0xE6, 0xA6)),
                Padding = new Thickness(10, 3, 10, 3),
                Margin = margin,
                Child = d.StatusText,
                Visibility = Visibility.Collapsed,
            };
            return d.StatusPill;
        }

        /// <summary>Strzałka w dół – pobieranie; okno ze strzałką – otwarcie strony do pracy w przeglądarce.</summary>
        private const string DownloadGlyph = "\uE896", OpenSiteGlyph = "\uE8A7";

        private Button MakeButton(string label, string url, string style = "GhostButton", string glyph = DownloadGlyph)
        {
            var button = new Button
            {
                Style = (Style)FindResource(style),
                Height = 40,
                Tag = url,
                ToolTip = url,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = glyph, Style = (Style)FindResource("Icon") },
                        new TextBlock { Text = label, Margin = new Thickness(10, 0, 0, 0) },
                    },
                },
            };
            button.Click += Download_Click;
            return button;
        }

        /// <summary>Duży, szeroki kafelek Creative Cloud.</summary>
        private Border MakeHeroCard(Download d)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var tile = MakeTile(d, 72, 26);
            tile.Background = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));

            var text = new StackPanel { Margin = new Thickness(22, 0, 22, 0), VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = d.Name, FontSize = 24, FontWeight = FontWeights.Bold });
            text.Children.Add(new TextBlock { Text = d.Description, TextWrapping = TextWrapping.Wrap, Opacity = 0.9, Margin = new Thickness(0, 4, 0, 0) });
            text.Children.Add(MakeStatus(d, new Thickness(0, 10, 0, 0)));
            // Zielona jak na zwykłych kafelkach, ale na ciemniejszym tle – na fioletowym gradiencie jasna zieleń by się zlewała.
            d.StatusPill.Background = new SolidColorBrush(Color.FromArgb(0x8C, 0x06, 0x2E, 0x24));
            d.StatusPill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x2E, 0xE6, 0xA6));
            d.StatusPill.BorderThickness = new Thickness(1);

            var button = MakeButton(d.ButtonLabel, d.Url, glyph: d.WebLink ? OpenSiteGlyph : DownloadGlyph);
            button.Background = Brushes.White;
            button.Foreground = new SolidColorBrush(Color.FromRgb(0x4B, 0x2B, 0xFF));
            button.Height = 46;
            button.VerticalAlignment = VerticalAlignment.Center;

            grid.Children.Add(tile);
            Grid.SetColumn(text, 1); grid.Children.Add(text);
            Grid.SetColumn(button, 2); grid.Children.Add(button);

            return new Border
            {
                Background = (Brush)FindResource("HeroGradient"),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(22),
                Padding = new Thickness(26, 24, 26, 24),
                Child = grid,
            };
        }

        /// <summary>Mały kafelek programu Adobe: ikona, nazwa, wersja i przycisk pobierania z samą ikoną.</summary>
        private Border MakeCompactCard(Download d)
        {
            d.Compact = true;
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = new StackPanel { Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = d.Name, FontWeight = FontWeights.SemiBold, FontSize = 15, TextTrimming = TextTrimming.CharacterEllipsis });
            text.Children.Add(new TextBlock { Text = d.Description, Style = (Style)FindResource("Caption"), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = d.Description });
            text.Children.Add(MakeStatus(d, new Thickness(0, 6, 0, 0)));

            var button = new Button
            {
                Style = (Style)FindResource("IconGhostButton"),
                Width = 40, Height = 40,
                Content = d.WebLink ? OpenSiteGlyph : DownloadGlyph,
                Tag = d.Url,
                ToolTip = (d.WebLink ? "Otwórz stronę: " : "Pobierz ") + d.Name,
                VerticalAlignment = VerticalAlignment.Center,
            };
            button.Click += Download_Click;

            grid.Children.Add(MakeTile(d, 40, 14));
            Grid.SetColumn(text, 1); grid.Children.Add(text);
            Grid.SetColumn(button, 2); grid.Children.Add(button);

            return new Border { Style = (Style)FindResource("Card"), Margin = new Thickness(7), Padding = new Thickness(14, 12, 12, 12), Child = grid };
        }

        /// <summary>Zwykły kafelek (pozostałe programy). Kilka wariantów = kilka przycisków obok siebie.</summary>
        private Border MakeCard(Download d)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(MakeTile(d, 44, 16));
            var title = T(d.Name, "H2");
            title.Margin = new Thickness(14, 0, 0, 0);
            title.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(title);

            var body = new StackPanel();
            body.Children.Add(header);
            body.Children.Add(new TextBlock
            {
                Text = d.Description, Style = (Style)FindResource("Caption"),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0), MinHeight = 34,
            });
            body.Children.Add(MakeStatus(d, new Thickness(0, 10, 0, 0)));

            var variants = d.Variants ?? new[] { (d.ButtonLabel, d.Url) };
            if (_remote != null && d.InstallManifest != null) variants = new[] { ("Zainstaluj", InstallPrefix + d.InstallManifest) };
            if (_remote != null && d.MachineInstall != null) variants = new[] { ("Zainstaluj", InstallPrefix + MachinePrefix + d.MachineInstall) };
            var buttons = new UniformGrid { Rows = 1, Columns = variants.Length, Margin = new Thickness(0, 14, 0, 0), VerticalAlignment = VerticalAlignment.Bottom };
            for (int i = 0; i < variants.Length; i++)
            {
                var b = MakeButton(variants[i].Item1, variants[i].Item2, glyph: d.WebLink ? OpenSiteGlyph : DownloadGlyph);
                if (variants.Length > 1) b.Padding = new Thickness(6, 0, 6, 0); // dwa przyciski obok siebie – mniej marginesu
                if (i > 0) b.Margin = new Thickness(8, 0, 0, 0);
                buttons.Children.Add(b);
            }

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(body);
            Grid.SetRow(buttons, 1);
            grid.Children.Add(buttons);

            return new Border { Style = (Style)FindResource("Card"), Margin = new Thickness(7), Padding = new Thickness(20), Child = grid };
        }

        /// <summary>
        /// Otwiera stronę w domyślnej przeglądarce. Przez Eksplorator, a nie bezpośrednio – program działa jako
        /// administrator, a przeglądarka (i pobrane pliki) powinna działać ze zwykłymi uprawnieniami.
        /// </summary>
        private const string InstallPrefix = "install:", MachinePrefix = "machine:";

        private async void Download_Click(object sender, RoutedEventArgs e)
        {
            string url = (string)((Button)sender).Tag;
            if (_remote != null && url.StartsWith(InstallPrefix))
            {
                await InstallRemoteAsync((Button)sender, url.Substring(InstallPrefix.Length));
                return;
            }
            if (_remote != null)
            {
                var online = _remote.Stations.Where(s => s.IsOnline).ToList();
                if (online.Count == 0)
                {
                    MessageDialog.Warning(Window.GetWindow(this), "Żaden z komputerów nie jest teraz włączony.");
                    return;
                }
                var results = await _remote.SendAllAsync(new Dictionary<string, object> { ["op"] = "web.open", ["url"] = url }, online);
                if (results.Any(r => !RemoteScope.Succeeded(r.Reply) || r.Reply.Warnings.Count > 0))
                    MessageDialog.Show(Window.GetWindow(this), DialogKind.Warning, "Otwieranie strony", RemoteScope.Summary(results, "Otwarto stronę"));
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + url + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageDialog.Error(Window.GetWindow(this), "Nie udało się otworzyć przeglądarki:\n" + ex.Message + "\n\nAdres: " + url);
            }
        }

        /// <summary>Instalacja na włączonych komputerach (agent pobiera najnowszą wersję i instaluje ją uczniowi).</summary>
        private async Task InstallRemoteAsync(Button button, string manifest)
        {
            bool machine = manifest.StartsWith(MachinePrefix);
            var d = machine ? All.First(x => x.MachineInstall == manifest.Substring(MachinePrefix.Length))
                            : All.First(x => x.InstallManifest == manifest);
            var online = _remote.Stations.Where(s => s.IsOnline).ToList();
            if (online.Count == 0)
            {
                MessageDialog.Warning(Window.GetWindow(this), "Żaden z komputerów nie jest teraz włączony.");
                return;
            }
            if (machine)
            {
                string on = online.Count == 1 ? "komputerze " + online[0].Name
                    : $"{online.Count} {UiHelpers.Plural(online.Count, "komputerze", "komputerach", "komputerach")}";
                if (!MessageDialog.Confirm(Window.GetWindow(this), "Zainstalować " + d.Name + "?",
                        $"Na {on} agent pobierze od producenta najnowszą wersję programu „{d.Name}”, sprawdzi, czy instalator " +
                        "jest oryginalny, i zainstaluje go bez pytań dla wszystkich kont (nie trzeba nikogo logować).\n\n" +
                        "Tam, gdzie ta wersja już jest, nic się nie zmieni.", "Zainstaluj")) return;
                await RunInstallAsync(button, d, online, new Dictionary<string, object>
                    { ["op"] = "programs.installMachine", ["program"] = d.MachineInstall });
                return;
            }
            var noUser = online.Where(s => string.IsNullOrEmpty(s.User)).ToList();
            string where = online.Count == 1 ? "komputerze " + online[0].Name
                : $"{online.Count} {UiHelpers.Plural(online.Count, "komputerze", "komputerach", "komputerach")}";
            if (!MessageDialog.Confirm(Window.GetWindow(this), "Zainstalować " + d.Name + "?",
                    $"Na {where} agent pobierze najnowszą wersję programu „{d.Name}” i zainstaluje ją bez pytań " +
                    "na koncie zalogowanego ucznia (skrót na pulpicie i w menu Start).\n\n" +
                    "Program instaluje się dla jednego konta – jeśli uczniowie logują się na różne konta, zainstaluj go na każdym." +
                    (noUser.Count > 0 ? "\n\nNikt nie jest zalogowany na: " + string.Join(", ", noUser.Select(s => s.Name)) + " – te komputery zostaną pominięte." : ""),
                    "Zainstaluj")) return;

            var targets = online.Except(noUser).ToList();
            if (targets.Count == 0) return;
            await RunInstallAsync(button, d, targets, new Dictionary<string, object>
                { ["op"] = "programs.install", ["manifest"] = manifest, ["name"] = d.Name });
        }

        private async Task RunInstallAsync(Button button, Download d, List<Station> targets, Dictionary<string, object> request)
        {
            var content = button.Content;
            button.IsEnabled = false;
            button.Content = $"Instaluję na {targets.Count}…";
            try
            {
                var results = await _remote.SendAllAsync(request, targets, timeoutMs: 15 * 60 * 1000);
                int ok = results.Count(r => RemoteScope.Succeeded(r.Reply));
                MessageDialog.Show(Window.GetWindow(this), ok == results.Count ? DialogKind.Info : DialogKind.Warning, "Instalacja: " + d.Name,
                    RemoteScope.Summary(results, "Zainstalowano"));
            }
            finally
            {
                button.Content = content;
                button.IsEnabled = true;
            }
            RefreshRemote(); // „Zainstalowany na X z Y”
        }

        private void Tab_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsInitialized || ManagePanel == null) return;
            GraphicsPanel.Visibility = TabGraphics.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ITPanel.Visibility = TabIT.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ManagePanel.Visibility = TabManage.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void GoToWeb_Click(object sender, RoutedEventArgs e)
        {
            if (_remote == null) { _main.ShowWeb(); return; }
            var blocked = _remote.Stations.Where(s => s.IsOnline && s.WebBlocked).ToList();
            if (!MessageDialog.Confirm(Window.GetWindow(this), "Odblokować strony?",
                    $"Blokada stron zostanie zdjęta na: {string.Join(", ", blocked.Select(s => s.Name))}.\n\nPo pobraniu możesz ją włączyć ponownie przyciskiem „WWW” w zakładce Pracownia.",
                    "Odblokuj strony"))
                return;
            var results = await _remote.SendAllAsync(new Dictionary<string, object> { ["op"] = "web.unblock" }, blocked);
            foreach (var (st, reply) in results) st.Apply(reply);
            if (results.Any(r => !RemoteScope.Succeeded(r.Reply)))
                MessageDialog.Show(Window.GetWindow(this), DialogKind.Warning, "Odblokowanie stron", RemoteScope.Summary(results));
            RefreshRemote();
        }
    }
}
