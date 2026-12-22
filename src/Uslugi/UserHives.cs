using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace StraznikPracowni
{
    /// <summary>
    /// Dostęp do gałęzi HKCU WSZYSTKICH kont na komputerze (także niezalogowanych)
    /// oraz profilu „Default”, z którego Windows kopiuje ustawienia dla nowych kont.
    /// Potrzebne dla zasad użytkownika (np. wymuszona tapeta), których Windows nie czyta z HKLM.
    /// </summary>
    internal static class UserHives
    {
        private static readonly IntPtr HKEY_USERS = new IntPtr(unchecked((int)0x80000003));
        private const string ProfileListKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";

        /// <summary>
        /// Wykonuje <paramref name="action"/> na gałęzi każdego konta.
        /// Zwraca listę problemów (pusta = wszystko się udało).
        /// </summary>
        public static List<string> ForEach(Action<RegistryKey> action)
        {
            var errors = new List<string>();

            // Ładowanie cudzych plików NTUSER.DAT wymaga tych uprawnień (administrator je ma, ale wyłączone).
            EnablePrivilege("SeRestorePrivilege");
            EnablePrivilege("SeBackupPrivilege");

            using (var hku = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64))
            {
                foreach (var profile in GetProfiles())
                {
                    try
                    {
                        // Konto zalogowane – jego gałąź jest już w HKEY_USERS.
                        if (profile.Sid != null)
                            using (var loaded = hku.OpenSubKey(profile.Sid, true))
                                if (loaded != null)
                                {
                                    action(loaded);
                                    continue;
                                }

                        if (!File.Exists(profile.HiveFile)) continue;

                        // Konto niezalogowane – tymczasowo podpinamy jego plik NTUSER.DAT.
                        string mount = "StraznikPracowni_" + (profile.Sid ?? "Default");
                        int rc = RegLoadKey(HKEY_USERS, mount, profile.HiveFile);
                        if (rc != 0)
                        {
                            errors.Add($"{profile.Name}: nie można otworzyć profilu (kod {rc})");
                            continue;
                        }

                        try
                        {
                            using (var key = hku.OpenSubKey(mount, true))
                                action(key);
                        }
                        finally
                        {
                            // Wszystkie uchwyty do gałęzi muszą być zamknięte przed odpięciem.
                            GC.Collect();
                            GC.WaitForPendingFinalizers();
                            RegUnLoadKey(HKEY_USERS, mount);
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"{profile.Name}: {ex.Message}");
                    }
                }
            }

            return errors;
        }

        private sealed class Profile
        {
            public string Name;     // do komunikatów (folder profilu)
            public string Sid;      // null dla profilu „Default”
            public string HiveFile; // ścieżka do NTUSER.DAT
        }

        private static List<Profile> GetProfiles()
        {
            var result = new List<Profile>();

            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var list = hklm.OpenSubKey(ProfileListKey))
            {
                if (list == null) return result;

                // S-1-5-21-… = zwykłe konta (lokalne i domenowe); pomijamy konta systemowe.
                foreach (var sid in list.GetSubKeyNames().Where(s => s.StartsWith("S-1-5-21-")))
                    using (var key = list.OpenSubKey(sid))
                    {
                        if (!(key?.GetValue("ProfileImagePath") is string dir)) continue;
                        dir = Environment.ExpandEnvironmentVariables(dir);
                        result.Add(new Profile
                        {
                            Name = Path.GetFileName(dir),
                            Sid = sid,
                            HiveFile = Path.Combine(dir, "NTUSER.DAT"),
                        });
                    }

                if (list.GetValue("Default") is string defaultDir)
                {
                    defaultDir = Environment.ExpandEnvironmentVariables(defaultDir);
                    result.Add(new Profile
                    {
                        Name = "Default (nowe konta)",
                        Sid = null,
                        HiveFile = Path.Combine(defaultDir, "NTUSER.DAT"),
                    });
                }
            }

            return result;
        }

        // ---------- WinAPI ----------

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegLoadKey(IntPtr hKey, string lpSubKey, string lpFile);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegUnLoadKey(IntPtr hKey, string lpSubKey);

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct TOKEN_PRIVILEGES
        {
            public int PrivilegeCount;
            public LUID Luid;
            public int Attributes;
        }

        private const int TOKEN_ADJUST_PRIVILEGES = 0x20;
        private const int TOKEN_QUERY = 0x08;
        private const int SE_PRIVILEGE_ENABLED = 0x02;

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LookupPrivilegeValue(string systemName, string name, out LUID luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll,
            ref TOKEN_PRIVILEGES newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        private static void EnablePrivilege(string name)
        {
            if (!OpenProcessToken(Process.GetCurrentProcess().Handle,
                    TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out IntPtr token))
                return;
            try
            {
                if (!LookupPrivilegeValue(null, name, out LUID luid)) return;
                var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
                AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
            finally
            {
                CloseHandle(token);
            }
        }
    }
}
