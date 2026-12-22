using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace StraznikPracowni
{
    /// <summary>
    /// „Adresy stanowisk Veyon” – skrypt PowerShell wbudowany w Strażnika (Narzedzia\VeyonHosts.ps1).
    /// Instalacja = zapis skryptu do C:\ProgramData\VeyonHosts i uruchomienie go z -Install
    /// (skrypt sam tworzy skróty i zadanie harmonogramu). Strażnik działa jako administrator,
    /// więc skrypt nie pyta drugi raz o uprawnienia.
    /// </summary>
    internal static class VeyonHostsService
    {
        public const string Name = "Adresy stanowisk Veyon";

        private static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VeyonHosts");
        private static readonly string ScriptPath = Path.Combine(Dir, "VeyonHosts.ps1");
        private const string TaskName = "Veyon - aktualizacja adresow stanowisk";
        private const string TaskTreeKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree\" + TaskName;

        /// <summary>Skrypt zapisany w ProgramData (zainstalowany).</summary>
        public static bool IsInstalled => File.Exists(ScriptPath);

        /// <summary>Automatyczne wyszukiwanie co 3 minuty (zadanie harmonogramu) jest włączone.</summary>
        public static bool IsTaskActive
        {
            get
            {
                try
                {
                    using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                    using (var key = hklm.OpenSubKey(TaskTreeKey))
                        return key != null;
                }
                catch { return false; } // bez uprawnień administratora klucz harmonogramu jest niedostępny
            }
        }

        public static string BundledVersion => VersionOf(Encoding.UTF8.GetString(BundledScript()));

        public static string InstalledVersion
        {
            get
            {
                try { return IsInstalled ? VersionOf(File.ReadAllText(ScriptPath, Encoding.UTF8)) : null; }
                catch { return null; }
            }
        }

        /// <summary>Zainstalowana wersja różni się od wbudowanej w Strażnika.</summary>
        public static bool UpdateAvailable
        {
            get
            {
                if (!IsInstalled) return false;
                try { return !SameBytes(File.ReadAllBytes(ScriptPath), BundledScript()); }
                catch { return false; }
            }
        }

        /// <summary>Instaluje lub aktualizuje (zapisuje wbudowany skrypt i uruchamia go z -Install).</summary>
        public static Process Install()
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllBytes(ScriptPath, BundledScript());
            return Run("-Install");
        }

        /// <summary>Otwiera okno programu.</summary>
        public static Process Open() => Run("");

        /// <summary>Uruchamia odinstalowanie (skrypt sam pyta o potwierdzenie).</summary>
        public static Process Uninstall() => Run("-Uninstall");

        private static Process Run(string args)
        {
            if (!File.Exists(ScriptPath)) throw new InvalidOperationException("Program nie jest zainstalowany.");
            var psi = new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{ScriptPath}\" {args}".Trim())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Dir,
            };
            var process = Process.Start(psi);
            process.EnableRaisingEvents = true;
            return process;
        }

        // ---------- Pomocnicze ----------

        private static byte[] BundledScript()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("VeyonHosts.ps1"))
            using (var memory = new MemoryStream())
            {
                stream.CopyTo(memory);
                return memory.ToArray();
            }
        }

        private static string VersionOf(string script)
        {
            var m = Regex.Match(script, @"\$AppVersion\s*=\s*'([^']+)'");
            return m.Success ? m.Groups[1].Value : null;
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }
}
