using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace StraznikPracowni
{
    /// <summary>
    /// Czy konto ma ustawione hasło. Windows nie podaje tego wprost, więc sprawdzamy, czy konto
    /// przyjmuje PUSTE hasło. Nieudana próba liczy się jak błędne hasło (blokada konta po 10 próbach),
    /// dlatego wynik zapamiętujemy w rejestrze i sprawdzamy ponownie tylko po zmianie hasła
    /// (rozpoznanej po dacie ostatniej zmiany hasła).
    /// </summary>
    internal static class PasswordState
    {
        private const string CacheKey = @"SOFTWARE\StraznikPracowni\PasswordState";

        // Data ostatniej zmiany hasła jest liczona z „wieku hasła”, więc między odczytami może się
        // różnić o sekundy – traktujemy ją jako tę samą przy różnicy do 2 minut.
        private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(2);

        /// <summary>
        /// true = hasło ustawione, false = brak hasła, null = nie udało się ustalić.
        /// <paramref name="allowProbe"/> = false → tylko pamięć podręczna (np. konto zablokowane – nie dokładamy prób).
        /// <paramref name="failedProbe"/> = true, gdy właśnie wykonaliśmy próbę zakończoną „złym hasłem”
        /// (taka próba mogła zablokować konto – AccountService to sprawdza i cofa).
        /// </summary>
        public static bool? Get(string sid, string name, DateTime? lastPasswordSet, bool allowProbe, out bool failedProbe)
        {
            failedProbe = false;
            var cached = ReadCache(sid);
            if (cached.HasValue && SameMoment(cached.Value.LastSet, lastPasswordSet))
                return cached.Value.HasPassword;
            if (!allowProbe) return null;

            bool? result = Probe(name);
            failedProbe = result == true;
            if (result.HasValue) Remember(sid, lastPasswordSet, result.Value);
            return result;
        }

        /// <summary>Zapisuje znany stan – wołane, gdy hasło ustawia sam program (bez próby logowania).</summary>
        public static void Remember(string sid, DateTime? lastPasswordSet, bool hasPassword)
        {
            try
            {
                using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var key = hklm.CreateSubKey(CacheKey + "\\" + sid))
                {
                    key.SetValue("LastSet", (lastPasswordSet?.Ticks ?? 0).ToString(), RegistryValueKind.String);
                    key.SetValue("HasPassword", hasPassword ? 1 : 0, RegistryValueKind.DWord);
                }
            }
            catch { /* bez pamięci podręcznej sprawdzimy ponownie następnym razem */ }
        }

        public static void Forget(string sid)
        {
            try
            {
                using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                    hklm.DeleteSubKeyTree(CacheKey + "\\" + sid, false);
            }
            catch { }
        }

        private static (DateTime? LastSet, bool HasPassword)? ReadCache(string sid)
        {
            try
            {
                using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var key = hklm.OpenSubKey(CacheKey + "\\" + sid))
                {
                    if (key == null || !(key.GetValue("HasPassword") is int has)) return null;
                    long.TryParse(key.GetValue("LastSet") as string, out long ticks);
                    return (ticks == 0 ? (DateTime?)null : new DateTime(ticks), has == 1);
                }
            }
            catch { return null; }
        }

        private static bool SameMoment(DateTime? a, DateTime? b)
        {
            if (!a.HasValue || !b.HasValue) return a.HasValue == b.HasValue;
            return (a.Value - b.Value).Duration() <= Tolerance;
        }

        // ---------- Próba pustego hasła ----------

        private const int LOGON32_LOGON_NETWORK = 3;   // najlżejszy typ: bez ładowania profilu
        private const int LOGON32_PROVIDER_DEFAULT = 0;

        private const int ERROR_LOGON_FAILURE = 1326;           // złe hasło → konto MA hasło
        private const int ERROR_ACCOUNT_RESTRICTION = 1327;     // puste hasło niedozwolone w sieci → BRAK hasła
        private const int ERROR_INVALID_LOGON_HOURS = 1328;
        private const int ERROR_INVALID_WORKSTATION = 1329;
        private const int ERROR_PASSWORD_EXPIRED = 1330;
        private const int ERROR_ACCOUNT_DISABLED = 1331;
        private const int ERROR_LOGON_TYPE_NOT_GRANTED = 1385;
        private const int ERROR_ACCOUNT_EXPIRED = 1793;
        private const int ERROR_PASSWORD_MUST_CHANGE = 1907;

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LogonUser(string user, string domain, string password,
            int logonType, int provider, out IntPtr token);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        private static bool? Probe(string name)
        {
            if (LogonUser(name, Environment.MachineName, "", LOGON32_LOGON_NETWORK, LOGON32_PROVIDER_DEFAULT, out IntPtr token))
            {
                CloseHandle(token);
                return false; // puste hasło przyjęte
            }

            switch (Marshal.GetLastWin32Error())
            {
                case ERROR_LOGON_FAILURE:
                    return true;

                // Te błędy Windows zwraca dopiero PO sprawdzeniu hasła – czyli puste hasło było poprawne.
                case ERROR_ACCOUNT_RESTRICTION:
                case ERROR_INVALID_LOGON_HOURS:
                case ERROR_INVALID_WORKSTATION:
                case ERROR_PASSWORD_EXPIRED:
                case ERROR_ACCOUNT_DISABLED:
                case ERROR_LOGON_TYPE_NOT_GRANTED:
                case ERROR_ACCOUNT_EXPIRED:
                case ERROR_PASSWORD_MUST_CHANGE:
                    return false;

                default:
                    return null; // np. konto zablokowane – nie wiadomo
            }
        }
    }
}
