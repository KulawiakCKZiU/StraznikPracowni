using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace StraznikPracowni
{
    /// <summary>Gdzie zapisany jest element autostartu (wpływa na to, jak go włączyć/wyłączyć).</summary>
    internal enum StartupLocation { MachineRun, MachineRun32, MachineFolder, UserRun, UserFolder }

    /// <summary>Jeden element autostartu (wpis „Run” albo skrót w folderze Autostart).</summary>
    internal sealed class StartupEntry
    {
        public string Name;          // nazwa wartości w rejestrze albo nazwa pliku skrótu
        public string Command;       // pełne polecenie / ścieżka skrótu
        public string ExePath;       // uruchamiany plik (może być null)
        public StartupLocation Location;
        public bool Enabled;
        public bool AddedByApp;      // wpis dodany przez Strażnika (wyłączenie = usunięcie)

        public bool IsMachineWide => Location == StartupLocation.MachineRun
                                     || Location == StartupLocation.MachineRun32
                                     || Location == StartupLocation.MachineFolder;
    }

    /// <summary>Zainstalowany program (lub samodzielny element autostartu, gdy nie pasuje do żadnego programu).</summary>
    internal sealed class InstalledProgram
    {
        public string Name;
        public string Publisher = "";
        public string Version = "";
        public DateTime? InstallDate;
        public long SizeKb;
        public string InstallDir;    // folder programu (null = nieznany)
        public string IconPath;      // plik, z którego bierzemy ikonę
        public bool PerUser;         // zainstalowany tylko dla jednego konta
        public bool IsStartupOnly;   // wiersz z samego autostartu (bez wpisu w „Aplikacjach”)
        public List<StartupEntry> Startup = new List<StartupEntry>();
        public string BlockedFolder; // != null → folder programu jest zablokowany
        public string CannotBlockReason; // null → można zablokować
        public string MainExe;       // główny plik programu (do dodania w autostarcie); null = nieznany
    }

    /// <summary>
    /// Programy zainstalowane na komputerze, ich autostart i blokada uruchamiania.
    /// Blokada = uprawnienia folderu programu tylko dla Administratorów i systemu (uczeń nie uruchomi
    /// ani nie skopiuje programu; administrator – przez „Uruchom jako administrator”). Oryginalne
    /// uprawnienia zapisujemy, więc odblokowanie przywraca je dokładnie.
    /// </summary>
    internal static class ProgramService
    {
        private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        private const string UninstallKey32 = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
        private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private const string RunKey32 = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
        private const string ApprovedKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
        private const string BlockedKey = @"SOFTWARE\StraznikPracowni\BlockedPrograms";
        private const string AddedStartupKey = @"SOFTWARE\StraznikPracowni\AddedStartup";

        // Pliki .exe, które nie są „głównym programem” (deinstalatory, aktualizatory, pomocnicze).
        private static readonly string[] HelperExeWords =
        {
            "unins", "uninst", "setup", "install", "update", "crash", "report", "helper",
            "elevat", "notif", "service", "svc", "repair", "diagnos", "redist", "sdk", "clicktorun",
        };

        // Foldery z instalatorami / komponentami współdzielonymi – nie ma w nich „głównego programu”.
        private static readonly string[] HelperExeFolders =
        {
            @"\Package Cache\", @"\Common Files\", @"\Uninstall", @"\Installer", @"\WindowsApps\",
        };

        // Słowa z nazwy programu, które nic nie mówią o pliku .exe.
        private static readonly HashSet<string> NoiseWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "microsoft", "adobe", "the", "for", "and", "bit", "x64", "x86", "64-bit", "32-bit", "version", "wersja",
        };

        // NT SERVICE\TrustedInstaller – usługa instalatora Windows (aktualizacje komponentów).
        private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

        // Składniki, których zablokowanie popsułoby inne programy albo system.
        private static readonly string[] ProtectedNames =
        {
            "Visual C++", "Redistributable", "Runtime", ".NET", "WebView2", "Driver", "Sterownik",
            "Update Health", "Windows SDK", "Windows Software Development",
        };

        private static RegistryKey Hklm() => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

        // =====================================================================
        //  Lista programów
        // =====================================================================

        public static List<InstalledProgram> GetPrograms()
        {
            var programs = new List<InstalledProgram>();
            using (var hklm = Hklm())
            {
                ReadUninstall(hklm, UninstallKey, false, programs);
                ReadUninstall(hklm, UninstallKey32, false, programs);
            }
            ReadUninstall(Registry.CurrentUser, UninstallKey, true, programs);
            // Agent działa jako SYSTEM – programy zainstalowane „dla użytkownika” są w gałęzi zalogowanego ucznia.
            if (System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem)
            {
                string sid = UserSession.ActiveUserSid();
                if (sid != null)
                    using (var user = Registry.Users.OpenSubKey(sid))
                        if (user != null) ReadUninstall(user, UninstallKey, true, programs);
            }

            // Ten sam program bywa zapisany dwa razy (np. 32- i 64-bitowo) – zostawiamy jeden wpis.
            programs = programs
                .GroupBy(p => (p.Name.ToLowerInvariant(), p.Version))
                .Select(g => g.OrderByDescending(p => p.InstallDir != null).First())
                .ToList();

            AttachStartup(programs, GetStartupEntries());

            var blocked = GetBlockedFolders();
            foreach (var p in programs)
            {
                p.BlockedFolder = p.InstallDir == null ? null
                    : blocked.Keys.FirstOrDefault(f => SamePath(f, p.InstallDir));
                p.CannotBlockReason = p.BlockedFolder != null ? null : WhyCannotBlock(p);
                if (!p.IsStartupOnly) p.MainExe = FindMainExe(p);
            }

            return programs.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        private static void ReadUninstall(RegistryKey root, string path, bool perUser, List<InstalledProgram> into)
        {
            using (var uninstall = root.OpenSubKey(path))
            {
                if (uninstall == null) return;
                foreach (var subName in uninstall.GetSubKeyNames())
                    using (var key = uninstall.OpenSubKey(subName))
                    {
                        if (key == null) continue;
                        string name = (key.GetValue("DisplayName") as string)?.Trim();
                        if (string.IsNullOrEmpty(name)) continue;
                        // Pomijamy składniki systemowe i aktualizacje (tak samo robi „Aplikacje zainstalowane”).
                        if (key.GetValue("SystemComponent") is int sc && sc == 1) continue;
                        if (key.GetValue("ParentKeyName") != null) continue;
                        string release = key.GetValue("ReleaseType") as string;
                        if (release == "Update" || release == "Hotfix" || release == "Security Update") continue;

                        string iconPath = ExtractPath(key.GetValue("DisplayIcon") as string);
                        into.Add(new InstalledProgram
                        {
                            Name = name,
                            Publisher = (key.GetValue("Publisher") as string ?? "").Trim(),
                            Version = (key.GetValue("DisplayVersion") as string ?? "").Trim(),
                            InstallDate = ParseDate(key.GetValue("InstallDate") as string),
                            SizeKb = key.GetValue("EstimatedSize") is int size ? size : 0,
                            InstallDir = FindInstallDir(key, name, iconPath),
                            IconPath = iconPath != null && File.Exists(iconPath) ? iconPath : null,
                            PerUser = perUser,
                        });
                    }
            }
        }

        /// <summary>
        /// Folder programu: InstallLocation (zawężony, jeśli to folder wspólny producenta), a gdy go brak –
        /// folder pliku ikony. Np. Adobe podaje „C:\Program Files\Adobe” – szukamy podfolderu
        /// „Adobe Premiere Pro 2026” albo podfolderu, w którym leży ikona programu.
        /// </summary>
        private static string FindInstallDir(RegistryKey key, string displayName, string iconPath)
        {
            string location = (key.GetValue("InstallLocation") as string)?.Trim().Trim('"');
            if (!string.IsNullOrEmpty(location))
            {
                location = Environment.ExpandEnvironmentVariables(location).TrimEnd('\\');
                if (Directory.Exists(location)) return Narrow(location, displayName, iconPath);
            }

            if (iconPath != null && File.Exists(iconPath))
            {
                string dir = Path.GetDirectoryName(iconPath);
                // Podfolder wersji (np. „…\Edge\Application\157.0.4341.42”) → folder programu nad nim.
                if (System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(dir), @"^\d+(\.\d+)+$"))
                    dir = Path.GetDirectoryName(dir);
                if (IsAllowedFolder(dir)) return dir;
            }
            return null;
        }

        /// <summary>Zawęża tylko folder wspólny producenta – zwykły folder programu zostaje bez zmian.</summary>
        private static string Narrow(string location, string displayName, string iconPath)
        {
            if (!IsVendorFolder(location)) return location;
            try
            {
                string named = Path.Combine(location, displayName);
                if (displayName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && Directory.Exists(named))
                    return named;

                // Ikona leży głębiej w tym folderze → bierzemy podfolder pierwszego poziomu, w którym jest.
                if (iconPath != null && IsInside(iconPath, location))
                {
                    string relative = Path.GetFullPath(iconPath).Substring(Path.GetFullPath(location).TrimEnd('\\').Length + 1);
                    int slash = relative.IndexOf('\\');
                    if (slash > 0) return Path.Combine(location, relative.Substring(0, slash));
                }
            }
            catch { /* nietypowa ścieżka – zostawiamy oryginalną */ }
            return location;
        }

        private static DateTime? ParseDate(string yyyymmdd) =>
            DateTime.TryParseExact(yyyymmdd, "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var d)
                ? d : (DateTime?)null;

        // =====================================================================
        //  Autostart
        // =====================================================================

        private static List<StartupEntry> GetStartupEntries()
        {
            var entries = new List<StartupEntry>();
            using (var hklm = Hklm())
            {
                ReadRun(hklm, RunKey, StartupLocation.MachineRun, entries);
                ReadRun(hklm, RunKey32, StartupLocation.MachineRun32, entries);
                ReadFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), StartupLocation.MachineFolder, entries);
            }
            // Autostart konta użytkownika: w konsoli – konto administratora, w agencie (SYSTEM) – zalogowany uczeń.
            using (var user = UserRoot())
                ReadRun(user, RunKey, StartupLocation.UserRun, entries);
            string userStartup = UserStartupFolder();
            if (userStartup != null) ReadFolder(userStartup, StartupLocation.UserFolder, entries);

            var added = GetAddedMarkers();
            foreach (var e in entries)
            {
                e.Enabled = IsApproved(e);
                e.AddedByApp = added.Contains(MarkerName(e.Location, e.Name));
            }
            return entries;
        }

        // ---------- Dodawanie / usuwanie wpisów autostartu przez Strażnika ----------

        /// <summary>
        /// Dodaje program do autostartu: dla programu „dla wszystkich” – dla wszystkich kont (HKLM),
        /// dla programu zainstalowanego tylko na koncie administratora – tylko na tym koncie (HKCU).
        /// </summary>
        public static StartupEntry AddStartup(InstalledProgram program)
        {
            if (program.MainExe == null) throw new InvalidOperationException("Nie znaleziono pliku programu.");

            var location = program.PerUser ? StartupLocation.UserRun : StartupLocation.MachineRun;
            string name = program.Name;
            string command = "\"" + program.MainExe + "\"";

            using (var root = RunRoot(location))
            using (var run = root.CreateSubKey(RunKey))
            {
                // Nie nadpisujemy cudzego wpisu o tej samej nazwie.
                for (int i = 2; run.GetValue(name) != null; i++) name = $"{program.Name} ({i})";
                run.SetValue(name, command, RegistryValueKind.String);
            }

            using (var hklm = Hklm())
            using (var marks = hklm.CreateSubKey(AddedStartupKey))
                marks.SetValue(MarkerName(location, name), program.MainExe, RegistryValueKind.String);

            var entry = new StartupEntry
            {
                Name = name, Command = command, ExePath = program.MainExe,
                Location = location, AddedByApp = true,
            };
            SetStartupEnabled(entry, true); // usuwa ewentualny stary znacznik „wyłączony” o tej nazwie
            program.Startup.Add(entry);
            return entry;
        }

        /// <summary>Usuwa wpis autostartu dodany wcześniej przez Strażnika.</summary>
        public static void RemoveStartup(InstalledProgram program, StartupEntry entry)
        {
            if (!entry.AddedByApp) throw new InvalidOperationException("Ten wpis nie został dodany przez Strażnika.");

            using (var root = RunRoot(entry.Location))
            using (var run = root.OpenSubKey(RunKey, true))
                run?.DeleteValue(entry.Name, false);

            var (approvedRoot, sub) = ApprovedLocation(entry.Location);
            using (approvedRoot)
            using (var approved = approvedRoot.OpenSubKey(ApprovedKey + "\\" + sub, true))
                approved?.DeleteValue(entry.Name, false);

            using (var hklm = Hklm())
            using (var marks = hklm.OpenSubKey(AddedStartupKey, true))
                marks?.DeleteValue(MarkerName(entry.Location, entry.Name), false);

            program.Startup.Remove(entry);
        }

        /// <summary>
        /// Przełącznik autostartu programu (zakładka i konsola zdalna). Wpisy dodane przez Strażnika przy wyłączaniu
        /// usuwamy całkiem (wraca „można dodać”), wpisy samych programów tylko oznaczamy jako wyłączone (jak Menedżer zadań).
        /// </summary>
        public static void SetStartup(InstalledProgram program, bool enable)
        {
            if (program.Startup.Count == 0)
            {
                if (enable) AddStartup(program);
                return;
            }
            foreach (var entry in program.Startup.ToList())
            {
                if (!enable && entry.AddedByApp) RemoveStartup(program, entry);
                else SetStartupEnabled(entry, enable);
            }
        }

        private static RegistryKey RunRoot(StartupLocation location) =>
            location == StartupLocation.UserRun ? UserRoot() : Hklm();

        private static readonly bool RunningAsSystem = System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem;

        /// <summary>
        /// Gałąź rejestru „bieżącego użytkownika”. Agent działa jako SYSTEM – jego HKCU to konto systemowe, więc bierzemy
        /// gałąź ucznia zalogowanego przy monitorze (HKU\SID). Nikt nie jest zalogowany – HKCU (nic tam nie znajdziemy).
        /// </summary>
        private static RegistryKey UserRoot()
        {
            if (RunningAsSystem)
            {
                string sid = UserSession.ActiveUserSid();
                var key = sid == null ? null : RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64).OpenSubKey(sid, writable: true);
                if (key != null) return key;
            }
            return RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        }

        /// <summary>Folder Autostart użytkownika (w agencie – zalogowanego ucznia); null = nie wiadomo.</summary>
        private static string UserStartupFolder()
        {
            if (!RunningAsSystem) return Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            string sid = UserSession.ActiveUserSid();
            if (sid == null) return null;
            using (var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64))
            using (var shell = users.OpenSubKey(sid + @"\Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders"))
                if (shell?.GetValue("Startup") is string path && path.Length > 0) return path;
            using (var hklm = Hklm())
            using (var profile = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid))
                return profile?.GetValue("ProfileImagePath") is string home
                    ? Path.Combine(Environment.ExpandEnvironmentVariables(home), @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup")
                    : null;
        }

        private static string MarkerName(StartupLocation location, string name) => location + "|" + name;

        private static HashSet<string> GetAddedMarkers()
        {
            using (var hklm = Hklm())
            using (var marks = hklm.OpenSubKey(AddedStartupKey))
                return new HashSet<string>(marks?.GetValueNames() ?? new string[0], StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Główny plik programu: plik ikony (jeśli to .exe, a nie deinstalator), a w przeciwnym razie
        /// .exe z folderu programu, którego nazwa najlepiej pasuje do nazwy programu. Brak pewności → null.
        /// </summary>
        private static string FindMainExe(InstalledProgram p)
        {
            // Składników systemowych (Visual C++, .NET, sterowniki…) nie proponujemy do autostartu.
            if (ProtectedNames.Any(n => p.Name.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0)) return null;

            if (p.IconPath != null && p.IconPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && !IsHelperExe(p.IconPath))
            {
                // Plik w podfolderze wersji („…\Application\157.0.1\x.exe”) zmienia ścieżkę przy aktualizacji –
                // jeśli ten sam plik jest piętro wyżej (stała ścieżka), bierzemy go.
                string dir = Path.GetDirectoryName(p.IconPath);
                if (System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(dir), @"^\d+(\.\d+)+$"))
                {
                    string stable = Path.Combine(Path.GetDirectoryName(dir), Path.GetFileName(p.IconPath));
                    if (File.Exists(stable)) return stable;
                }
                return p.IconPath;
            }

            if (p.InstallDir == null || !Directory.Exists(p.InstallDir)) return null;
            try
            {
                // Pliki w folderze programu, a gdy ich brak – w jego podfolderach pierwszego poziomu (np. „bin”).
                var candidates = Directory.EnumerateFiles(p.InstallDir, "*.exe").Where(f => !IsHelperExe(f)).ToList();
                if (candidates.Count == 0)
                    candidates = Directory.EnumerateDirectories(p.InstallDir)
                        .SelectMany(d => Directory.EnumerateFiles(d, "*.exe"))
                        .Where(f => !IsHelperExe(f)).ToList();
                if (candidates.Count == 1) return candidates[0];

                // Nadal nic – szukamy głębiej (np. Illustrator: „Support Files\Contents\Windows”),
                // ale tam bierzemy plik tylko po zgodności nazwy (bez skrótu „jedyny plik”).
                if (candidates.Count == 0)
                    candidates = ExesDeep(p.InstallDir, depth: 0, maxDepth: 3).Where(f => !IsHelperExe(f)).Take(300).ToList();

                var words = p.Name.ToLowerInvariant()
                    .Split(new[] { ' ', '-', '_', '.', '(', ')', '®' }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(w => w.Length >= 3 && !NoiseWords.Contains(w) && !w.All(char.IsDigit))
                    .ToList();
                if (words.Count == 0) return null;

                var best = candidates
                    .Select(f => new
                    {
                        File = f,
                        Score = words.Count(w => Path.GetFileNameWithoutExtension(f).ToLowerInvariant().Contains(w)),
                        Size = new FileInfo(f).Length,
                    })
                    .Where(c => c.Score > 0)
                    .OrderByDescending(c => c.Score).ThenByDescending(c => c.Size)
                    .FirstOrDefault();
                return best?.File;
            }
            catch { return null; }
        }

        private static IEnumerable<string> ExesDeep(string dir, int depth, int maxDepth)
        {
            IEnumerable<string> files, subdirs;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.exe").ToList();
                subdirs = depth < maxDepth ? Directory.EnumerateDirectories(dir).ToList() : new List<string>();
            }
            catch { yield break; }

            foreach (var f in files) yield return f;
            foreach (var d in subdirs)
                foreach (var f in ExesDeep(d, depth + 1, maxDepth))
                    yield return f;
        }

        private static bool IsHelperExe(string path)
        {
            if (HelperExeFolders.Any(f => path.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0)) return true;
            string name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
            return HelperExeWords.Any(name.Contains);
        }

        private static void ReadRun(RegistryKey root, string path, StartupLocation location, List<StartupEntry> into)
        {
            using (var key = root.OpenSubKey(path))
            {
                if (key == null) return;
                foreach (var name in key.GetValueNames().Where(n => n.Length > 0))
                {
                    string command = key.GetValue(name) as string;
                    if (string.IsNullOrWhiteSpace(command)) continue;
                    into.Add(new StartupEntry { Name = name, Command = command, ExePath = ExtractPath(command), Location = location });
                }
            }
        }

        private static void ReadFolder(string folder, StartupLocation location, List<StartupEntry> into)
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
            foreach (var file in Directory.GetFiles(folder))
            {
                string fileName = Path.GetFileName(file);
                if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                string target = file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShortcutTarget(file) : file;
                into.Add(new StartupEntry { Name = fileName, Command = file, ExePath = target, Location = location });
            }
        }

        /// <summary>Przypisuje elementy autostartu do programów; resztę dodaje jako osobne wiersze.</summary>
        private static void AttachStartup(List<InstalledProgram> programs, List<StartupEntry> entries)
        {
            foreach (var entry in entries)
            {
                var owner = FindOwner(programs, entry);
                if (owner != null)
                {
                    owner.Startup.Add(entry);
                    continue;
                }

                // Element bez programu na liście (np. składnik Windows, sterownik, aplikacja ze Sklepu).
                var info = SafeVersionInfo(entry.ExePath);
                string title = !string.IsNullOrWhiteSpace(info?.FileDescription) ? info.FileDescription.Trim() : entry.Name;
                if (title.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) title = Path.GetFileNameWithoutExtension(title);
                programs.Add(new InstalledProgram
                {
                    Name = title,
                    Publisher = info?.CompanyName?.Trim() ?? "",
                    Version = info?.ProductVersion?.Trim() ?? "",
                    IconPath = entry.ExePath != null && File.Exists(entry.ExePath) ? entry.ExePath : null,
                    IsStartupOnly = true,
                    PerUser = !entry.IsMachineWide,
                    Startup = { entry },
                });
            }
        }

        private static InstalledProgram FindOwner(List<InstalledProgram> programs, StartupEntry entry)
        {
            if (entry.ExePath != null)
            {
                // 1) uruchamiany plik leży w folderze programu (najdłuższe dopasowanie wygrywa)
                var byFolder = programs
                    .Where(p => p.InstallDir != null && IsInside(entry.ExePath, p.InstallDir))
                    .OrderByDescending(p => p.InstallDir.Length)
                    .FirstOrDefault();
                if (byFolder != null) return byFolder;

                // 2) ten sam folder co plik ikony programu
                string exeDir = Path.GetDirectoryName(entry.ExePath);
                var byIcon = programs.FirstOrDefault(p => p.IconPath != null
                                                          && SamePath(Path.GetDirectoryName(p.IconPath), exeDir));
                if (byIcon != null) return byIcon;
            }

            // 3) nazwa wpisu zgodna z nazwą programu (np. „Steam” ↔ „Steam”)
            string entryName = Path.GetFileNameWithoutExtension(entry.Name);
            return programs.FirstOrDefault(p => entryName.Length >= 4
                && p.Name.IndexOf(entryName, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        /// <summary>Stan z „StartupApproved” – tego samego miejsca, którego używa Menedżer zadań.</summary>
        private static bool IsApproved(StartupEntry entry)
        {
            var (root, sub) = ApprovedLocation(entry.Location);
            using (root)
            using (var key = root.OpenSubKey(ApprovedKey + "\\" + sub))
                // Pierwszy bajt nieparzysty (03, 07…) = wyłączony; brak wartości = włączony.
                return !(key?.GetValue(entry.Name) is byte[] data && data.Length > 0 && (data[0] & 1) == 1);
        }

        public static void SetStartupEnabled(StartupEntry entry, bool enabled)
        {
            var (root, sub) = ApprovedLocation(entry.Location);
            using (root)
            using (var key = root.CreateSubKey(ApprovedKey + "\\" + sub))
            {
                var data = new byte[12];
                data[0] = enabled ? (byte)0x02 : (byte)0x03;
                if (!enabled) BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(data, 4); // data wyłączenia
                key.SetValue(entry.Name, data, RegistryValueKind.Binary);
            }
            entry.Enabled = enabled;
        }

        private static (RegistryKey Root, string Sub) ApprovedLocation(StartupLocation location)
        {
            switch (location)
            {
                case StartupLocation.MachineRun: return (Hklm(), "Run");
                case StartupLocation.MachineRun32: return (Hklm(), "Run32");
                case StartupLocation.MachineFolder: return (Hklm(), "StartupFolder");
                case StartupLocation.UserRun: return (UserRoot(), "Run");
                default: return (UserRoot(), "StartupFolder");
            }
        }

        // =====================================================================
        //  Blokada uruchamiania
        // =====================================================================

        /// <summary>Zablokowane foldery: ścieżka → nazwa podklucza w rejestrze.</summary>
        private static Dictionary<string, string> GetBlockedFolders()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var hklm = Hklm())
            using (var root = hklm.OpenSubKey(BlockedKey))
            {
                if (root == null) return result;
                foreach (var sub in root.GetSubKeyNames())
                    using (var key = root.OpenSubKey(sub))
                        if (key?.GetValue("Path") is string path)
                            result[path] = sub;
            }
            return result;
        }

        private static string WhyCannotBlock(InstalledProgram p)
        {
            if (p.PerUser) return "Program zainstalowany tylko dla jednego konta – użytkownik może sam zmienić uprawnienia swoich plików.";
            if (p.InstallDir == null) return "Nie udało się ustalić folderu programu.";
            if (!IsAllowedFolder(p.InstallDir)) return "Program leży w folderze systemowym albo w folderze użytkownika – nie można go bezpiecznie zablokować.";
            if (IsVendorFolder(p.InstallDir))
                return $"Folder „{p.InstallDir}” jest wspólny dla kilku programów – blokada objęłaby je wszystkie.";
            if (ProtectedNames.Any(n => p.Name.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0))
                return "To składnik potrzebny innym programom lub systemowi – blokada mogłaby je popsuć.";
            return null;
        }

        /// <summary>
        /// Czy folder może być folderem programu do zablokowania: nie katalog główny dysku, nie Windows,
        /// nie profile użytkowników, nie ProgramData, nie sam „Program Files”, nie „Common Files”/„WindowsApps”.
        /// </summary>
        private static bool IsAllowedFolder(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return false;
            try { dir = Path.GetFullPath(dir).TrimEnd('\\'); } catch { return false; }

            if (SamePath(dir, Path.GetPathRoot(dir))) return false; // np. „D:\”
            if (dir.IndexOf(@"\Common Files", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (dir.IndexOf(@"\WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0) return false;

            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (SamePath(dir, programFiles) || SamePath(dir, programFilesX86)) return false;

            string users = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            foreach (var forbidden in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                         Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), // ProgramData
                         users,                                                                       // C:\Users
                     })
                if (!string.IsNullOrEmpty(forbidden) && IsInside(dir, forbidden)) return false;

            return true;
        }

        /// <summary>
        /// Folder wspólny producenta (np. „C:\Program Files\Adobe”): sam nie zawiera programu (.exe),
        /// a w co najmniej dwóch podfolderach są programy.
        /// </summary>
        private static bool IsVendorFolder(string dir)
        {
            try
            {
                if (Directory.EnumerateFiles(dir, "*.exe").Any()) return false;
                int appFolders = 0;
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    bool hasExe = Directory.EnumerateFiles(sub, "*.exe").Any()
                                  || Directory.EnumerateDirectories(sub).Any(d => Directory.EnumerateFiles(d, "*.exe").Any());
                    if (hasExe && ++appFolders >= 2) return true;
                }
                return false;
            }
            catch { return true; } // brak dostępu / błąd – na wszelki wypadek nie blokujemy
        }

        /// <summary>
        /// Blokuje folder programu: dostęp mają tylko SYSTEM, Administratorzy i TrustedInstaller.
        /// Inne programy z tego samego folderu też zostaną zablokowane.
        /// </summary>
        public static void Block(InstalledProgram program)
        {
            if (program.CannotBlockReason != null) throw new InvalidOperationException(program.CannotBlockReason);
            string folder = program.InstallDir;
            var dir = new DirectoryInfo(folder);

            // 1) zapamiętujemy oryginalne uprawnienia (przed jakąkolwiek zmianą)
            string originalSddl = dir.GetAccessControl(AccessControlSections.Access)
                .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            using (var hklm = Hklm())
            using (var key = hklm.CreateSubKey(BlockedKey + "\\" + Guid.NewGuid().ToString("N")))
            {
                key.SetValue("Path", folder);
                key.SetValue("Name", program.Name);
                key.SetValue("OriginalAcl", originalSddl);
                key.SetValue("BlockedAt", DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            }

            // 2) nowe uprawnienia: bez dziedziczenia, wyłącznie konta uprzywilejowane (Windows sam przenosi je na podfoldery)
            var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in new[]
                     {
                         new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                         new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                         new SecurityIdentifier(TrustedInstallerSid),
                     })
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit,
                    PropagationFlags.None, AccessControlType.Allow));

            try
            {
                dir.SetAccessControl(security);
            }
            catch
            {
                Forget(folder); // nie udało się – nie zostawiamy wpisu „zablokowany”
                throw;
            }
        }

        public static void Unblock(string folder)
        {
            using (var hklm = Hklm())
            using (var root = hklm.OpenSubKey(BlockedKey))
            {
                var blocked = GetBlockedFolders();
                if (!blocked.TryGetValue(folder, out string sub)) return;

                using (var key = root?.OpenSubKey(sub))
                {
                    string sddl = key?.GetValue("OriginalAcl") as string;
                    if (sddl != null && Directory.Exists(folder))
                    {
                        var security = new DirectorySecurity();
                        security.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
                        new DirectoryInfo(folder).SetAccessControl(security);
                    }
                }
            }
            Forget(folder);
        }

        public static bool HasBlockedPrograms() => GetBlockedFolders().Count > 0;

        /// <summary>Zdejmuje blokadę ze wszystkich zablokowanych programów. Zwraca listę problemów.</summary>
        public static List<string> UnblockAll()
        {
            var errors = new List<string>();
            foreach (string folder in GetBlockedFolders().Keys.ToList())
                try { Unblock(folder); }
                catch (Exception ex) { errors.Add($"{folder}: {ex.Message}"); }
            return errors;
        }

        private static void Forget(string folder)
        {
            using (var hklm = Hklm())
            {
                var blocked = GetBlockedFolders();
                if (blocked.TryGetValue(folder, out string sub))
                    hklm.DeleteSubKeyTree(BlockedKey + "\\" + sub, false);
            }
        }

        // =====================================================================
        //  Pomocnicze
        // =====================================================================

        /// <summary>Ścieżka pliku z polecenia: „"C:\a b\x.exe" -arg” → C:\a b\x.exe; „x.exe,0” → x.exe.</summary>
        public static string ExtractPath(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;
            string s = Environment.ExpandEnvironmentVariables(command.Trim());

            if (s.StartsWith("\""))
            {
                int end = s.IndexOf('"', 1);
                return end > 1 ? s.Substring(1, end - 1) : null;
            }

            int exe = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exe > 0) return s.Substring(0, exe + 4);

            int comma = s.LastIndexOf(',');
            if (comma > 0) s = s.Substring(0, comma);
            return s.Trim();
        }

        private static string ShortcutTarget(string lnk)
        {
            try
            {
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(shellType);
                object shortcut = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                return shortcut.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, shortcut, null) as string;
            }
            catch { return null; }
        }

        private static FileVersionInfo SafeVersionInfo(string path)
        {
            try { return path != null && File.Exists(path) ? FileVersionInfo.GetVersionInfo(path) : null; }
            catch { return null; }
        }

        private static bool IsInside(string path, string folder)
        {
            try
            {
                string p = Path.GetFullPath(path).TrimEnd('\\') + "\\";
                string f = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
                return p.StartsWith(f, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static bool SamePath(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }
    }
}
