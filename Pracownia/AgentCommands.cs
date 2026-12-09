using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Linq;
using System.Runtime.InteropServices;

namespace StraznikPracowni
{
    /// <summary>
    /// Polecenia wykonywane przez agenta. Korzystają z tych samych funkcji co zakładki programu,
    /// więc zdalna blokada działa dokładnie tak jak lokalna.
    /// </summary>
    internal static class AgentCommands
    {
        private static readonly object Sync = new object(); // zmiany wykonujemy po kolei
        private static readonly CpuSampler Cpu = new CpuSampler();
        private static SystemSnapshot _snapshot;            // dane sprzętu (WMI) – czytane raz

        public static Dictionary<string, object> Execute(Dictionary<string, object> request, string remote)
        {
            string op = request.Str("op") ?? "";
            try
            {
                switch (op)
                {
                    case "status":
                        return Ok(Status());

                    case "web.block":
                    {
                        var domains = request.List("domains").Select(PolicyService.NormalizeDomain)
                            .Where(d => d.Length > 0).Distinct().ToList();
                        lock (Sync)
                        {
                            PolicyService.BlockBrowsers(domains);
                            if (request.Bool("closeBrowsers")) PolicyService.CloseBrowsers();
                        }
                        AgentLog.Write($"{remote}: blokada stron (wyjątki: {domains.Count})");
                        return Ok(Status());
                    }

                    case "web.unblock":
                        lock (Sync)
                        {
                            PolicyService.UnblockBrowsers();
                            if (request.Bool("closeBrowsers")) PolicyService.CloseBrowsers();
                        }
                        AgentLog.Write($"{remote}: odblokowanie stron");
                        return Ok(Status());

                    case "web.open":
                    {
                        string url = request.Str("url");
                        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                            return Fail("Nieprawidłowy adres strony.");
                        if (!UserSession.OpenUrl(uri.AbsoluteUri))
                            return Fail("Nikt nie jest zalogowany – nie ma gdzie otworzyć strony.");
                        AgentLog.Write($"{remote}: otwarcie strony {uri.AbsoluteUri}");
                        return Ok(Status());
                    }

                    case "wallpaper":
                    {
                        string choice = request.Str("choice");
                        if (choice != null && !IsColor(choice))
                            return Fail("Nieprawidłowy kolor tapety.");
                        List<string> problems;
                        lock (Sync)
                        {
                            problems = PolicyService.ApplyWallpaper(choice, request.Bool("locked"));
                            // Zalogowany uczeń widzi nową tapetę od razu (bez ponownego logowania).
                            if (choice != null)
                                try { UserSession.RefreshWallpaper(PolicyService.WallpaperImagePath(choice)); }
                                catch (Exception ex) { problems.Add("odświeżenie pulpitu: " + ex.Message); }
                        }
                        AgentLog.Write($"{remote}: tapeta {choice ?? "bez zmian"}, blokada {(request.Bool("locked") ? "tak" : "nie")}");
                        var result = Ok(Status());
                        if (problems.Count > 0) result["warnings"] = problems;
                        return result;
                    }

                    case "screen.lock":
                        ScreenDisplay.Lock(request.Str("message"));
                        AgentLog.Write($"{remote}: blokada ekranu");
                        return Ok(Status());

                    case "screen.unlock":
                        ScreenDisplay.Unlock();
                        AgentLog.Write($"{remote}: odblokowanie ekranu");
                        return Ok(Status());

                    case "agent.update":
                    {
                        // Nowa wersja programu od konsoli (już uwierzytelnionej). Zapisujemy ją obok agenta i uruchamiamy
                        // osobny proces, który zatrzyma usługę, podmieni plik i uruchomi ją ponownie.
                        byte[] exe = Convert.FromBase64String(request.Str("exe") ?? "");
                        string updater = AgentInstaller.UpdaterExe;
                        File.WriteAllBytes(updater, exe);
                        if (!string.Equals(AssemblyName.GetAssemblyName(updater).Name, "StraznikPracowni", StringComparison.OrdinalIgnoreCase))
                        {
                            File.Delete(updater);
                            return Fail("Przesłany plik nie jest programem Strażnik Pracowni.");
                        }
                        AgentLog.Write($"{remote}: aktualizacja agenta do kompilacji {request.Str("build")}");
                        new Thread(() =>
                        {
                            Thread.Sleep(500); // najpierw odpowiedź dla konsoli
                            Process.Start(new ProcessStartInfo(updater, "/apply-update") { UseShellExecute = false, CreateNoWindow = true });
                        }) { IsBackground = false }.Start();
                        return Ok(null);
                    }

                    case "agent.uninstall":
                    {
                        // Osobny proces: usuwa usługę (czyli także ten proces agenta), zdejmuje blokady i kasuje pliki.
                        AgentLog.Write($"{remote}: zdalne odinstalowanie agenta");
                        Process.Start(new ProcessStartInfo(
                            AgentInstaller.InstalledExe, "/uninstall /quiet") { UseShellExecute = false, CreateNoWindow = true });
                        return Ok(null);
                    }

                    default:
                        if (op.StartsWith("fs.")) return FileCommands.Execute(op, request, remote);
                        if (op.StartsWith("power.")) return PowerCommands.Execute(op, request, remote);
                        if (op.StartsWith("session.")) return SessionCommands.Execute(op, request, remote);
                        if (op.StartsWith("collect.")) return CollectCommands.Execute(op, request, remote);
                        return Fail("Agent nie zna polecenia „" + op + "” – zaktualizuj agenta.");
                }
            }
            catch (Exception ex)
            {
                AgentLog.Write($"{remote}: błąd polecenia {op}: {ex.Message}");
                return Fail(ex.Message);
            }
        }

