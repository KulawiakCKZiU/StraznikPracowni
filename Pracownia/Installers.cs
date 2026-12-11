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
