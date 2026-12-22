using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using Microsoft.Win32;

namespace StraznikPracowni
{
    /// <summary>Co wyczyścić (wybór z zakładki „Czyszczenie”).</summary>
    internal sealed class CleanupOptions
    {
        public List<LocalAccount> Accounts = new List<LocalAccount>();
        public bool DeleteAccounts;     // true = usuń konta z profilami; false = zostaw konta, wyczyść ich pliki
        public bool BrowserData;        // przy czyszczeniu plików: także dane przeglądarek
        public bool RecycleBin;
        public bool TempFiles;
        public bool PublicFiles;
    }

    /// <summary>Wynik czyszczenia do pokazania nauczycielowi.</summary>
    internal sealed class CleanupReport
    {
        public int Files;               // usunięte pliki
        public int Skipped;             // pliki, których nie dało się usunąć (np. w użyciu)
        public long Bytes;              // rozmiar usuniętych plików
        public List<string> Done = new List<string>();
        public List<string> Errors = new List<string>();
    }

    /// <summary>
    /// Czyszczenie komputera na koniec roku. Programy zainstalowane dla całego komputera NIE są ruszane.
    /// Usuwamy wyłącznie w dozwolonych folderach (profil wybranego konta, foldery publiczne, Temp, Kosz);
    /// połączeń symbolicznych (junction/symlink) nie przechodzimy – tylko je odpinamy.
    /// </summary>
    internal static class CleanupService
    {
        // Foldery z plikami ucznia w profilu (czyścimy zawartość, foldery zostają).
        private static readonly string[] UserFolders =
            { "Desktop", "Documents", "Downloads", "Pictures", "Music", "Videos", "Saved Games", "3D Objects", "Favorites" };

        // Dane przeglądarek (usuwamy całe foldery – przeglądarka utworzy je od nowa).
        private static readonly string[] BrowserFolders =
        {
            @"AppData\Local\Google\Chrome\User Data",
            @"AppData\Local\Microsoft\Edge\User Data",
            @"AppData\Roaming\Mozilla\Firefox\Profiles",
            @"AppData\Local\Mozilla\Firefox\Profiles",
            @"AppData\Roaming\Opera Software",
            @"AppData\Local\Opera Software",
        };

        // Foldery publiczne (Pulpit publiczny: tylko pliki, skróty do programów zostają).
        private static readonly string[] PublicFolders = { "Downloads", "Pictures", "Music", "Videos" };

        public static CleanupReport Run(CleanupOptions o, Action<string> progress)
        {
            var report = new CleanupReport();

            foreach (var account in o.Accounts)
            {
                if (o.DeleteAccounts)
                {
                    progress($"Usuwanie konta „{account.Name}” i jego plików…");
                    long before = FolderSize(ProfilePath(account.Sid));
                    try
                    {
                        AccountService.Delete(account.Name, deleteProfile: true);
                        report.Bytes += before;
                        report.Done.Add($"Usunięto konto „{account.Name}” z plikami");
                    }
                    catch (Exception ex) { report.Errors.Add($"{account.Name}: {ex.Message}"); }
                }
                else
                {
                    progress($"Czyszczenie plików konta „{account.Name}”…");
                    string profile = ProfilePath(account.Sid);
                    if (profile == null) { report.Done.Add($"„{account.Name}”: konto nie ma jeszcze profilu – nie ma czego czyścić"); continue; }

                    foreach (var folder in UserFolders)
                        DeleteContents(Path.Combine(profile, folder), profile, report);
                    if (o.BrowserData)
                        foreach (var folder in BrowserFolders)
                            DeleteTree(Path.Combine(profile, folder), profile, report);
                    report.Done.Add($"Wyczyszczono pliki konta „{account.Name}”" + (o.BrowserData ? " (z danymi przeglądarek)" : ""));
                }
            }

            if (o.PublicFiles)
            {
                progress("Czyszczenie folderów publicznych…");
                string pub = Environment.GetEnvironmentVariable("PUBLIC") ?? @"C:\Users\Public";
                DeleteContents(Path.Combine(pub, "Desktop"), pub, report, keepShortcuts: true);
                foreach (var folder in PublicFolders)
                    DeleteContents(Path.Combine(pub, folder), pub, report);
                report.Done.Add("Wyczyszczono foldery publiczne (skróty do programów na pulpicie zostały)");
            }

            if (o.TempFiles)
            {
                progress("Usuwanie plików tymczasowych…");
                string winTemp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
                DeleteContents(winTemp, winTemp, report);
                foreach (var profile in AllProfilePaths())
                {
                    string temp = Path.Combine(profile, @"AppData\Local\Temp");
                    DeleteContents(temp, temp, report);
                }
                report.Done.Add("Usunięto pliki tymczasowe");
            }

            if (o.RecycleBin)
            {
                progress("Opróżnianie Kosza…");
                foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
                {
                    string bin = Path.Combine(drive.RootDirectory.FullName, "$Recycle.Bin");
                    if (!Directory.Exists(bin)) continue;
                    foreach (var sidFolder in SafeDirectories(bin))
                        DeleteContents(sidFolder, bin, report);
                }
                report.Done.Add("Opróżniono Kosz wszystkich kont");
            }

            return report;
        }

