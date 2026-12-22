using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using System.Text;

namespace StraznikPracowni
{
    /// <summary>
    /// Instalacja agenta na komputerze ucznia („StraznikPracowni.exe /install”) i jego usunięcie („/uninstall”),
    /// a po stronie nauczyciela – przygotowanie folderu z instalatorem (do skopiowania na pendrive).
    /// </summary>
    internal static class AgentInstaller
    {
        public const string ConsoleCertFile = "nauczyciel.cer";
        private const string FirewallTcp = "Straznik Pracowni - agent (TCP)";
        private const string FirewallUdp = "Straznik Pracowni - agent (UDP)";

        public static readonly string InstallFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "StraznikPracowni");
        public static readonly string InstalledExe = Path.Combine(InstallFolder, "StraznikPracowni.exe");

        private static string CurrentExe => Process.GetCurrentProcess().MainModule.FileName;

        public static bool IsAgentInstalled()
        {
            try { return ServiceController.GetServices().Any(s => s.ServiceName == AgentService.Name); }
            catch { return false; }
        }

        // ---------- Komputer ucznia ----------

        /// <summary>Instaluje (albo aktualizuje) agenta. Zwraca opis do pokazania; błąd = wyjątek.</summary>
        public static string Install()
        {
            string consoleFp = ConsoleFingerprintForInstall()
                ?? throw new InvalidOperationException(
                    $"Brak klucza komputera nauczyciela – obok programu nie ma pliku „{ConsoleCertFile}”.\n\n" +
                    "Pobierz agenta z linku podanego przez nauczyciela albo przygotuj instalator na komputerze nauczyciela " +
                    "(zakładka Pracownia → „Instalator agenta”).");

            bool update = IsAgentInstalled();
            if (update) StopService();

            Directory.CreateDirectory(InstallFolder);
            if (!string.Equals(Path.GetFullPath(CurrentExe), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase))
                File.WriteAllBytes(InstalledExe, AgentPackage.ProgramBytes(File.ReadAllBytes(CurrentExe))); // bez dopisanego klucza

            LabKeys.TrustConsole(consoleFp);
            var agentCert = LabKeys.AgentCertificate(create: true);

            string binPath = $"\"{InstalledExe}\" /service";
            if (update)
                Sc($"config {AgentService.Name} binPath= \"{binPath.Replace("\"", "\\\"")}\" start= auto");
            else
                Sc($"create {AgentService.Name} binPath= \"{binPath.Replace("\"", "\\\"")}\" start= auto DisplayName= \"Straznik Pracowni - agent\"");
            Sc($"description {AgentService.Name} \"Agent programu Straznik Pracowni - zdalne zarzadzanie z komputera nauczyciela.\"");
            Sc($"failure {AgentService.Name} reset= 86400 actions= restart/5000/restart/10000/restart/60000", ignoreErrors: true);

            // Zapora: tylko sieć lokalna, tylko program agenta.
            DeleteFirewallRules();
            Netsh($"advfirewall firewall add rule name=\"{FirewallTcp}\" dir=in action=allow protocol=TCP localport={LabProtocol.TcpPort} remoteip=localsubnet program=\"{InstalledExe}\" profile=any");
            Netsh($"advfirewall firewall add rule name=\"{FirewallUdp}\" dir=in action=allow protocol=UDP localport={LabProtocol.DiscoveryPort} remoteip=localsubnet program=\"{InstalledExe}\" profile=any");

            using (var sc = new ServiceController(AgentService.Name))
            {
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
            }
            AgentLog.Write((update ? "Aktualizacja" : "Instalacja") + " agenta, konsola " + LabKeys.ShortFingerprint(consoleFp));

            return (update ? "Agent został zaktualizowany" : "Agent został zainstalowany") + $" na komputerze {Environment.MachineName}.\n\n" +
                   "Komputer pojawi się w zakładce Pracownia na komputerze nauczyciela (przycisk „Odśwież”).\n\n" +
                   $"Klucz nauczyciela: {LabKeys.ShortFingerprint(consoleFp)}\nKlucz tego komputera: {LabKeys.ShortFingerprint(LabKeys.Fingerprint(agentCert))}";
        }

        /// <summary>Usuwa agenta (usługę, reguły zapory, klucze, pliki) i zdejmuje wszystkie blokady Strażnika z komputera.</summary>
        public static string Uninstall()
        {
            var (removed, problems) = RemoveAllLocks();

            if (IsAgentInstalled())
            {
                StopService();
                Sc($"delete {AgentService.Name}");
            }
            DeleteFirewallRules();
            CredentialProviderSetup.Remove();
            LabKeys.RemoveAgentKeys();
            AgentLog.Write("Odinstalowanie agenta");

            // Plik w Program Files: jeśli to właśnie on działa, usuwamy go chwilę po zamknięciu programu.
            if (Directory.Exists(InstallFolder))
            {
                if (string.Equals(Path.GetDirectoryName(CurrentExe), InstallFolder, StringComparison.OrdinalIgnoreCase))
                    Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 3 /nobreak >nul & rmdir /s /q \"{InstallFolder}\"")
                    { CreateNoWindow = true, UseShellExecute = false });
                else
                    try { Directory.Delete(InstallFolder, true); } catch { /* usunie się przy następnej próbie */ }
            }

            string message = $"Agent został usunięty z komputera {Environment.MachineName}.\n\n" +
                (removed.Count == 0 ? "Na komputerze nie było blokad do zdjęcia."
                    : "Zdjęte blokady: " + string.Join(", ", removed) + ".");
            if (problems.Count > 0)
                message += "\n\nNie wszystko się udało:\n• " + string.Join("\n• ", problems.Take(8));
            return message;
        }

        /// <summary>
        /// Zdejmuje wszystkie blokady Strażnika (strony, internet, USB, tapeta, ekran, motyw, pasek zadań, programy).
        /// Ustawienia (np. wybrana tapeta, czasy wygaszania) zostają – znika tylko blokada ich zmiany.
        /// </summary>
        public static (List<string> Removed, List<string> Problems) RemoveAllLocks()
        {
            var removed = new List<string>();
            var problems = new List<string>();

            void Step(string name, Func<bool> isLocked, Func<List<string>> unlock)
            {
                try
                {
                    if (!isLocked()) return;
                    var errors = unlock() ?? new List<string>();
                    removed.Add(name);
                    problems.AddRange(errors.Select(e => $"{name}: {e}"));
                }
                catch (Exception ex) { problems.Add($"{name}: {ex.Message}"); }
            }

            Step("strony WWW", PolicyService.AreBrowsersBlocked, () => { PolicyService.UnblockBrowsers(); return null; });
            Step("internet (zapora)", InternetBlockService.IsBlocked, () => { InternetBlockService.Unblock(); return null; });
            Step("pamięci USB", UsbBlockService.IsBlocked, () => { UsbBlockService.Unblock(); return null; });
            Step("tapeta", () => PolicyService.GetWallpaperState().Locked,
                () => PolicyService.ApplyWallpaper(PolicyService.GetWallpaperState().Choice, locked: false));
            Step("ekran i uśpienie", PersonalizationService.IsScreenLocked,
                () => PersonalizationService.SetScreen(PersonalizationService.GetDisplayOffMinutes(),
                    PersonalizationService.GetScreenSaverMinutes(), PersonalizationService.GetSleepMinutes(), locked: false));
            Step("motyw", PersonalizationService.IsThemeLocked,
                () => PersonalizationService.SetTheme(PersonalizationService.IsDarkTheme(), locked: false));
            Step("pasek zadań", () => PersonalizationService.GetTaskbar().Locked, () =>
            {
                var t = PersonalizationService.GetTaskbar();
                return PersonalizationService.SetTaskbar(t.Search, t.TaskView, t.Widgets, locked: false);
            });
            Step("programy", ProgramService.HasBlockedPrograms, ProgramService.UnblockAll);

            AgentLog.Write("Zdjęte blokady: " + (removed.Count == 0 ? "brak" : string.Join(", ", removed)) +
                           (problems.Count > 0 ? "; problemy: " + string.Join("; ", problems) : ""));
            return (removed, problems);
        }

        /// <summary>
        /// Odcisk klucza konsoli, której agent ma słuchać: z klucza dopisanego do pobranego pliku
        /// albo z „nauczyciel.cer” obok programu (folder z pendrive'a). null = brak klucza.
        /// </summary>
        public static string ConsoleFingerprintForInstall()
        {
            byte[] der = AgentPackage.EmbeddedConsoleCert();
            if (der == null)
            {
                string cer = Path.Combine(Path.GetDirectoryName(CurrentExe), ConsoleCertFile);
                if (!File.Exists(cer)) return null;
                der = File.ReadAllBytes(cer);
            }
            using (var cert = new X509Certificate2(der))
                return LabKeys.Fingerprint(cert);
        }

        /// <summary>Plik z nową wersją przysłaną przez konsolę (uruchamiany z „/apply-update”).</summary>
        public static readonly string UpdaterExe = Path.Combine(InstallFolder, "aktualizacja.exe");

        /// <summary>
        /// Uruchamiane jako „aktualizacja.exe /apply-update” przez agenta (konto systemowe):
        /// zatrzymuje usługę, wpisuje siebie w miejsce programu agenta i uruchamia usługę ponownie.
        /// </summary>
        public static void ApplyUpdate()
        {
            try
            {
                AgentLog.Write("Aktualizacja: zatrzymuję agenta");
                StopService();
                byte[] exe = AgentPackage.ProgramBytes(File.ReadAllBytes(CurrentExe));
                for (int attempt = 1; ; attempt++)
                {
                    try { File.WriteAllBytes(InstalledExe, exe); break; }
                    catch (IOException) when (attempt < 20) { System.Threading.Thread.Sleep(500); } // plik jeszcze zajęty
                }
                AgentLog.Write("Aktualizacja: nowa wersja " + BuildInfo.Describe(BuildInfo.Version, BuildInfo.Stamp));
            }
            catch (Exception ex)
            {
                AgentLog.Write("Aktualizacja nieudana: " + ex.Message);
            }
            finally
            {
                // Agent musi wystartować także po nieudanej aktualizacji (wtedy w starej wersji).
                try
                {
                    using (var sc = new ServiceController(AgentService.Name))
                        if (sc.Status != ServiceControllerStatus.Running) sc.Start();
                }
                catch (Exception ex) { AgentLog.Write("Aktualizacja: nie udało się uruchomić agenta: " + ex.Message); }
            }
        }

        /// <summary>Po starcie agenta – usuwa plik aktualizacji, gdy już nie działa.</summary>
        public static void CleanupUpdater()
        {
            for (int i = 0; i < 12 && File.Exists(UpdaterExe); i++)
            {
                try { File.Delete(UpdaterExe); }
                catch { System.Threading.Thread.Sleep(5000); }
            }
        }

        private static void StopService()
        {
            using (var sc = new ServiceController(AgentService.Name))
            {
                sc.Refresh();
                if (sc.Status != ServiceControllerStatus.Stopped && sc.Status != ServiceControllerStatus.StopPending)
                    sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
            }
            // Usługa zamknięta – plik .exe w Program Files jest już wolny.
            System.Threading.Thread.Sleep(500);
        }

        private static void DeleteFirewallRules()
        {
            Netsh($"advfirewall firewall delete rule name=\"{FirewallTcp}\"", ignoreErrors: true);
            Netsh($"advfirewall firewall delete rule name=\"{FirewallUdp}\"", ignoreErrors: true);
        }

        private static void Sc(string args, bool ignoreErrors = false) => Run("sc.exe", args, ignoreErrors);
        private static void Netsh(string args, bool ignoreErrors = false) => Run("netsh.exe", args, ignoreErrors);

        private static void Run(string exe, string args, bool ignoreErrors)
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe), args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using (var p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0 && !ignoreErrors)
                    throw new InvalidOperationException($"{exe} {args.Split(' ')[0]}: {output.Trim()}");
            }
        }

        // ---------- Komputer nauczyciela ----------

        /// <summary>
        /// Tworzy na pulpicie nauczyciela folder z instalatorem agenta: kopia programu, klucz konsoli
        /// i pliki .cmd do uruchomienia na komputerach uczniów. Zwraca ścieżkę folderu.
        /// </summary>
        public static string PrepareInstallerFolder()
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Agent Strażnika Pracowni");
            Directory.CreateDirectory(folder);

            File.WriteAllBytes(Path.Combine(folder, "StraznikPracowni.exe"), AgentPackage.ProgramBytes(File.ReadAllBytes(CurrentExe)));
            File.WriteAllBytes(Path.Combine(folder, ConsoleCertFile), LabKeys.ConsoleCertificate().Export(X509ContentType.Cert));

            // Pliki .cmd: tylko znaki ASCII (konsola cmd nie lubi polskich znaków w treści).
            File.WriteAllText(Path.Combine(folder, "Zainstaluj agenta.cmd"),
                "@echo off\r\nrem Instaluje lub aktualizuje agenta Straznika Pracowni (program zapyta o uprawnienia administratora).\r\n" +
                "start \"\" \"%~dp0StraznikPracowni.exe\" /install\r\n", Encoding.ASCII);
            File.WriteAllText(Path.Combine(folder, "Odinstaluj agenta.cmd"),
                "@echo off\r\nrem Usuwa agenta Straznika Pracowni z tego komputera.\r\n" +
                "start \"\" \"%~dp0StraznikPracowni.exe\" /uninstall\r\n", Encoding.ASCII);
            File.WriteAllText(Path.Combine(folder, "Czytaj mnie.txt"),
                "Agent programu Strażnik Pracowni\r\n" +
                "================================\r\n\r\n" +
                "1. Skopiuj cały ten folder na pendrive.\r\n" +
                "2. Na każdym komputerze ucznia uruchom „Zainstaluj agenta.cmd” i zgódź się na uprawnienia administratora.\r\n" +
                "3. Na komputerze nauczyciela: zakładka Pracownia → „Odśwież”.\r\n\r\n" +
                "Agent działa jako usługa Windows (startuje razem z komputerem) i przyjmuje polecenia\r\n" +
                "wyłącznie z komputera nauczyciela, z którego pochodzi plik „nauczyciel.cer”.\r\n" +
                "Połączenie jest szyfrowane, a zapora wpuszcza tylko komputery z sieci lokalnej.\r\n\r\n" +
                "Aktualizacja agenta: przygotuj instalator ponownie i uruchom „Zainstaluj agenta.cmd” jeszcze raz.\r\n" +
                "Usunięcie agenta: „Odinstaluj agenta.cmd” (zdejmuje też wszystkie blokady Strażnika z komputera).\r\n\r\n" +
                $"Klucz nauczyciela: {LabKeys.ShortFingerprint(LabKeys.Fingerprint(LabKeys.ConsoleCertificate()))}\r\n",
                new UTF8Encoding(true));
            return folder;
        }
    }
}
