using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace StraznikPracowni
{
    /// <summary>
    /// Agent: pobranie i cicha instalacja programu wydawanego przez electron-builder (opis wydania latest.yml + instalator NSIS).
    /// Instalator trafia do %ProgramData%\StraznikPracowni\Instalatory (kolejne konta – bez ponownego pobierania).
    /// </summary>
    internal static class Installers
    {
        private static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "StraznikPracowni", "Instalatory");

        /// <summary>Zwraca zainstalowaną wersję albo null (wtedy <paramref name="error"/>).</summary>
        public static string InstallPerUser(string manifestUrl, string name, out string error)
        {
            error = null;
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            string yml;
            try
            {
                using (var web = new WebClient { Encoding = System.Text.Encoding.UTF8 })
                    yml = web.DownloadString(manifestUrl);
            }
            catch (Exception ex) { error = "Nie udało się sprawdzić najnowszej wersji: " + ex.Message; return null; }

            string version = Field(yml, "version"), file = Field(yml, "path"), sha = Field(yml, "sha512");
            if (file == null || sha == null || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            { error = "Nieznany format opisu wydania."; return null; }

            PrepareFolder();
            string target = Path.Combine(Folder, file);
            if (!File.Exists(target) || Sha512(target) != sha)
            {
                string part = target + ".part";
                try
                {
                    var url = new Uri(new Uri(manifestUrl), Uri.EscapeDataString(file));
                    using (var web = new WebClient()) web.DownloadFile(url, part);
                    if (Sha512(part) != sha) { File.Delete(part); error = "Pobrany instalator jest uszkodzony (suma kontrolna się nie zgadza)."; return null; }
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(part, target);
                }
                catch (Exception ex)
                {
                    try { File.Delete(part); } catch { }
                    error = "Nie udało się pobrać instalatora: " + ex.Message;
                    return null;
                }
            }

            // Cicha instalacja na koncie ucznia (instalator „dla użytkownika” – bez uprawnień administratora).
            // Druga próba po błędzie: tuż po zalogowaniu (pulpit ucznia jeszcze się uruchamia) albo przy skanowaniu świeżo
            // pobranego pliku przez antywirus instalator potrafi paść (np. kod 0xC0000005) – chwilę później działa.
            for (int attempt = 1; ; attempt++)
            {
                bool started;
                int? code;
                try { started = UserSession.RunAsActiveUser($"\"{target}\" /S", 10 * 60 * 1000, out code); }
                catch (Exception ex) { error = "Nie udało się uruchomić instalatora: " + ex.Message; return null; }
                if (!started) { error = "Nikt nie jest zalogowany – program instaluje się na koncie ucznia."; return null; }
                if (code == null) { error = "Instalator nie skończył pracy w ciągu 10 minut."; return null; }
                if (code == 0) return version ?? "?";
                if (attempt >= 2) { error = $"Instalator zakończył się błędem (kod {code}, 0x{code:X8})."; return null; }
                AgentLog.Write($"Instalacja {name}: instalator zakończył się błędem (kod {code}) – ponawiam za 15 s");
                System.Threading.Thread.Sleep(15000);
            }
        }

        // ---------- WinRAR: instalacja dla wszystkich kont (konto systemowe) ----------

        private const string RarLabPage = "https://www.rarlab.com/download.htm";

        /// <summary>
        /// Najnowszy polski WinRAR (64-bit) z rarlab.com: numer wersji z nazwy pliku na stronie pobierania, instalator
        /// sprawdzony podpisem cyfrowym producenta (win.rar GmbH), cicha instalacja „/S” dla wszystkich kont.
        /// Zwraca zainstalowaną wersję albo null (wtedy <paramref name="error"/>).
        /// </summary>
        public static string InstallWinRar(out string error)
        {
            error = null;
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            string page;
            try { using (var web = new WebClient()) page = web.DownloadString(RarLabPage); }
            catch (Exception ex) { error = "Nie udało się sprawdzić najnowszej wersji: " + ex.Message; return null; }

            int best = 0;
            foreach (Match m in Regex.Matches(page, @"/rar/winrar-x64-(\d{3,4})pl\.exe", RegexOptions.IgnoreCase))
                best = Math.Max(best, int.Parse(m.Groups[1].Value));
            if (best == 0) { error = "Na stronie rarlab.com nie ma polskiej wersji WinRAR."; return null; }
            string version = (best / 100) + "." + (best % 100).ToString("00"); // 723 -> 7.23

            string installed = InstalledWinRarVersion();
            if (installed != null && (installed == version || installed.StartsWith(version + "."))) return version + " (już była)";

            PrepareFolder();
            string file = $"winrar-x64-{best}pl.exe", target = Path.Combine(Folder, file);
            if (!File.Exists(target) || !IsSignedBy(target, "win.rar GmbH"))
            {
                string part = target + ".part";
                try
                {
                    using (var web = new WebClient()) web.DownloadFile("https://www.rarlab.com/rar/" + file, part);
                    if (!IsSignedBy(part, "win.rar GmbH"))
                    {
                        File.Delete(part);
                        error = "Pobrany instalator nie ma ważnego podpisu producenta (win.rar GmbH) – nie instaluję.";
                        return null;
                    }
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(part, target);
                }
                catch (Exception ex)
                {
                    try { File.Delete(part); } catch { }
                    error = "Nie udało się pobrać instalatora: " + ex.Message;
                    return null;
                }
            }

            try
            {
                using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target, "/S")
                       { UseShellExecute = false, CreateNoWindow = true }))
                {
                    if (!p.WaitForExit(10 * 60 * 1000)) { error = "Instalator nie skończył pracy w ciągu 10 minut."; return null; }
                    if (p.ExitCode != 0) { error = $"Instalator zakończył się błędem (kod {p.ExitCode})."; return null; }
                }
            }
            catch (Exception ex) { error = "Nie udało się uruchomić instalatora: " + ex.Message; return null; }
            return version;
        }

        private static string InstalledWinRarVersion()
        {
            foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry64, Microsoft.Win32.RegistryView.Registry32 })
            {
                try
                {
                    using (var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, view))
                    using (var k = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WinRAR archiver"))
                        if (k?.GetValue("DisplayVersion") is string v) return v.Trim();
                }
                catch { }
            }
            return null;
        }

        /// <summary>Podpis Authenticode ważny (WinVerifyTrust, bez łączenia z siecią w sprawie odwołań) i wystawiony dla <paramref name="publisher"/>.</summary>
        private static bool IsSignedBy(string path, string publisher)
        {
            if (WinTrust.Verify(path) != 0) return false;
            try
            {
                var cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(
                    System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(path));
                string cn = cert.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false);
                return string.Equals(cn, publisher, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static class WinTrust
        {
            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
            private sealed class FileInfo
            {
                public uint cbStruct = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(FileInfo));
                public string pcwszFilePath;
                public IntPtr hFile = IntPtr.Zero;
                public IntPtr pgKnownSubject = IntPtr.Zero;
            }

            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
            private sealed class Data
            {
                public uint cbStruct = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(Data));
                public IntPtr pPolicyCallbackData = IntPtr.Zero;
                public IntPtr pSIPClientData = IntPtr.Zero;
                public uint dwUIChoice = 2;            // WTD_UI_NONE
                public uint fdwRevocationChecks = 0;   // WTD_REVOKE_NONE
                public uint dwUnionChoice = 1;         // WTD_CHOICE_FILE
                public IntPtr pFile;
                public uint dwStateAction = 0;
                public IntPtr hWVTStateData = IntPtr.Zero;
                public IntPtr pwszURLReference = IntPtr.Zero;
                public uint dwProvFlags = 0x10;        // WTD_CACHE_ONLY_URL_RETRIEVAL
                public uint dwUIContext = 0;
                public IntPtr pSignatureSettings = IntPtr.Zero;
            }

            [System.Runtime.InteropServices.DllImport("wintrust.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
            private static extern int WinVerifyTrust(IntPtr hwnd, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPStruct)] Guid action, Data data);

            private static readonly Guid GenericVerifyV2 = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

            public static int Verify(string path)
            {
                var file = new FileInfo { pcwszFilePath = path };
                IntPtr pFile = System.Runtime.InteropServices.Marshal.AllocHGlobal(System.Runtime.InteropServices.Marshal.SizeOf(file));
                try
                {
                    System.Runtime.InteropServices.Marshal.StructureToPtr(file, pFile, false);
                    return WinVerifyTrust(new IntPtr(-1), GenericVerifyV2, new Data { pFile = pFile }); // INVALID_HANDLE_VALUE: bez okien
                }
                finally
                {
                    System.Runtime.InteropServices.Marshal.DestroyStructure(pFile, typeof(FileInfo));
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(pFile);
                }
            }
        }

        /// <summary>Folder tylko do odczytu dla uczniów (zapis: SYSTEM i administratorzy) – nikt nie podłoży własnego pliku.</summary>
        private static void PrepareFolder()
        {
            var dir = Directory.CreateDirectory(Folder);
            var acl = new System.Security.AccessControl.DirectorySecurity();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const System.Security.AccessControl.InheritanceFlags inherit =
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit;
            void Allow(System.Security.Principal.WellKnownSidType who, System.Security.AccessControl.FileSystemRights rights) =>
                acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(who, null), rights, inherit,
                    System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            Allow(System.Security.Principal.WellKnownSidType.LocalSystemSid, System.Security.AccessControl.FileSystemRights.FullControl);
            Allow(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, System.Security.AccessControl.FileSystemRights.FullControl);
            Allow(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, System.Security.AccessControl.FileSystemRights.ReadAndExecute);
            try { dir.SetAccessControl(acl); } catch { /* agent uruchomiony ręcznie, bez uprawnień – zostaje dziedziczenie */ }
        }

        /// <summary>Wartość pola najwyższego poziomu z latest.yml (np. „path: Plik.exe”).</summary>
        private static string Field(string yml, string key)
        {
            var m = Regex.Match(yml, "^" + Regex.Escape(key) + @":\s*'?([^'\r\n]+?)'?\s*$", RegexOptions.Multiline);
            return m.Success ? m.Groups[1].Value : null;
        }

        private static string Sha512(string path)
        {
            using (var sha = SHA512.Create())
            using (var f = File.OpenRead(path))
                return Convert.ToBase64String(sha.ComputeHash(f));
        }
    }
}