        /// <summary>SID-y kont, które są teraz zalogowane (ich profil jest w użyciu).</summary>
        public static HashSet<string> LoggedOnSids()
        {
            var sids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT SID FROM Win32_UserProfile WHERE Loaded = TRUE"))
                    foreach (var p in searcher.Get().Cast<ManagementBaseObject>())
                        sids.Add((string)p["SID"]);
            }
            catch { /* brak informacji – nie ostrzegamy */ }
            return sids;
        }

        // ---------- Profile ----------

        private const string ProfileListKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";

        private static string ProfilePath(string sid)
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var key = hklm.OpenSubKey(ProfileListKey + "\\" + sid))
            {
                string path = key?.GetValue("ProfileImagePath") as string;
                if (string.IsNullOrEmpty(path)) return null;
                path = Environment.ExpandEnvironmentVariables(path);
                return Directory.Exists(path) ? path : null;
            }
        }

        private static IEnumerable<string> AllProfilePaths()
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var list = hklm.OpenSubKey(ProfileListKey))
            {
                if (list == null) yield break;
                foreach (var sid in list.GetSubKeyNames().Where(s => s.StartsWith("S-1-5-21-")))
                {
                    string path = ProfilePath(sid);
                    if (path != null) yield return path;
                }
            }
        }

        // ---------- Bezpieczne usuwanie ----------

        /// <summary>Usuwa zawartość folderu (sam folder zostaje).</summary>
        private static void DeleteContents(string dir, string allowedRoot, CleanupReport r, bool keepShortcuts = false)
        {
            if (!Directory.Exists(dir) || !IsInside(dir, allowedRoot)) return;

            foreach (var file in SafeFiles(dir))
            {
                // desktop.ini nadaje folderom polskie nazwy w Eksploratorze („Pulpit”, „Dokumenty”) – zostaje.
                if (Path.GetFileName(file).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                if (keepShortcuts && (file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                                      || file.EndsWith(".url", StringComparison.OrdinalIgnoreCase)))
                    continue;
                DeleteFile(file, r);
            }
            foreach (var sub in SafeDirectories(dir))
                DeleteTree(sub, allowedRoot, r);
        }

        /// <summary>Usuwa folder z zawartością. Połączenie symboliczne tylko odpina (nie wchodzi do celu).</summary>
        private static void DeleteTree(string dir, string allowedRoot, CleanupReport r)
        {
            if (!Directory.Exists(dir) || !IsInside(dir, allowedRoot)) return;
            try
            {
                var attributes = File.GetAttributes(dir);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(dir); // usuwa samo połączenie, nie pliki, na które wskazuje
                    return;
                }
                File.SetAttributes(dir, FileAttributes.Directory);
            }
            catch { r.Skipped++; return; }

            DeleteContents(dir, allowedRoot, r);
            try { Directory.Delete(dir); } catch { /* zostały pliki w użyciu */ }
        }

        private static void DeleteFile(string file, CleanupReport r)
        {
            try
            {
                long size = new FileInfo(file).Length;
                File.SetAttributes(file, FileAttributes.Normal); // zdejmuje „tylko do odczytu” / „ukryty”
                File.Delete(file);
                r.Files++;
                r.Bytes += size;
            }
            catch { r.Skipped++; } // plik w użyciu lub brak dostępu
        }

        private static IEnumerable<string> SafeFiles(string dir)
        {
            try { return Directory.GetFiles(dir); } catch { return new string[0]; }
        }

        private static IEnumerable<string> SafeDirectories(string dir)
        {
            try { return Directory.GetDirectories(dir); } catch { return new string[0]; }
        }

        private static long FolderSize(string dir)
        {
            if (dir == null) return 0;
            long total = 0;
            var stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0)
            {
                string current = stack.Pop();
                foreach (var f in SafeFiles(current))
                    try { total += new FileInfo(f).Length; } catch { }
                foreach (var d in SafeDirectories(current))
                    try { if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0) stack.Push(d); } catch { }
            }
            return total;
        }

        private static bool IsInside(string path, string root)
        {
            try
            {
                string p = Path.GetFullPath(path).TrimEnd('\\') + "\\";
                string r = Path.GetFullPath(root).TrimEnd('\\') + "\\";
                return p.StartsWith(r, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }
}
