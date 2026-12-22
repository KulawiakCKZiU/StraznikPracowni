using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Management;
using System.Net;
using Microsoft.Win32;

namespace StraznikPracowni
{
    /// <summary>
    /// „Farma renderująca Blender” – osobny projekt (repozytorium KulawiakCKZiU/Renderer-Blender-Farm).
    /// Instalacja = pobranie aktualnej wersji z GitHuba do folderu programu + skrót na pulpicie.
    /// Folder jest w profilu nauczyciela (nie w Program Files), bo farma sama się w nim aktualizuje
    /// i działa bez uprawnień administratora. Farma NIE startuje z systemem – tylko ze skrótu.
    /// Folder „data” (rendery, ustawienia z hasłem stanowisk, paczki Blendera) nigdy nie jest usuwany.
    /// </summary>
    internal static class RenderFarmService
    {
        public const string Name = "Farma renderująca Blender";
        private const string Repo = "KulawiakCKZiU/Renderer-Blender-Farm";
        private const string ZipUrl = "https://codeload.github.com/" + Repo + "/zip/refs/heads/main";
        private const string ExeName = "Farma renderujaca.exe";
        private const string ShortcutName = "Farma renderujaca.lnk";        // ta sama nazwa, której używa sama farma
        private const string AgentTask = "BlenderFarmAgent";
        private static readonly string[] Required = { "master.py", "agent.py", "farm_common.py", "web/index.html", ExeName };
        private static readonly string[] Protected = { "data", "instalator stanowiska", ".git", "__pycache__", ".claude" };
        private static readonly string[] FirewallRules = { "BlenderFarm HTTP", "BlenderFarm wykrywanie" };

