using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace StraznikPracowni
{
    /// <summary>
    /// Agent działa jako usługa systemowa (sesja 0), a niektóre zmiany – np. tapeta – muszą zostać „ogłoszone”
    /// w sesji zalogowanego ucznia. Tu uruchamiamy niewidoczny proces na koncie osoby zalogowanej przy monitorze.
    /// </summary>
    internal static class UserSession
    {
        /// <summary>Odświeża tapetę na pulpicie zalogowanego ucznia (bez wylogowania). false = nikt nie jest zalogowany.</summary>
        public static bool RefreshWallpaper(string imagePath)
        {
            if (string.IsNullOrEmpty(imagePath)) return false;
            // Mały skrypt PowerShell wywołuje to samo, co Ustawienia Windows: SystemParametersInfo(SPI_SETDESKWALLPAPER).
            string script =
                "$s='[DllImport(\"user32.dll\",CharSet=CharSet.Unicode)]public static extern bool SystemParametersInfo(int a,int b,string c,int d);';" +
                "Add-Type -Namespace SP -Name W -MemberDefinition $s;" +
                $"[void][SP.W]::SystemParametersInfo(20,0,'{imagePath.Replace("'", "''")}',3)";
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            string powershell = System.IO.Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            return RunAsActiveUser($"\"{powershell}\" -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encoded}",
                waitMs: 20000);
        }

        /// <summary>Ogłasza zmianę ustawień w sesji ucznia (np. „ImmersiveColorSet” = motyw, „TraySettings” = pasek zadań).</summary>
        public static Func<bool> BroadcastSettingChange(string area) => () =>
            RunHiddenScript(
                "$s='[DllImport(\"user32.dll\",CharSet=CharSet.Unicode)]public static extern IntPtr SendMessageTimeout(IntPtr h,uint m,IntPtr w,string l,uint f,uint t,out IntPtr r);';" +
                "Add-Type -Namespace SP -Name W -MemberDefinition $s;$r=[IntPtr]::Zero;" +
                $"[void][SP.W]::SendMessageTimeout([IntPtr]0xFFFF,0x1A,[IntPtr]::Zero,'{area}',2,3000,[ref]$r)");

        /// <summary>Włącza/wyłącza wygaszacz u zalogowanego ucznia od razu (minuty 0 = wyłączony).</summary>
        public static Func<bool> ApplyScreenSaver(int minutes) => () =>
            RunHiddenScript(
                "$s='[DllImport(\"user32.dll\")]public static extern bool SystemParametersInfo(int a,int b,IntPtr c,int d);';" +
                "Add-Type -Namespace SP -Name W -MemberDefinition $s;" +
                $"[void][SP.W]::SystemParametersInfo(17,{(minutes > 0 ? 1 : 0)},[IntPtr]::Zero,3);" +
                (minutes > 0 ? $"[void][SP.W]::SystemParametersInfo(15,{minutes * 60},[IntPtr]::Zero,3)" : ""));

        private static bool RunHiddenScript(string script)
        {
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            string powershell = System.IO.Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            return RunAsActiveUser($"\"{powershell}\" -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encoded}",
                waitMs: 20000);
        }

        /// <summary>
        /// Otwiera stronę w domyślnej przeglądarce zalogowanego ucznia (tak jak kliknięcie linku). false = nikt nie jest zalogowany.
        /// </summary>
        public static bool OpenUrl(string url)
        {
            var uri = new Uri(url, UriKind.Absolute);
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("Dozwolone są tylko adresy http i https.");
            string rundll = System.IO.Path.Combine(Environment.SystemDirectory, "rundll32.exe");
            // AbsoluteUri nie zawiera spacji ani cudzysłowów (są zakodowane), więc jest bezpiecznym argumentem.
            return RunAsActiveUser($"\"{rundll}\" url.dll,FileProtocolHandler {uri.AbsoluteUri}", waitMs: 0, visible: true);
        }

        /// <summary>
        /// Uruchamia skrypt PowerShell w sesji ucznia (bez okna konsoli, okna WPF ze skryptu są widoczne).
        /// false = nikt nie jest zalogowany.
        /// </summary>
        public static bool RunPowerShellAsActiveUser(string script, bool visible)
        {
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            string powershell = System.IO.Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            return RunAsActiveUser($"\"{powershell}\" -NoProfile -STA -ExecutionPolicy Bypass -EncodedCommand {encoded}", waitMs: 0, visible: visible);
        }

        /// <summary>Uruchamia polecenie na koncie zalogowanym przy monitorze (domyślnie bez okna). false = nikt nie jest zalogowany.</summary>
        public static bool RunAsActiveUser(string commandLine, int waitMs, bool visible = false) =>
            RunAsActiveUser(commandLine, waitMs, out _, visible);

        /// <summary>Jak wyżej; <paramref name="exitCode"/> = kod wyjścia, gdy proces skończył się w czasie <paramref name="waitMs"/>, inaczej null.</summary>
        public static bool RunAsActiveUser(string commandLine, int waitMs, out int? exitCode, bool visible = false)
        {
            exitCode = null;
            uint session = WTSGetActiveConsoleSessionId();
            if (session == 0xFFFFFFFF) return false;
            if (!WTSQueryUserToken(session, out IntPtr token))
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 1008 /* ERROR_NO_TOKEN – nikt nie jest zalogowany */) return false;
                throw new Win32Exception(err);
            }

            IntPtr env = IntPtr.Zero;
            try
            {
                CreateEnvironmentBlock(out env, token, false);
                var si = new STARTUPINFO
                {
                    cb = Marshal.SizeOf<STARTUPINFO>(),
                    lpDesktop = @"winsta0\default",
                    dwFlags = STARTF_USESHOWWINDOW,
                    wShowWindow = (short)(visible ? 1 : 0), // SW_SHOWNORMAL / SW_HIDE (przeglądarka nie może dostać „ukryj”)
                };
                if (!CreateProcessAsUser(token, null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false,
                        // CREATE_NO_WINDOW: programy konsolowe (PowerShell) bez czarnego okna; okna programów i tak się pokazują.
                        CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT, env, null, ref si, out PROCESS_INFORMATION pi))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                if (WaitForSingleObject(pi.hProcess, (uint)waitMs) == 0 && GetExitCodeProcess(pi.hProcess, out uint code))
                    exitCode = unchecked((int)code);
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                return true;
            }
            finally
            {
                if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
                CloseHandle(token);
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

        private const uint CREATE_NO_WINDOW = 0x08000000;
        private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        private const int STARTF_USESHOWWINDOW = 0x00000001;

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
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess, hThread;
            public int dwProcessId, dwThreadId;
        }

        /// <summary>SID konta zalogowanego przy monitorze albo null (nikt nie jest zalogowany / brak uprawnień).</summary>
        public static string ActiveUserSid()
        {
            uint session = WTSGetActiveConsoleSessionId();
            if (session == 0xFFFFFFFF || !WTSQueryUserToken(session, out IntPtr token)) return null;
            try
            {
                using (var id = new System.Security.Principal.WindowsIdentity(token)) return id.User?.Value;
            }
            finally { CloseHandle(token); }
        }

        [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
        [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);
        [DllImport("userenv.dll", SetLastError = true)] private static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
        [DllImport("userenv.dll")] private static extern bool DestroyEnvironmentBlock(IntPtr env);
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessAsUser(IntPtr token, string app, StringBuilder cmd, IntPtr procAttr, IntPtr threadAttr,
            bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    }
}
