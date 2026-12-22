using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.DirectoryServices.AccountManagement;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace StraznikPracowni
{
    /// <summary>
    /// Zdalne logowanie na wybrane konto (jak „Zaloguj” w Veyonie) – bez restartu komputera.
    /// Agent sprawdza hasło, w razie potrzeby wylogowuje obecnego użytkownika, a potem przekazuje konto i hasło
    /// dostawcy poświadczeń Strażnika (<see cref="CredentialProviderSetup"/>), który loguje bez wpisywania.
    /// Gdy dostawcy nie ma, zapasowo uruchamia pomocnika (<see cref="LogonInput"/>), który wpisuje hasło jak przy klawiaturze.
    /// Hasło nie jest nigdzie zapisywane – trafia do pomocnika przez potok i znika razem z nim.
    /// </summary>
    internal static class SessionCommands
    {
        private static readonly object Busy = new object();

        public static Dictionary<string, object> Execute(string op, Dictionary<string, object> request, string remote)
        {
            switch (op)
            {
                case "session.accounts":
                    return Ok(new Dictionary<string, object> { ["accounts"] = Accounts() });

                case "session.logon":
                {
                    string user = (request.Str("user") ?? "").Trim();
                    string password = request.Str("password") ?? "";
                    if (user.Length == 0 || user.IndexOfAny(new[] { '\\', '/', '@', '\r', '\n' }) >= 0) return Fail("Podaj nazwę lokalnego konta.");

                    // 1) Sprawdzamy hasło, zanim cokolwiek zmienimy (nikt nie zostanie wylogowany na próżno).
                    string error = CheckPassword(user, password);
                    if (error != null) return Fail(error);

                    if (!Monitor.TryEnter(Busy)) return Fail("Logowanie na tym komputerze już trwa.");
                    try { return Logon(user, password, remote); }
                    finally { Monitor.Exit(Busy); }
                }

                default:
                    return Fail("Agent nie zna polecenia „" + op + "” – zaktualizuj agenta.");
            }
        }

        private static Dictionary<string, object> Logon(string user, string password, string remote)
        {
            string current = AgentCommands.LoggedOnUser();
            if (string.Equals(current, user, StringComparison.OrdinalIgnoreCase))
            {
                // To konto już pracuje, ale Windows mógł zablokować ekran (bezczynność) – wtedy odblokowujemy.
                if (!AgentCommands.SessionLocked()) return Ok(null, warning: "konto " + user + " jest już zalogowane");
                return Unlock(user, password, remote);
            }

            AgentLog.Write($"{remote}: logowanie na konto {user}" + (current != null ? $" (wylogowanie {current})" : ""));

            // 2) Wylogowanie obecnego użytkownika i czekanie na ekran logowania.
            if (current != null)
            {
                uint session = WTSGetActiveConsoleSessionId();
                if (!WTSLogoffSession(IntPtr.Zero, session, true))
                    return Fail("Nie udało się wylogować użytkownika " + current + " (kod " + Marshal.GetLastWin32Error() + ").");
            }
            if (!WaitFor(() => AgentCommands.LoggedOnUser() == null && LogonScreenShown(), TimeSpan.FromSeconds(40)))
                return Fail("Ekran logowania nie pojawił się – spróbuj ponownie za chwilę.");
            Thread.Sleep(current != null ? 2500 : 500); // ekran logowania po wylogowaniu potrzebuje chwili

            // 3a) Dostawca poświadczeń Strażnika: przekazuje konto i hasło prosto do Windows (nic nie jest wpisywane).
            bool Logged() => string.Equals(AgentCommands.LoggedOnUser(), user, StringComparison.OrdinalIgnoreCase);
            if (CredentialProviderSetup.SendLogon(user, password, TimeSpan.FromSeconds(10)))
            {
                if (WaitFor(Logged, TimeSpan.FromSeconds(20)))
                {
                    AgentLog.Write("Logowanie: zalogowano " + user + " (dostawca poświadczeń)");
                    return Ok(new Dictionary<string, object> { ["action"] = current != null ? "logoff" : "logon", ["method"] = "provider" });
                }
                AgentLog.Write("Logowanie: dostawca przyjął dane, ale konto się nie zalogowało – próba wpisania na ekranie");
            }
            else AgentLog.Write("Logowanie: dostawca poświadczeń niedostępny – wpisywanie na ekranie");

            // 3b) Zapas: wybranie konta i wpisanie hasła na ekranie logowania.
            string result = RunInputHelper(user, FullName(user), password, out string diagnostics);
            if (!result.StartsWith("OK"))
            {
                AgentLog.Write("Logowanie: " + result + (diagnostics.Length > 0 ? "\r\nEkran logowania:\r\n" + diagnostics : ""));
                return Fail(result.StartsWith("ERR ") ? result.Substring(4) : result);
            }

            // 4) Czy konto naprawdę się zalogowało?
            if (!WaitFor(() => string.Equals(AgentCommands.LoggedOnUser(), user, StringComparison.OrdinalIgnoreCase), TimeSpan.FromSeconds(25)))
            {
                AgentLog.Write("Logowanie: hasło wpisane, ale konto " + user + " nie zalogowało się w ciągu 25 s");
                return Fail("Hasło zostało wpisane, ale Windows nie zalogował konta – sprawdź ekran komputera.");
            }
            AgentLog.Write("Logowanie: zalogowano " + user);
            return Ok(new Dictionary<string, object> { ["action"] = current != null ? "logoff" : "logon" });
        }

        /// <summary>Odblokowanie zablokowanej sesji tego samego konta (ekran blokady).</summary>
        private static Dictionary<string, object> Unlock(string user, string password, string remote)
        {
            AgentLog.Write($"{remote}: odblokowanie konta {user}");
            bool Unlocked() => !AgentCommands.SessionLocked();
            if (CredentialProviderSetup.SendLogon(user, password, TimeSpan.FromSeconds(10)))
            {
                if (WaitFor(Unlocked, TimeSpan.FromSeconds(20)))
                {
                    AgentLog.Write("Logowanie: odblokowano " + user + " (dostawca poświadczeń)");
                    return Ok(new Dictionary<string, object> { ["action"] = "unlock", ["method"] = "provider" });
                }
                AgentLog.Write("Logowanie: dostawca przyjął dane, ale sesja się nie odblokowała – próba wpisania na ekranie");
            }
            else AgentLog.Write("Logowanie: dostawca poświadczeń niedostępny na ekranie blokady – wpisywanie na ekranie");

            string result = RunInputHelper(user, FullName(user), password, out string diagnostics);
            if (!result.StartsWith("OK"))
            {
                AgentLog.Write("Logowanie (odblokowanie): " + result + (diagnostics.Length > 0 ? Environment.NewLine + "Ekran blokady:" + Environment.NewLine + diagnostics : ""));
                return Fail(result.StartsWith("ERR ") ? result.Substring(4) : result);
            }
            if (!WaitFor(Unlocked, TimeSpan.FromSeconds(25)))
            {
                AgentLog.Write("Logowanie: hasło wpisane, ale sesja " + user + " nie odblokowała się w ciągu 25 s");
                return Fail("Hasło zostało wpisane, ale Windows nie odblokował ekranu – sprawdź ekran komputera.");
            }
            AgentLog.Write("Logowanie: odblokowano " + user);
            return Ok(new Dictionary<string, object> { ["action"] = "unlock" });
        }

        private static bool WaitFor(Func<bool> condition, TimeSpan timeout)
        {
            var end = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < end)
            {
                try { if (condition()) return true; } catch { }
                Thread.Sleep(500);
            }
            return false;
        }

        private static bool LogonScreenShown()
        {
            uint session = WTSGetActiveConsoleSessionId();
            return Process.GetProcessesByName("LogonUI").Any(p => { try { return (uint)p.SessionId == session; } finally { p.Dispose(); } });
        }

        // ---------- Pomocnik na ekranie logowania ----------

        /// <summary>
        /// Uruchamia ten sam program w trybie /logon-input na koncie systemowym, w sesji przy monitorze,
        /// na pulpicie ekranu logowania. Dane przekazuje przez potok (nie ma ich w wierszu polecenia).
        /// </summary>
        private static string RunInputHelper(string user, string fullName, string password, out string diagnostics)
        {
            diagnostics = "";
            uint session = WTSGetActiveConsoleSessionId();
            if (session == 0xFFFFFFFF) return "ERR Brak sesji przy monitorze.";

            IntPtr own = IntPtr.Zero, token = IntPtr.Zero;
            var pi = new PROCESS_INFORMATION();
            using (var toChild = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable))
            using (var fromChild = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable))
            {
                try
                {
                    if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x01EB /* DUPLICATE|QUERY|ASSIGN_PRIMARY|ADJUST_DEFAULT|ADJUST_SESSIONID */, out own))
                        throw new Win32Exception();
                    if (!DuplicateTokenEx(own, 0x02000000 /* MAXIMUM_ALLOWED */, IntPtr.Zero, 2 /* Impersonation */, 1 /* Primary */, out token))
                        throw new Win32Exception();
                    if (!SetTokenInformation(token, 12 /* TokenSessionId */, ref session, 4))
                        throw new Win32Exception();

                    var si = new STARTUPINFO
                    {
                        cb = Marshal.SizeOf<STARTUPINFO>(),
                        lpDesktop = @"winsta0\Winlogon",
                        dwFlags = 0x100, // STARTF_USESTDHANDLES
                        hStdInput = toChild.ClientSafePipeHandle.DangerousGetHandle(),
                        hStdOutput = fromChild.ClientSafePipeHandle.DangerousGetHandle(),
                        hStdError = fromChild.ClientSafePipeHandle.DangerousGetHandle(),
                    };
                    string exe = Process.GetCurrentProcess().MainModule.FileName;
                    if (!CreateProcessAsUser(token, null, new StringBuilder("\"" + exe + "\" /logon-input"), IntPtr.Zero, IntPtr.Zero, true,
                            0x08000000 /* CREATE_NO_WINDOW */, IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out pi))
                        throw new Win32Exception();
                    toChild.DisposeLocalCopyOfClientHandle();
                    fromChild.DisposeLocalCopyOfClientHandle();

                    var data = new UTF8Encoding(false).GetBytes(user + "\n" + fullName + "\n" + password);
                    toChild.Write(data, 0, data.Length);
                    Array.Clear(data, 0, data.Length);
                    toChild.Close();

                    string output = null;
                    var reader = new Thread(() =>
                    {
                        try { using (var r = new StreamReader(fromChild, Encoding.UTF8)) output = r.ReadToEnd(); } catch { }
                    }) { IsBackground = true };
                    reader.Start();
                    if (WaitForSingleObject(pi.hProcess, 45000) != 0)
                    {
                        TerminateProcess(pi.hProcess, 1);
                        return "ERR Logowanie trwało zbyt długo.";
                    }
                    reader.Join(3000);
                    var lines = (output ?? "").Replace("\r", "").Split(new[] { '\n' }, 2);
                    diagnostics = lines.Length > 1 ? lines[1] : "";
                    return lines[0].Length > 0 ? lines[0] : "ERR Pomocnik logowania nie zwrócił wyniku.";
                }
                catch (Exception ex) { return "ERR Nie udało się uruchomić logowania: " + ex.Message; }
                finally
                {
                    if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                    if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                    if (token != IntPtr.Zero) CloseHandle(token);
                    if (own != IntPtr.Zero) CloseHandle(own);
                }
            }
        }

        // ---------- Konta ----------

        private static List<object> Accounts()
        {
            var list = new List<object>();
            using (var ctx = new PrincipalContext(ContextType.Machine))
            using (var searcher = new PrincipalSearcher(new UserPrincipal(ctx)))
                foreach (var u in searcher.FindAll().OfType<UserPrincipal>())
                    using (u)
                    {
                        string sid = u.Sid?.Value ?? "";
                        if (sid.EndsWith("-501") || sid.EndsWith("-503") || sid.EndsWith("-504") || u.Enabled == false) continue;
                        list.Add(new Dictionary<string, object> { ["name"] = u.SamAccountName, ["fullName"] = u.DisplayName ?? "" });
                    }
            return list;
        }

        /// <summary>Pełna nazwa konta – tak podpisany jest jego kafelek na ekranie logowania.</summary>
        private static string FullName(string user)
        {
            try
            {
                using (var ctx = new PrincipalContext(ContextType.Machine))
                using (var u = UserPrincipal.FindByIdentity(ctx, IdentityType.SamAccountName, user))
                    return u?.DisplayName ?? "";
            }
            catch { return ""; }
        }

        private static string CheckPassword(string user, string password)
        {
            if (LogonUser(user, ".", password, 2 /* INTERACTIVE */, 0, out IntPtr token)) { CloseHandle(token); return null; }
            int err = Marshal.GetLastWin32Error();
            // Konto bez hasła: Windows nie pozwala go sprawdzić „zdalnie” (zasada LimitBlankPasswordUse),
            // ale przy samym komputerze takie logowanie działa – więc przepuszczamy.
            if (err == 1327 && password.Length == 0) return null;
            switch (err)
            {
                case 1326: return "Nieprawidłowa nazwa konta lub hasło.";
                case 1317: return "Nie ma takiego konta.";
                case 1331: return "Konto jest wyłączone.";
                case 1909: return "Konto jest zablokowane po zbyt wielu błędnych hasłach.";
                case 1907: case 1330: return "Hasło tego konta wygasło lub musi zostać zmienione przy logowaniu.";
                case 1385: return "To konto nie ma prawa logować się przy komputerze.";
                case 1327: return "Ograniczenia konta nie pozwalają na zalogowanie (np. godziny logowania).";
                default: return "Windows odrzucił logowanie: " + new Win32Exception(err).Message;
            }
        }

        // ---------- Sprzątanie po wersji 2.7.0 (logowanie przez automatyczne logowanie i restart) ----------

        private const string WinlogonKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
        private const string LegacyStateKey = @"SOFTWARE\StraznikPracowni\Agent\Logowanie";

        /// <summary>Jeśli agent 2.7.0 zostawił ustawione jednorazowe autologowanie – wyłącza je i usuwa zapisane hasło.</summary>
        public static void CleanupLegacy()
        {
            try
            {
                using (var st = Registry.LocalMachine.OpenSubKey(LegacyStateKey))
                {
                    if (st == null) return;
                    using (var wl = Registry.LocalMachine.CreateSubKey(WinlogonKey))
                    {
                        wl.SetValue("AutoAdminLogon", "0");
                        wl.DeleteValue("AutoLogonCount", false);
                        wl.DeleteValue("DefaultPassword", false);
                        foreach (string name in new[] { "DefaultUserName", "DefaultDomainName" })
                            if (st.GetValue("Backup_" + name) is object v) wl.SetValue(name, v);
                    }
                }
                ClearLsaPassword();
                Registry.LocalMachine.DeleteSubKeyTree(LegacyStateKey, false);
                AgentLog.Write("Logowanie: usunięto ustawienia automatycznego logowania z wersji 2.7.0");
            }
            catch (Exception ex) { AgentLog.Write("Logowanie: błąd sprzątania – " + ex.Message); }
        }

        private static void ClearLsaPassword()
        {
            var attributes = new LSA_OBJECT_ATTRIBUTES { Length = Marshal.SizeOf<LSA_OBJECT_ATTRIBUTES>() };
            if (LsaOpenPolicy(IntPtr.Zero, ref attributes, 0x00000020 /* POLICY_CREATE_SECRET */, out IntPtr policy) != 0) return;
            const string name = "DefaultPassword";
            var key = new LSA_UNICODE_STRING
            {
                Buffer = Marshal.StringToHGlobalUni(name), Length = (ushort)(name.Length * 2), MaximumLength = (ushort)((name.Length + 1) * 2),
            };
            try { LsaStorePrivateData(policy, ref key, IntPtr.Zero); }
            finally { Marshal.FreeHGlobal(key.Buffer); LsaClose(policy); }
        }

        // ---------- Odpowiedzi ----------

        private static Dictionary<string, object> Ok(object data, string warning = null)
        {
            var r = new Dictionary<string, object> { ["ok"] = true, ["data"] = data };
            if (warning != null) r["warnings"] = new List<string> { warning };
            return r;
        }

        private static Dictionary<string, object> Fail(string error) => new Dictionary<string, object> { ["ok"] = false, ["error"] = error };

        // ---------- WinAPI ----------

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

        [StructLayout(LayoutKind.Sequential)]
        private struct LSA_UNICODE_STRING { public ushort Length, MaximumLength; public IntPtr Buffer; }

        [StructLayout(LayoutKind.Sequential)]
        private struct LSA_OBJECT_ATTRIBUTES
        {
            public int Length;
            public IntPtr RootDirectory, ObjectName;
            public uint Attributes;
            public IntPtr SecurityDescriptor, SecurityQualityOfService;
        }

        [DllImport("advapi32.dll")] private static extern uint LsaOpenPolicy(IntPtr system, ref LSA_OBJECT_ATTRIBUTES attributes, uint access, out IntPtr policy);
        [DllImport("advapi32.dll")] private static extern uint LsaStorePrivateData(IntPtr policy, ref LSA_UNICODE_STRING key, IntPtr data);
        [DllImport("advapi32.dll")] private static extern uint LsaClose(IntPtr policy);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool LogonUser(string user, string domain, string password, int type, int provider, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr newToken);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetTokenInformation(IntPtr token, int infoClass, ref uint info, int length);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessAsUser(IntPtr token, string app, StringBuilder cmd, IntPtr procAttr, IntPtr threadAttr,
            bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);

        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
        [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint code);
        [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
        [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSLogoffSession(IntPtr server, uint sessionId, bool wait);
    }
}
