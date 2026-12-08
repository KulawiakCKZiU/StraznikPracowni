using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace StraznikPracowni
{
    /// <summary>
    /// Dostawca poświadczeń Strażnika (CredentialProvider\StraznikCP.dll, wbudowany w program).
    /// Agent rozpakowuje go do folderu instalacji i rejestruje przy każdym starcie; usuwa przy odinstalowaniu.
    /// Dopóki agent niczego nie zleci, dostawca nie pokazuje na ekranie logowania żadnego kafelka.
    /// </summary>
    internal static class CredentialProviderSetup
    {
        public const string Clsid = "{408FC9E9-281B-40A3-B097-F5927981BA91}";
        private const string PipeName = "StraznikPracowniLogon";
        private const string ProvidersKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\" + Clsid;
        private const string ClassKey = @"SOFTWARE\Classes\CLSID\" + Clsid;
        private const string FilePrefix = "StraznikCP-";

        private static RegistryKey Hklm => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

        /// <summary>Rozpakowuje i rejestruje dostawcę (tylko 64-bitowy Windows). Nowa wersja = nowy plik, bo stary może być w użyciu.</summary>
        public static void Ensure()
        {
            try
            {
                if (!Environment.Is64BitOperatingSystem) return;
                byte[] dll;
                using (var s = typeof(CredentialProviderSetup).Assembly.GetManifestResourceStream("StraznikCP.dll"))
                {
                    if (s == null) return;
                    dll = new byte[s.Length];
                    s.Read(dll, 0, dll.Length);
                }
                string hash;
                using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(dll), 0, 6).Replace("-", "").ToLowerInvariant();

                Directory.CreateDirectory(AgentInstaller.InstallFolder);
                string path = Path.Combine(AgentInstaller.InstallFolder, FilePrefix + hash + ".dll");
                if (!File.Exists(path)) File.WriteAllBytes(path, dll);

                using (var hklm = Hklm)
                {
                    using (var cls = hklm.CreateSubKey(ClassKey))
                        cls.SetValue("", "Straznik Pracowni");
                    using (var inproc = hklm.CreateSubKey(ClassKey + @"\InprocServer32"))
                    {
                        if (!string.Equals(inproc.GetValue("") as string, path, StringComparison.OrdinalIgnoreCase))
                            AgentLog.Write("Dostawca poświadczeń: rejestracja " + Path.GetFileName(path));
                        inproc.SetValue("", path);
                        inproc.SetValue("ThreadingModel", "Apartment");
                    }
                    using (var cp = hklm.CreateSubKey(ProvidersKey))
                        cp.SetValue("", "Straznik Pracowni");
                }
                DeleteOldFiles(keep: path);
            }
            catch (Exception ex) { AgentLog.Write("Dostawca poświadczeń: błąd rejestracji – " + ex.Message); }
        }

        /// <summary>Wyrejestrowuje dostawcę i usuwa jego pliki (plik w użyciu – przy następnym uruchomieniu komputera).</summary>
        public static void Remove()
        {
            try
            {
                using (var hklm = Hklm)
                {
                    hklm.DeleteSubKeyTree(ProvidersKey, false);
                    hklm.DeleteSubKeyTree(ClassKey, false);
                }
            }
            catch (Exception ex) { AgentLog.Write("Dostawca poświadczeń: błąd wyrejestrowania – " + ex.Message); }
            DeleteOldFiles(keep: null);
        }

        private static void DeleteOldFiles(string keep)
        {
            if (!Directory.Exists(AgentInstaller.InstallFolder)) return;
            foreach (string f in Directory.GetFiles(AgentInstaller.InstallFolder, FilePrefix + "*.dll"))
            {
                if (keep != null && string.Equals(f, keep, StringComparison.OrdinalIgnoreCase)) continue;
                try { File.Delete(f); }
                catch { MoveFileEx(f, null, 4 /* MOVEFILE_DELAY_UNTIL_REBOOT */); } // ekran logowania ma go jeszcze otwartego
            }
        }

        /// <summary>
        /// Przekazuje konto i hasło dostawcy na ekranie logowania. true = dostawca przyjął (Windows zaraz loguje).
        /// false = dostawcy nie ma (np. nie załadował się) – wtedy agent użyje wpisywania na ekranie.
        /// </summary>
        public static bool SendLogon(string user, string password, TimeSpan wait)
        {
            var end = DateTime.UtcNow + wait;
            while (DateTime.UtcNow < end)
            {
                try
                {
                    using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                    {
                        pipe.Connect(1000);
                        pipe.ReadMode = PipeTransmissionMode.Message;
                        byte[] msg = Encoding.Unicode.GetBytes("LOGON\n" + user + "\n" + password);
                        try { pipe.Write(msg, 0, msg.Length); }
                        finally { Array.Clear(msg, 0, msg.Length); }
                        var reply = new byte[64];
                        int n = pipe.Read(reply, 0, reply.Length);
                        return Encoding.Unicode.GetString(reply, 0, n) == "OK";
                    }
                }
                catch (TimeoutException) { }
                catch (IOException) { Thread.Sleep(500); }
                catch (UnauthorizedAccessException) { return false; }
            }
            return false;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool MoveFileEx(string existing, string target, int flags);
    }
}
