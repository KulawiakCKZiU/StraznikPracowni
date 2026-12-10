using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace StraznikPracowni
{
    /// <summary>
    /// Zasilanie po stronie agenta: wyłączenie, restart, wylogowanie ucznia (z ostrzeżeniem i odliczaniem)
    /// oraz przygotowanie komputera do włączania przez Wake-on-LAN.
    /// </summary>
    internal static class PowerCommands
    {
        private static readonly object Sync = new object();
        private static CancellationTokenSource _pendingLogoff;

        public const int MaxDelay = 600;

        public static Dictionary<string, object> Execute(string op, Dictionary<string, object> request, string remote)
        {
            int delay = (int)Math.Max(0, Math.Min(MaxDelay, request.Long("delay")));
            string message = Clean(request.Str("message"));

            switch (op)
            {
                case "power.shutdown":
                case "power.restart":
                {
                    bool restart = op == "power.restart";
                    AgentLog.Write($"{remote}: {(restart ? "restart" : "wyłączenie")} za {delay} s");
                    new Thread(() => ShutdownSequence(restart, delay, message)) { IsBackground = false }.Start();
                    return Ok();
                }

                case "power.logoff":
                {
                    uint session = WTSGetActiveConsoleSessionId();
                    if (session == 0xFFFFFFFF || AgentCommands.LoggedOnUser() == null)
                        return Fail("Nikt nie jest zalogowany przy tym komputerze.");
                    AgentLog.Write($"{remote}: wylogowanie za {delay} s");
                    CancellationTokenSource cts;
                    lock (Sync)
                    {
                        _pendingLogoff?.Cancel();
                        _pendingLogoff = cts = new CancellationTokenSource();
                    }
                    new Thread(() => LogoffSequence(delay, message, cts.Token)) { IsBackground = true }.Start();
                    return Ok();
                }

                case "power.cancel":
                {
                    bool any = false;
                    lock (Sync)
                    {
                        if (_pendingLogoff != null) { _pendingLogoff.Cancel(); _pendingLogoff = null; any = true; }
                    }
                    if (RunShutdownExe("/a") == 0) any = true; // 0 = anulowano zaplanowane wyłączenie/restart
                    AgentLog.Write($"{remote}: anulowanie zasilania ({(any ? "anulowano" : "nic nie czekało")})");
                    if (any) ShowMessage("Wyłączenie / wylogowanie zostało anulowane przez nauczyciela.", 15);
                    return Ok();
                }

                case "power.wolprep":
                {
                    var problems = PrepareWakeOnLan();
                    AgentLog.Write($"{remote}: przygotowanie Wake-on-LAN" + (problems.Count > 0 ? " – " + string.Join("; ", problems) : ""));
                    var r = Ok();
                    if (problems.Count > 0) r["warnings"] = problems;
                    return r;
                }

                default:
                    return Fail("Agent nie zna polecenia „" + op + "” – zaktualizuj agenta.");
            }
        }

        // ---------- Wyłączenie / restart ----------

        private static void ShutdownSequence(bool restart, int delay, string message)
        {
            Thread.Sleep(300); // najpierw odpowiedź dla konsoli
            string text = (restart ? "Nauczyciel uruchamia ponownie ten komputer." : "Nauczyciel wyłącza ten komputer.")
                          + " Zapisz swoją pracę." + (message != null ? " " + message : "");
            if (!restart && delay < 20)
            {
                // Krótkie odliczanie: najpierw przygotowanie do Wake-on-LAN, potem wyłączenie.
                var sw = Stopwatch.StartNew();
                PrepareWakeOnLan();
                delay = Math.Max(0, delay - (int)sw.Elapsed.TotalSeconds);
                Shutdown(restart, delay, text);
            }
            else
            {
                // Uczeń od razu widzi systemowe ostrzeżenie z odliczaniem; przygotowanie WoL w tym czasie.
                Shutdown(restart, delay, text);
                if (!restart) PrepareWakeOnLan();
            }
        }

        /// <summary>
        /// Wyłączenie / restart jak „Aktualizuj i wyłącz” („Aktualizuj i uruchom ponownie”): jeśli Windows ma pobrane
        /// aktualizacje czekające na instalację, instaluje je przy tej okazji; bez nich – zwykłe wyłączenie.
        /// Pełne wyłączenie (bez szybkiego uruchamiania), programy uczniów zamykane bez pytania.
        /// Gdyby się nie udało – jak dotąd shutdown.exe.
        /// </summary>
        private static void Shutdown(bool restart, int delay, string text)
        {
            const uint ForceOthers = 0x1, ForceSelf = 0x2, Restart = 0x4, PowerOff = 0x8, InstallUpdates = 0x40;
            const uint ReasonPlanned = 0x80000000;
            uint flags = ForceOthers | ForceSelf | InstallUpdates | (restart ? Restart : PowerOff);
            EnableShutdownPrivilege();
            uint rc = InitiateShutdown(null, delay > 0 ? text : null, (uint)delay, flags, ReasonPlanned);
            AgentLog.Write($"{(restart ? "Restart" : "Wyłączenie")} z instalacją oczekujących aktualizacji: " + (rc == 0 ? "OK" : "błąd " + rc));
            if (rc != 0) RunShutdownExe($"{(restart ? "/r" : "/s")} /f /t {delay} /d p:0:0 /c \"{text}\"");
        }

        private static void EnableShutdownPrivilege()
        {
            if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x0020 | 0x0008 /* ADJUST_PRIVILEGES | QUERY */, out IntPtr token)) return;
            try
            {
                var tp = new TOKEN_PRIVILEGES { Count = 1, Attributes = 0x2 /* SE_PRIVILEGE_ENABLED */ };
                if (LookupPrivilegeValue(null, "SeShutdownPrivilege", out tp.Luid))
                    AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
            finally { CloseHandle(token); }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct TOKEN_PRIVILEGES { public uint Count; public long Luid; public uint Attributes; }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint InitiateShutdown(string machine, string message, uint gracePeriod, uint flags, uint reason);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool LookupPrivilegeValue(string system, string name, out long luid);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state, uint length, IntPtr previous, IntPtr returnLength);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        private static int RunShutdownExe(string args)
        {
            try
            {
                using (var p = Process.Start(new ProcessStartInfo(Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\shutdown.exe"), args)
                    { UseShellExecute = false, CreateNoWindow = true }))
                {
                    p.WaitForExit(15000);
                    return p.HasExited ? p.ExitCode : -1;
                }
            }
            catch (Exception ex)
            {
                AgentLog.Write("shutdown.exe " + args + ": " + ex.Message);
                return -1;
            }
        }

        // ---------- Wylogowanie ----------

        private static void LogoffSequence(int delay, string message, CancellationToken cancel)
        {
            if (delay > 0)
            {
                ShowMessage($"Za {FormatDelay(delay)} nastąpi wylogowanie (polecenie nauczyciela). Zapisz swoją pracę."
                            + (message != null ? "\n\n" + message : ""), delay);
                if (cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(delay))) return;
            }
            if (cancel.IsCancellationRequested) return;
            uint session = WTSGetActiveConsoleSessionId();
            if (session == 0xFFFFFFFF) return;
            if (!WTSLogoffSession(IntPtr.Zero, session, false))
                AgentLog.Write("Wylogowanie nie powiodło się, kod " + Marshal.GetLastWin32Error());
            lock (Sync) { if (_pendingLogoff != null && _pendingLogoff.Token == cancel) _pendingLogoff = null; }
        }

        /// <summary>Okienko z komunikatem w sesji zalogowanego ucznia (nie blokuje agenta, znika samo).</summary>
        private static void ShowMessage(string text, int timeoutSeconds)
        {
            try
            {
                uint session = WTSGetActiveConsoleSessionId();
                if (session == 0xFFFFFFFF) return;
                const string title = "Strażnik Pracowni";
                // MB_OK | MB_ICONWARNING | MB_SETFOREGROUND | MB_TOPMOST
                WTSSendMessage(IntPtr.Zero, session, title, title.Length * 2, text, text.Length * 2,
                    0x0 | 0x30 | 0x10000 | 0x40000, Math.Max(5, timeoutSeconds), out _, false);
            }
            catch (Exception ex) { AgentLog.Write("Komunikat dla ucznia: " + ex.Message); }
        }

        // ---------- Wake-on-LAN ----------

        /// <summary>
        /// Przygotowuje komputer do włączania „magicznym pakietem”: wyłącza szybkie uruchamianie (po nim karta sieciowa
        /// często nie nasłuchuje) i włącza budzenie magicznym pakietem na kartach sieciowych. Ustawienia BIOS/UEFI
        /// (np. „Wake on LAN”, „Power on by PCI-E”) trzeba włączyć ręcznie – z Windows się nie da.
        /// </summary>
        public static List<string> PrepareWakeOnLan()
        {
            var problems = new List<string>();
            lock (Sync)
            {
                try
                {
                    using (var key = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power"))
                        if (!(key.GetValue("HiberbootEnabled") is int v) || v != 0)
                            key.SetValue("HiberbootEnabled", 0, RegistryValueKind.DWord);
                }
                catch (Exception ex) { problems.Add("szybkie uruchamianie: " + ex.Message); }

                // Zmieniamy tylko to, co nie jest jeszcze włączone (zmiana może na chwilę zrestartować kartę sieciową).
                const string script =
                    "$ErrorActionPreference='SilentlyContinue';" +
                    "foreach($a in (Get-NetAdapter -Physical | Where-Object { $_.Status -eq 'Up' })){" +
                    " $pm = Get-NetAdapterPowerManagement -Name $a.Name;" +
                    " if($pm -and $pm.WakeOnMagicPacket -ne 'Enabled'){ Set-NetAdapterPowerManagement -Name $a.Name -WakeOnMagicPacket Enabled; 'pm:'+$a.Name }" +
                    " $ap = Get-NetAdapterAdvancedProperty -Name $a.Name -RegistryKeyword '*WakeOnMagicPacket';" +
                    " if($ap -and $ap.RegistryValue -ne '1'){ Set-NetAdapterAdvancedProperty -Name $a.Name -RegistryKeyword '*WakeOnMagicPacket' -RegistryValue 1; 'adv:'+$a.Name }" +
                    "}";
                try
                {
                    var psi = new ProcessStartInfo(Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"),
                        "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + script.Replace("\"", "\\\"") + "\"")
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                    using (var p = Process.Start(psi))
                    {
                        string output = p.StandardOutput.ReadToEnd();
                        if (!p.WaitForExit(30000)) problems.Add("karta sieciowa: przekroczono czas");
                        else if (output.Trim().Length > 0) AgentLog.Write("Wake-on-LAN włączony: " + output.Trim().Replace(Environment.NewLine, ", "));
                    }
                }
                catch (Exception ex) { problems.Add("karta sieciowa: " + ex.Message); }
            }
            return problems;
        }

        /// <summary>Jednorazowo po starcie agenta – żeby komputer wyłączony z menu Start też dało się włączyć.</summary>
        public static void PrepareWakeOnLanLater()
        {
            new Thread(() =>
            {
                Thread.Sleep(TimeSpan.FromSeconds(45));
                try { PrepareWakeOnLan(); } catch { }
            }) { IsBackground = true }.Start();
        }

        // ---------- Pomocnicze ----------

        private static string Clean(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Replace("\"", "'").Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length > 200 ? s.Substring(0, 200) : s;
        }

        internal static string FormatDelay(int seconds) =>
            seconds < 60 ? $"{seconds} s" : seconds % 60 == 0 ? $"{seconds / 60} min" : $"{seconds / 60} min {seconds % 60} s";

        private static Dictionary<string, object> Ok() => new Dictionary<string, object> { ["ok"] = true };
        private static Dictionary<string, object> Fail(string error) => new Dictionary<string, object> { ["ok"] = false, ["error"] = error };

        [DllImport("kernel32.dll")]
        private static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSLogoffSession(IntPtr server, uint sessionId, bool wait);

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WTSSendMessage(IntPtr server, uint sessionId, string title, int titleLength,
            string message, int messageLength, int style, int timeout, out int response, bool wait);
    }
}
