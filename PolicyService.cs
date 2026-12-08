using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace StraznikPracowni
{
    /// <summary>
    /// Zapis zasad (policies) – działają dla WSZYSTKICH kont na komputerze,
    /// zostają po zamknięciu programu i po restarcie, a zmienić je może tylko administrator.
    /// Przeglądarki: HKLM. Tapeta: HKCU każdego konta (Windows czyta te zasady tylko stamtąd).
    /// </summary>
    internal static class PolicyService
    {
        private const string ChromeKey = @"SOFTWARE\Policies\Google\Chrome";
        private const string EdgeKey = @"SOFTWARE\Policies\Microsoft\Edge";
        private const string OperaKey = @"SOFTWARE\Policies\Opera Software\Opera";
        private const string FirefoxFilterKey = @"SOFTWARE\Policies\Mozilla\Firefox\WebsiteFilter";

        // Przeglądarki oparte na Chromium – przyjmują te same zasady URLBlocklist/URLAllowlist.
        private static readonly string[] ChromiumRoots = { ChromeKey, EdgeKey, OperaKey };

        // Blokada zmiany tapety – ta sama ścieżka w HKLM i w HKCU każdego konta.
        private const string ActiveDesktopKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\ActiveDesktop";
        private const string NoChangingWallpaper = "NoChangingWallPaper";

        // Wymuszona tapeta (zasada „Pulpit: tapeta pulpitu”) – Windows czyta ją TYLKO z HKCU,
        // dlatego wpisujemy ją do profilu każdego konta (UserHives). Z HKLM jedynie ją sprzątamy
        // (wersje 1.0 zapisywały ją tam błędnie).
        private const string SystemPolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        private const string WallpaperValue = "Wallpaper";
        private const string WallpaperStyleValue = "WallpaperStyle";

        // Zapamiętany wybór tapety (do wyświetlania stanu).
        private const string AppKey = @"SOFTWARE\StraznikPracowni";
        private const string WallpaperChoiceValue = "WallpaperChoice";  // brak = bez zmian, "#RRGGBB" = kolor, inaczej ścieżka obrazu
        private const string WallpaperLockedValue = "WallpaperLocked";
        private const string WallpaperModeValue = "WallpaperMode";      // stary znacznik (lock/black) – tylko odczyt i sprzątanie

        // Procesy przeglądarek zamykane przy zmianie blokady (Opera i Opera GX to „opera”).
        private static readonly string[] BrowserProcesses = { "chrome", "msedge", "firefox", "opera" };

        // Jednolite kolory zapisujemy jako obraz (zasada wymuszonej tapety przyjmuje tylko plik).
        private static readonly string WallpaperFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "StraznikPracowni");
        private const string UserDesktopKey = @"Control Panel\Desktop";

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern bool SystemParametersInfo(uint action, uint uParam, string vParam, uint winIni);

        private const uint SPI_SETDESKWALLPAPER = 0x0014;
        private const uint SPIF_UPDATEINIFILE = 0x01;
        private const uint SPIF_SENDWININICHANGE = 0x02;

        private static RegistryKey OpenHklm() =>
            RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

        // ---------- Przeglądarki ----------

        /// <summary>Blokuje wszystkie strony; <paramref name="allowedDomains"/> to wyjątki (np. „wikipedia.org”).</summary>
        public static void BlockBrowsers(IList<string> allowedDomains)
        {
            using (var hklm = OpenHklm())
            {
                foreach (var root in ChromiumRoots)
                {
                    WriteList(hklm, root + @"\URLBlocklist", new[] { "*" });
                    WriteList(hklm, root + @"\URLAllowlist", allowedDomains);
                }

                // Firefox: format „match pattern” – domena + jej subdomeny
                hklm.DeleteSubKeyTree(FirefoxFilterKey, false);
                WriteList(hklm, FirefoxFilterKey + @"\Block", new[] { "<all_urls>" });
                WriteList(hklm, FirefoxFilterKey + @"\Exceptions",
                    allowedDomains.SelectMany(d => new[] { $"*://{d}/*", $"*://*.{d}/*" }).ToList());
            }
        }

        public static void UnblockBrowsers()
        {
            using (var hklm = OpenHklm())
            {
                foreach (var root in ChromiumRoots)
                {
                    hklm.DeleteSubKeyTree(root + @"\URLBlocklist", false);
                    hklm.DeleteSubKeyTree(root + @"\URLAllowlist", false);
                }
                hklm.DeleteSubKeyTree(FirefoxFilterKey, false);
            }
        }

        public static bool AreBrowsersBlocked()
        {
            using (var hklm = OpenHklm())
                return ReadList(hklm, ChromeKey + @"\URLBlocklist").Contains("*")
                    || ReadList(hklm, EdgeKey + @"\URLBlocklist").Contains("*");
        }

        /// <summary>Aktualne wyjątki – czytane z rejestru, więc nie potrzebujemy osobnego pliku ustawień.</summary>
        public static List<string> ReadAllowedDomains()
        {
            using (var hklm = OpenHklm())
                return ReadList(hklm, ChromeKey + @"\URLAllowlist");
        }

        /// <summary>Zamyka otwarte przeglądarki wszystkich użytkowników, żeby zmiana zadziałała od razu.</summary>
        public static void CloseBrowsers()
        {
            foreach (var name in BrowserProcesses)
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); } catch { /* proces mógł się już zamknąć */ }
                    finally { p.Dispose(); }
                }
        }

        /// <summary>„https://www.Example.com/abc” → „www.example.com”.</summary>
        public static string NormalizeDomain(string input)
        {
            var s = (input ?? "").Trim().ToLowerInvariant();
            int scheme = s.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0) s = s.Substring(scheme + 3);
            int slash = s.IndexOf('/');
            if (slash >= 0) s = s.Substring(0, slash);
            return s;
        }

        // ---------- Tapeta ----------

        // Każda metoda zwraca listę problemów z poszczególnymi kontami (pusta = sukces).

        /// <summary>
        /// Ustawia tło dla wszystkich kont. <paramref name="choice"/>: null = bez zmian (tapeta ucznia zostaje),
        /// „#RRGGBB” = jednolity kolor, inaczej ścieżka obrazu. <paramref name="locked"/> = uczeń nie może zmienić tapety
        /// (wybrane tło jest wtedy wymuszone zasadą). Bez blokady wybrane tło jest tylko ustawione – uczeń może je zmienić.
        /// Na bieżącym koncie zmiana działa od razu, na pozostałych – przy następnym logowaniu.
        /// </summary>
        public static List<string> ApplyWallpaper(string choice, bool locked)
        {
            string image = choice == null ? null
                : choice.StartsWith("#") ? CreateColorWallpaperFile(choice)
                : choice;

            // Komputer: zapamiętany wybór, blokada w HKLM (dodatkowe zabezpieczenie), sprzątanie starych wpisów.
            using (var hklm = OpenHklm())
            {
                using (var app = hklm.CreateSubKey(AppKey))
                {
                    if (choice != null) app.SetValue(WallpaperChoiceValue, choice, RegistryValueKind.String);
                    else app.DeleteValue(WallpaperChoiceValue, false);
                    app.SetValue(WallpaperLockedValue, locked ? 1 : 0, RegistryValueKind.DWord);
                    app.DeleteValue(WallpaperModeValue, false);
                }
                SetNoChangingWallpaper(hklm, locked);
                SetForcedWallpaper(hklm, null); // wersja 1.0 zapisywała tu zasadę błędnie
            }

            var errors = UserHives.ForEach(hkcu =>
            {
                SetNoChangingWallpaper(hkcu, locked);
                SetForcedWallpaper(hkcu, locked ? image : null);
                if (image != null)
                    using (var desk = hkcu.CreateSubKey(UserDesktopKey))
                    {
                        desk.SetValue("WallPaper", image, RegistryValueKind.String);
                        desk.SetValue("WallpaperStyle", "10", RegistryValueKind.String); // wypełnij ekran
                        desk.SetValue("TileWallpaper", "0", RegistryValueKind.String);
                    }
            });

            if (image != null)
                SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, image, SPIF_UPDATEINIFILE | SPIF_SENDWININICHANGE);
            return errors;
        }

        /// <summary>Zapamiętany wybór tapety: Choice (null/„#RRGGBB”/ścieżka) i czy zmiana jest zablokowana.</summary>
        public static (string Choice, bool Locked) GetWallpaperState()
        {
            using (var hklm = OpenHklm())
            {
                using (var app = hklm.OpenSubKey(AppKey))
                {
                    if (app?.GetValue(WallpaperLockedValue) is int locked)
                        return (app.GetValue(WallpaperChoiceValue) as string, locked == 1);

                    // Zapis ze starszej wersji programu.
                    string mode = app?.GetValue(WallpaperModeValue) as string;
                    if (mode == "black") return ("#000000", true);
                    if (mode == "lock") return (null, true);
                }

                // Blokada z wersji 1.0 (bez żadnego znacznika).
                using (var active = hklm.OpenSubKey(ActiveDesktopKey))
                    return (null, active?.GetValue(NoChangingWallpaper) is int v && v == 1);
            }
        }

        /// <summary><paramref name="root"/> to HKLM albo gałąź HKCU konkretnego konta.</summary>
        private static void SetNoChangingWallpaper(RegistryKey root, bool locked)
        {
            if (locked)
                using (var key = root.CreateSubKey(ActiveDesktopKey))
                    key.SetValue(NoChangingWallpaper, 1, RegistryValueKind.DWord);
            else
                using (var key = root.OpenSubKey(ActiveDesktopKey, true))
                    key?.DeleteValue(NoChangingWallpaper, false);
        }

        /// <summary>Ustawia (lub dla null usuwa) zasadę wymuszonej tapety.</summary>
        private static void SetForcedWallpaper(RegistryKey root, string imagePath)
        {
            if (imagePath != null)
                using (var key = root.CreateSubKey(SystemPolicyKey))
                {
                    key.SetValue(WallpaperValue, imagePath, RegistryValueKind.String);
                    key.SetValue(WallpaperStyleValue, "10", RegistryValueKind.String); // 10 = wypełnij ekran
                }
            else
                using (var key = root.OpenSubKey(SystemPolicyKey, true))
                {
                    key?.DeleteValue(WallpaperValue, false);
                    key?.DeleteValue(WallpaperStyleValue, false);
                }
        }

        /// <summary>Tworzy plik PNG Full HD w jednolitym kolorze („#RRGGBB”) i zwraca jego ścieżkę.</summary>
        private static string CreateColorWallpaperFile(string hex)
        {
            Directory.CreateDirectory(WallpaperFolder);
            string path = WallpaperImagePath(hex);
            using (var bmp = new Bitmap(1920, 1080))
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(ColorTranslator.FromHtml(hex));
                bmp.Save(path, ImageFormat.Png);
            }
            return path;
        }

        /// <summary>Plik obrazu, który odpowiada wyborowi tapety („#RRGGBB” → wygenerowany PNG, inaczej sama ścieżka).</summary>
        public static string WallpaperImagePath(string choice) =>
            choice == null ? null
            : choice.StartsWith("#") ? Path.Combine(WallpaperFolder, "tapeta_" + choice.TrimStart('#').ToLowerInvariant() + ".png")
            : choice;

        /// <summary>Tapety systemowe Windows (i producenta komputera) z folderu C:\Windows\Web\Wallpaper.</summary>
        public static List<string> GetSystemWallpapers()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Web\Wallpaper");
            if (!Directory.Exists(root)) return new List<string>();
            return Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
                .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                .Where(f => new FileInfo(f).Length > 100 * 1024) // pomijamy małe obrazki zastępcze
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // ---------- Pomocnicze ----------

        /// <summary>Zasady-listy w rejestrze: podklucz z wartościami „1”, „2”, … (typ REG_SZ).</summary>
        private static void WriteList(RegistryKey hklm, string path, IList<string> items)
        {
            hklm.DeleteSubKeyTree(path, false);
            if (items.Count == 0) return;
            using (var key = hklm.CreateSubKey(path))
                for (int i = 0; i < items.Count; i++)
                    key.SetValue((i + 1).ToString(), items[i], RegistryValueKind.String);
        }

        private static List<string> ReadList(RegistryKey hklm, string path)
        {
            using (var key = hklm.OpenSubKey(path))
            {
                if (key == null) return new List<string>();
                return key.GetValueNames()
                    .OrderBy(n => int.TryParse(n, out int i) ? i : int.MaxValue)
                    .Select(n => key.GetValue(n) as string)
                    .Where(v => !string.IsNullOrEmpty(v))
                    .ToList();
            }
        }
    }
}