        public static string InstallDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Farma renderujaca");
        public static string ExePath => Path.Combine(InstallDir, ExeName);
        private static string DataDir => Path.Combine(InstallDir, "data");
        private static string AgentDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "BlenderFarm");
        private static string ShortcutPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), ShortcutName);

        public static bool IsInstalled => File.Exists(ExePath) && File.Exists(Path.Combine(InstallDir, "master.py"));

        /// <summary>Działa aplikacja farmy uruchomiona z folderu instalacji.</summary>
        public static bool IsRunning => FarmProcesses().Any();

        // =====================================================================
        //  Instalacja
        // =====================================================================

        /// <summary>Pobiera farmę z GitHuba i rozpakowuje (bez folderu data). Wołać w tle – trwa kilka sekund.</summary>
        public static void Install(Action<string> progress)
        {
            progress("Pobieranie z GitHuba…");
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            byte[] zip;
            using (var web = new WebClient())
            {
                web.Headers[HttpRequestHeader.UserAgent] = "StraznikPracowni";
                zip = web.DownloadData(ZipUrl);
            }
            if (zip.Length > 100 * 1024 * 1024) throw new InvalidOperationException("Archiwum farmy jest podejrzanie duże.");

            progress("Rozpakowywanie…");
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            using (var archive = new ZipArchive(new MemoryStream(zip)))
                foreach (var entry in archive.Entries)
                {
                    if (entry.FullName.EndsWith("/")) continue;
                    var parts = entry.FullName.Split('/').Skip(1).ToArray();       // pomijamy folder główny „repo-main/”
                    if (parts.Length == 0 || parts.Any(p => p == "" || p == "." || p == ".." || p.Contains(":"))) continue;
                    if (Protected.Contains(parts[0].ToLowerInvariant())) continue;
                    using (var s = entry.Open())
                    using (var m = new MemoryStream())
                    {
                        s.CopyTo(m);
                        files[string.Join("/", parts)] = m.ToArray();
                    }
                }

            var missing = Required.Where(r => !files.ContainsKey(r)).ToList();
            if (missing.Count > 0) throw new InvalidOperationException("W repozytorium farmy brakuje plików: " + string.Join(", ", missing));

            foreach (var file in files)
            {
                string dest = Path.Combine(InstallDir, file.Key.Replace('/', '\\'));
                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                File.WriteAllBytes(dest, file.Value);
            }

            progress("Tworzenie skrótu na pulpicie…");
            CreateShortcut();
        }

        private static void CreateShortcut()
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(shellType);
            object lnk = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { ShortcutPath });
            var t = lnk.GetType();
            t.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, lnk, new object[] { ExePath });
            t.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, lnk, new object[] { InstallDir });
            t.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, lnk, new object[] { Name });
            t.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, lnk, null);
        }

        // =====================================================================
        //  Uruchamianie
        // =====================================================================

        /// <summary>
        /// Uruchamia farmę ze ZWYKŁYMI uprawnieniami (przez Eksplorator, jak skrót z pulpitu) –
        /// Strażnik działa jako administrator, a farma nie powinna. Gdy już działa, sama otworzy panel.
        /// </summary>
        public static void Start()
        {
            if (!IsInstalled) throw new InvalidOperationException("Farma nie jest zainstalowana.");
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + ExePath + "\"") { UseShellExecute = true });
        }

        private static IEnumerable<Process> FarmProcesses()
        {
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName)))
            {
                string path = null;
                try { path = p.MainModule?.FileName; } catch { /* proces innego użytkownika / bez dostępu */ }
                if (path != null && path.Equals(ExePath, StringComparison.OrdinalIgnoreCase)) yield return p;
                else p.Dispose();
            }
        }

        // =====================================================================
        //  Odinstalowanie
        // =====================================================================

        /// <summary>Usuwa farmę z tego komputera. Folder „data” zostaje. Zwraca ścieżkę zachowanych danych albo null.</summary>
        public static string Uninstall()
        {
            // 1) zatrzymanie aplikacji farmy i jej serwera (python master.py z folderu instalacji)
            foreach (var p in FarmProcesses()) using (p) try { p.Kill(); p.WaitForExit(5000); } catch { }
            KillPython(cmd => cmd.IndexOf(Path.Combine(InstallDir, "master.py"), StringComparison.OrdinalIgnoreCase) >= 0);

            // 2) agent na tym komputerze (zadanie harmonogramu + pliki z Blenderem)
            RunHidden("schtasks.exe", $"/End /TN \"{AgentTask}\"");
            RunHidden("schtasks.exe", $"/Delete /TN \"{AgentTask}\" /F");
            KillPython(cmd => cmd.IndexOf("BlenderFarm", StringComparison.OrdinalIgnoreCase) >= 0
                              && cmd.IndexOf("agent.py", StringComparison.OrdinalIgnoreCase) >= 0);
            TryDeleteDirectory(AgentDir);

            // 3) zapora i skrót
            foreach (var rule in FirewallRules)
                RunHidden("netsh.exe", $"advfirewall firewall delete rule name=\"{rule}\"");
            try { File.Delete(ShortcutPath); } catch { }

            // 4) pliki programu – wszystko poza folderem data
            if (Directory.Exists(InstallDir))
            {
                foreach (var dir in Directory.GetDirectories(InstallDir))
                    if (!Path.GetFileName(dir).Equals("data", StringComparison.OrdinalIgnoreCase)) TryDeleteDirectory(dir);
                foreach (var file in Directory.GetFiles(InstallDir))
                    try { File.Delete(file); } catch { }
                if (!Directory.Exists(DataDir)) TryDeleteDirectory(InstallDir);
            }
            return Directory.Exists(DataDir) ? DataDir : null;
        }

        private static void KillPython(Func<string, bool> commandLineMatches)
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name LIKE 'python%'"))
                    foreach (var p in searcher.Get().Cast<ManagementBaseObject>())
                    {
                        string cmd = p["CommandLine"] as string;
                        if (cmd == null || !commandLineMatches(cmd)) continue;
                        try { using (var proc = Process.GetProcessById(Convert.ToInt32(p["ProcessId"]))) proc.Kill(); } catch { }
                    }
            }
            catch { }
        }

        private static void RunHidden(string exe, string args)
        {
            try
            {
                using (var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true }))
                    p.WaitForExit(15000);
            }
            catch { }
        }

        private static void TryDeleteDirectory(string dir)
        {
            for (int i = 0; i < 3 && Directory.Exists(dir); i++)
            {
                try { Directory.Delete(dir, true); }
                catch { System.Threading.Thread.Sleep(1000); } // pliki zamykanego procesu bywają chwilę zablokowane
            }
        }
    }
}