        private static bool IsColor(string s) =>
            s.Length == 7 && s[0] == '#' && s.Skip(1).All(Uri.IsHexDigit);

        private static Dictionary<string, object> Ok(object data) =>
            new Dictionary<string, object> { ["ok"] = true, ["data"] = data };

        private static Dictionary<string, object> Fail(string error) =>
            new Dictionary<string, object> { ["ok"] = false, ["error"] = error };

        /// <summary>Stan stanowiska pokazywany na kafelku w konsoli.</summary>
        public static Dictionary<string, object> Status()
        {
            var snap = _snapshot ?? (_snapshot = SystemInfo.Load());
            var (ramTotal, ramUsed) = SystemInfo.GetMemory();
            var (wallChoice, wallLocked) = PolicyService.GetWallpaperState();

            return new Dictionary<string, object>
            {
                ["name"] = Environment.MachineName,
                ["version"] = BuildInfo.Version,
                ["protocol"] = LabProtocol.Version,
                ["build"] = BuildInfo.Stamp,
                ["user"] = LoggedOnUser(),
                ["sessionLocked"] = SessionLocked(),
                ["os"] = snap.OsName,
                ["ip"] = snap.IpAddress,
                ["mac"] = snap.MacAddress,
                ["uptime"] = (long)SystemInfo.GetUptime().TotalSeconds,
                ["cpu"] = (int)Math.Round(Cpu.Next()),
                ["ram"] = ramTotal == 0 ? 0 : (int)Math.Round(100.0 * ramUsed / ramTotal),
                ["webBlocked"] = PolicyService.AreBrowsersBlocked(),
                ["webAllowed"] = PolicyService.ReadAllowedDomains(),
                ["wallpaper"] = wallChoice,
                ["wallpaperLocked"] = wallLocked,
                ["screenLocked"] = ScreenDisplay.IsLocked,
            };
        }

        // ---------- Zalogowany użytkownik (sesja przy konsoli komputera) ----------

        /// <summary>Nazwa konta zalogowanego przy monitorze; null = nikt.</summary>
        public static string LoggedOnUser()
        {
            try
            {
                uint session = WTSGetActiveConsoleSessionId();
                if (session == 0xFFFFFFFF) return null;
                if (!WTSQuerySessionInformation(IntPtr.Zero, session, WtsUserName, out IntPtr buffer, out _)) return null;
                try
                {
                    string name = Marshal.PtrToStringUni(buffer);
                    return string.IsNullOrEmpty(name) ? null : name;
                }
                finally { WTSFreeMemory(buffer); }
            }
            catch { return null; }
        }

        /// <summary>Czy sesja przy monitorze jest zablokowana (ekran blokady Windows, np. po bezczynności).</summary>
        public static bool SessionLocked()
        {
            try
            {
                uint session = WTSGetActiveConsoleSessionId();
                if (session == 0xFFFFFFFF) return false;
                if (!WTSQuerySessionInformation(IntPtr.Zero, session, WtsSessionInfoEx, out IntPtr buffer, out uint bytes)) return false;
                try
                {
                    // WTSINFOEXW: Level (4 B), unia wyrównana do 8 B (ma pola LARGE_INTEGER) – od offsetu 8:
                    // SessionId, SessionState, SessionFlags (WTS_SESSIONSTATE_LOCK = 0, UNLOCK = 1)
                    if (bytes < 20 || Marshal.ReadInt32(buffer) != 1) return false;
                    return Marshal.ReadInt32(buffer, 16) == 0;
                }
                finally { WTSFreeMemory(buffer); }
            }
            catch { return false; }
        }

        private const int WtsUserName = 5, WtsSessionInfoEx = 25;

        [DllImport("kernel32.dll")]
        private static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WTSQuerySessionInformation(IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out uint bytes);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr memory);
    }
}
