using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace StraznikPracowni
{
    /// <summary>
    /// Ekran (wyłączanie ekranu, wygaszacz, uśpienie) i motyw systemu, z opcjonalną blokadą zmiany przez uczniów.
    /// - wyłączanie ekranu i uśpienie: ustawienia zasilania CAŁEGO komputera (aktywny plan zasilania);
    ///   blokada = zasady „Zasilanie” w HKLM (Ustawienia Windows pokazują je jako zarządzane przez organizację),
    /// - wygaszacz i motyw: ustawienia KAŻDEGO konta (UserHives); blokada = zasady użytkownika w profilu każdego konta.
    /// Wybór (minuty, motyw, blokady) zapamiętujemy w HKLM\SOFTWARE\StraznikPracowni do wyświetlenia stanu.
    /// </summary>
    internal static class PersonalizationService
    {
        private const string AppKey = @"SOFTWARE\StraznikPracowni";
        private const string PowerPolicyKey = @"SOFTWARE\Policies\Microsoft\Power\PowerSettings";

        // Ustawienia zasilania: grupa + ustawienie (wartości w sekundach, 0 = nigdy).
        private static readonly Guid SubVideo = new Guid("7516b95f-f776-4464-8c53-06167f40cc99");
        private static readonly Guid VideoIdle = new Guid("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e");   // wyłącz ekran po
        private static readonly Guid SubSleep = new Guid("238c9fa8-0aad-41ed-83f4-97be242c8f20");
        private static readonly Guid StandbyIdle = new Guid("29f6c1db-86da-48c5-9fdb-f2b67b1f44da"); // uśpij po

        // Wygaszacz (konto): zwykłe ustawienia i zasady (zasady wyszarzają opcję w Windows).
        private const string DesktopKey = @"Control Panel\Desktop";
        private const string ScreenSaverPolicyKey = @"Software\Policies\Microsoft\Windows\Control Panel\Desktop";

        // Motyw (konto) i zasady blokujące jego zmianę.
        private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        private const string ExplorerPolicyKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        private const string SystemPolicyKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\System";

        private static RegistryKey Hklm() => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

        /// <summary>
        /// Gałąź HKCU konta, którego stan pokazujemy. W konsoli – bieżące konto. W agencie (usługa = konto SYSTEM,
        /// którego HKCU nie ma nic wspólnego z uczniem) – konto zalogowane przy monitorze; null, gdy nikt nie jest zalogowany.
        /// </summary>
        private static RegistryKey OpenUserKey(string path)
        {
            bool system;
            using (var me = System.Security.Principal.WindowsIdentity.GetCurrent()) system = me.IsSystem;
            if (!system) return Registry.CurrentUser.OpenSubKey(path);

            string sid = UserSession.ActiveUserSid();
            if (sid == null) return null;
            using (var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64))
                return users.OpenSubKey(sid + "\\" + path);
        }

        /// <summary>Czy w agencie znamy konto, z którego czytamy faktyczny stan (w konsoli zawsze).</summary>
        private static bool HaveUser()
        {
            using (var me = System.Security.Principal.WindowsIdentity.GetCurrent())
                return !me.IsSystem || UserSession.ActiveUserSid() != null;
        }

        // =====================================================================
        //  Ekran i uśpienie
        // =====================================================================

        public static int GetDisplayOffMinutes() => ReadPowerMinutes(SubVideo, VideoIdle);
        public static int GetSleepMinutes() => ReadPowerMinutes(SubSleep, StandbyIdle);
        public static bool IsScreenLocked() => ReadAppInt("ScreenLocked") == 1;

        public static int GetScreenSaverMinutes()
        {
            // Faktyczny stan konta (zasada ma pierwszeństwo); gdy nie ma kogo zapytać – zapamiętany wybór.
            if (HaveUser())
                using (var policy = OpenUserKey(ScreenSaverPolicyKey))
                using (var desk = OpenUserKey(DesktopKey))
                {
                    string Get(string name) => (policy?.GetValue(name) ?? desk?.GetValue(name)) as string;
                    bool active = Get("ScreenSaveActive") == "1";
                    bool hasFile = !string.IsNullOrEmpty(Get("SCRNSAVE.EXE"));
                    int.TryParse(Get("ScreenSaveTimeOut"), out int seconds);
                    return active && hasFile ? Math.Max(1, seconds / 60) : 0;
                }
            return ReadAppInt("ScreenSaverMinutes") ?? 0;
        }

        /// <summary>Zapisuje wszystkie trzy ustawienia ekranu (z blokadą albo bez). Zwraca problemy z kontami.</summary>
        public static List<string> SetScreen(int displayOffMinutes, int screenSaverMinutes, int sleepMinutes, bool locked)
        {
            WritePower(SubVideo, VideoIdle, displayOffMinutes, locked);
            WritePower(SubSleep, StandbyIdle, sleepMinutes, locked);

            WriteAppInt("ScreenSaverMinutes", screenSaverMinutes);
            WriteAppInt("ScreenLocked", locked ? 1 : 0);

            string scr = screenSaverMinutes > 0 ? ChooseScreenSaver() : null;
            string active = screenSaverMinutes > 0 ? "1" : "0";
            string timeout = (Math.Max(1, screenSaverMinutes) * 60).ToString();

            var problems = UserHives.ForEach(hkcu =>
            {
                using (var desk = hkcu.CreateSubKey(DesktopKey))
                {
                    desk.SetValue("ScreenSaveActive", active, RegistryValueKind.String);
                    desk.SetValue("ScreenSaveTimeOut", timeout, RegistryValueKind.String);
                    if (scr != null) desk.SetValue("SCRNSAVE.EXE", scr, RegistryValueKind.String);
                    else desk.DeleteValue("SCRNSAVE.EXE", false);
                }

                if (locked)
                    using (var policy = hkcu.CreateSubKey(ScreenSaverPolicyKey))
                    {
                        policy.SetValue("ScreenSaveActive", active, RegistryValueKind.String);
                        policy.SetValue("ScreenSaveTimeOut", timeout, RegistryValueKind.String);
                        if (scr != null) policy.SetValue("SCRNSAVE.EXE", scr, RegistryValueKind.String);
                        else policy.DeleteValue("SCRNSAVE.EXE", false);
                    }
                else
                    using (var policy = hkcu.OpenSubKey(ScreenSaverPolicyKey, true))
                    {
                        policy?.DeleteValue("ScreenSaveActive", false);
                        policy?.DeleteValue("ScreenSaveTimeOut", false);
                        policy?.DeleteValue("SCRNSAVE.EXE", false);
                    }
            });

            // Bieżące konto – od razu (inne konta przy następnym logowaniu).
            SystemParametersInfo(SPI_SETSCREENSAVEACTIVE, screenSaverMinutes > 0 ? 1u : 0u, IntPtr.Zero, SPIF_UPDATE);
            if (screenSaverMinutes > 0)
                SystemParametersInfo(SPI_SETSCREENSAVETIMEOUT, (uint)(screenSaverMinutes * 60), IntPtr.Zero, SPIF_UPDATE);
            return problems;
        }

        /// <summary>Wygaszacz wybrany wcześniej na tym koncie, a gdy go brak – „Wstążki”.</summary>
        private static string ChooseScreenSaver()
        {
            using (var desk = OpenUserKey(DesktopKey))
                if (desk?.GetValue("SCRNSAVE.EXE") is string current && current.Length > 0 && File.Exists(current))
                    return current;

            string system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string ribbons = Path.Combine(system32, "Ribbons.scr");
            return File.Exists(ribbons) ? ribbons : Path.Combine(system32, "scrnsave.scr");
        }

        private static int ReadPowerMinutes(Guid subgroup, Guid setting)
        {
            // Zasada (blokada) ma pierwszeństwo przed planem zasilania.
            using (var hklm = Hklm())
            using (var policy = hklm.OpenSubKey(PowerPolicyKey + "\\" + setting.ToString("D").ToUpperInvariant()))
                if (policy?.GetValue("ACSettingIndex") is int seconds)
                    return seconds / 60;

            Guid scheme = ActiveScheme();
            return PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out uint value) == 0
                ? (int)(value / 60) : 0;
        }

        private static void WritePower(Guid subgroup, Guid setting, int minutes, bool locked)
        {
            uint seconds = (uint)(minutes * 60);

            // 1) aktywny plan zasilania (zasilanie sieciowe i bateria) – działa od razu
            Guid scheme = ActiveScheme();
            Check(PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, seconds));
            Check(PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, seconds));
            Check(PowerSetActiveScheme(IntPtr.Zero, ref scheme));

            // 2) zasada – blokuje zmianę w Ustawieniach Windows
            string policyPath = PowerPolicyKey + "\\" + setting.ToString("D").ToUpperInvariant();
            using (var hklm = Hklm())
            {
                if (locked)
                    using (var policy = hklm.CreateSubKey(policyPath))
                    {
                        policy.SetValue("ACSettingIndex", (int)seconds, RegistryValueKind.DWord);
                        policy.SetValue("DCSettingIndex", (int)seconds, RegistryValueKind.DWord);
                    }
                else
                    hklm.DeleteSubKeyTree(policyPath, false);
            }
        }

        private static Guid ActiveScheme()
        {
            Check(PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr));
            try { return Marshal.PtrToStructure<Guid>(ptr); }
            finally { LocalFree(ptr); }
        }

        private static void Check(uint error)
        {
            if (error != 0) throw new System.ComponentModel.Win32Exception((int)error);
        }

        // =====================================================================
        //  Motyw systemu
        // =====================================================================

        public static bool IsThemeLocked() => ReadAppInt("ThemeLocked") == 1;
        public static bool IsTaskbarLocked() => ReadAppInt("TaskbarLocked") == 1;

        public static bool IsDarkTheme()
        {
            if (HaveUser())
                using (var key = OpenUserKey(PersonalizeKey))
                    // Brak wartości = Windows używa jasnego motywu.
                    return (key?.GetValue("SystemUsesLightTheme") ?? key?.GetValue("AppsUseLightTheme")) is int light && light == 0;
            return ReadAppInt("ThemeDark") == 1;
        }

        /// <summary>Jasny/ciemny motyw (system i aplikacje) dla wszystkich kont, z blokadą albo bez.</summary>
        public static List<string> SetTheme(bool dark, bool locked)
        {
            WriteAppInt("ThemeDark", dark ? 1 : 0);
            WriteAppInt("ThemeLocked", locked ? 1 : 0);
            int light = dark ? 0 : 1;

            var problems = UserHives.ForEach(hkcu =>
            {
                using (var key = hkcu.CreateSubKey(PersonalizeKey))
                {
                    key.SetValue("AppsUseLightTheme", light, RegistryValueKind.DWord);
                    key.SetValue("SystemUsesLightTheme", light, RegistryValueKind.DWord);
                }

                // „Nie zezwalaj na zmianę motywu” + „…koloru i wyglądu” (strona Kolory w Ustawieniach).
                SetPolicyFlag(hkcu, ExplorerPolicyKey, "NoThemesTab", locked);
                SetPolicyFlag(hkcu, SystemPolicyKey, "NoDispAppearancePage", locked);
            });

            // Powiadamiamy otwarte okna bieżącego konta, żeby od razu przełączyły kolory.
            SendMessageTimeout(new IntPtr(HWND_BROADCAST), WM_SETTINGCHANGE, IntPtr.Zero, "ImmersiveColorSet",
                SMTO_ABORTIFHUNG, 1000, out _);
            return problems;
        }

        private static void SetPolicyFlag(RegistryKey root, string path, string name, bool on)
        {
            if (on)
                using (var key = root.CreateSubKey(path))
                    key.SetValue(name, 1, RegistryValueKind.DWord);
            else
                using (var key = root.OpenSubKey(path, true))
                    key?.DeleteValue(name, false);
        }

        // =====================================================================
        //  Pasek zadań
        // =====================================================================

        // Ustawienia konta (HKCU każdego konta).
        private const string SearchKey = @"Software\Microsoft\Windows\CurrentVersion\Search";
        private const string AdvancedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

        // Zasady komputera (HKLM) – blokują zmianę w Ustawieniach Windows.
        private const string SearchPolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\Windows Search";
        private const string ExplorerMachinePolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\Explorer";
        private const string WidgetsPolicyKey = @"SOFTWARE\Policies\Microsoft\Dsh";

        /// <summary>Wyszukaj: 0 = ukryte, 1 = ikona, 2 = pole wyszukiwania.</summary>
        public static (int Search, bool TaskView, bool Widgets, bool Locked) GetTaskbar()
        {
            bool locked = ReadAppInt("TaskbarLocked") == 1;
            if (!HaveUser())
                return (ReadAppInt("TaskbarSearch") ?? 2, ReadAppInt("TaskbarTaskView") != 0, ReadAppInt("TaskbarWidgets") == 1, locked);

            // Faktyczny stan konta; zasady komputera mają pierwszeństwo (tak samo jak w Windows).
            using (var hklm = Hklm())
            using (var searchPolicy = hklm.OpenSubKey(SearchPolicyKey))
            using (var explorerPolicy = hklm.OpenSubKey(ExplorerMachinePolicyKey))
            using (var s = OpenUserKey(SearchKey))
            using (var a = OpenUserKey(AdvancedKey))
            {
                // 0 = ukryte, 1 = ikona, 2 = pole, 3 = ikona z napisem (pokazujemy jako „Ikona”).
                object mode = searchPolicy?.GetValue("SearchOnTaskbarMode") ?? s?.GetValue("SearchboxTaskbarMode");
                int search = mode is int sv ? (sv == 3 ? 1 : Math.Max(0, Math.Min(sv, 2))) : 2;
                bool taskView = !(a?.GetValue("ShowTaskViewButton") is int tv) || tv == 1;
                if (explorerPolicy?.GetValue("HideTaskViewButton") is int hide && hide == 1) taskView = false;
                bool widgets = !(a?.GetValue("TaskbarDa") is int da) || da == 1;
                if (WidgetsDisabledByPolicy()) widgets = false;
                return (search, taskView, widgets, locked);
            }
        }

        /// <summary>
        /// Ustawia pasek zadań na wszystkich kontach. Blokada: zasady komputera dla wyszukiwania i Widoku zadań.
        /// Widżety ukrywamy zawsze zasadą komputera – Windows 11 (ochrona UCPD) nie pozwala programom
        /// zmieniać ich przełącznika na kontach, a zasada od razu uniemożliwia też ich włączenie.
        /// </summary>
        public static List<string> SetTaskbar(int search, bool taskView, bool widgets, bool locked)
        {
            WriteAppInt("TaskbarSearch", search);
            WriteAppInt("TaskbarTaskView", taskView ? 1 : 0);
            WriteAppInt("TaskbarWidgets", widgets ? 1 : 0);
            WriteAppInt("TaskbarLocked", locked ? 1 : 0);

            var machine = new List<string>();
            // Każdą zasadę komputera zapisujemy osobno: odmowa przy jednej (np. ochrona widżetów w nowszym
            // Windows 11) nie może zatrzymać pozostałych ani ustawień kont.
            void Step(string what, Action action)
            {
                try { action(); }
                catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                                           ex is IOException || ex is InvalidOperationException)
                {
                    machine.Add(ex is IOException ? $"{what}: {ex.Message}" : $"{what}: {ex.GetType().Name} – {ex.Message}");
                }
            }

            using (var hklm = Hklm())
            {
                // Wyszukaj – zasada „Konfiguruj wyszukiwanie na pasku zadań” (te same wartości 0/1/2).
                Step("zasada wyszukiwania", () =>
                {
                    if (locked)
                        using (var key = hklm.CreateSubKey(SearchPolicyKey))
                            key.SetValue("SearchOnTaskbarMode", search, RegistryValueKind.DWord);
                    else
                        using (var key = hklm.OpenSubKey(SearchPolicyKey, true))
                            key?.DeleteValue("SearchOnTaskbarMode", false);
                });

                // Widok zadań – zasada potrafi go tylko ukryć.
                Step("zasada Widoku zadań", () => SetPolicyFlag(hklm, ExplorerMachinePolicyKey, "HideTaskViewButton", locked && !taskView));

                // Widżety – „Zezwalaj na widżety: nie”. Nowszy Windows 11 (ochrona UCPD) nie pozwala programom zapisać
                // tej zasady wprost – wtedy wpisujemy ją do lokalnych zasad grupy i stosuje ją sam Windows.
                Step("zasada widżetów", () =>
                {
                    try
                    {
                        if (!widgets)
                            using (var key = hklm.CreateSubKey(WidgetsPolicyKey))
                                key.SetValue("AllowNewsAndInterests", 0, RegistryValueKind.DWord);
                        else
                            using (var key = hklm.OpenSubKey(WidgetsPolicyKey, true))
                                key?.DeleteValue("AllowNewsAndInterests", false);
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
                    {
                        LocalGroupPolicy.SetMachineDword(WidgetsPolicyKey, "AllowNewsAndInterests", widgets ? (int?)null : 0);
                        // Klient zasad grupy stosuje zmianę w tle – czekamy chwilę, żeby od razu zgłosić wynik.
                        for (int i = 0; i < 20 && WidgetsDisabledByPolicy() == widgets; i++) System.Threading.Thread.Sleep(500);
                        if (WidgetsDisabledByPolicy() == widgets)
                            throw new IOException("zapisano w lokalnych zasadach grupy – Windows zastosuje je przy najbliższym odświeżeniu zasad (najpóźniej po ponownym uruchomieniu)");
                    }
                });
            }

            var widgetUserErrors = new List<string>();
            var problems = UserHives.ForEach(hkcu =>
            {
                using (var s = hkcu.CreateSubKey(SearchKey))
                    s.SetValue("SearchboxTaskbarMode", search, RegistryValueKind.DWord);
                using (var a = hkcu.CreateSubKey(AdvancedKey))
                {
                    a.SetValue("ShowTaskViewButton", taskView ? 1 : 0, RegistryValueKind.DWord);
                    // Przełącznik widżetów bywa chroniony przez Windows (UCPD) – wtedy działa sama zasada komputera.
                    try { a.SetValue("TaskbarDa", widgets ? 1 : 0, RegistryValueKind.DWord); }
                    catch (Exception ex) { widgetUserErrors.Add(ex.GetType().Name + " – " + ex.Message); }
                }
            });

            // Widżety: gdy nie udało się ani przez zasadę komputera, ani na kontach – nauczyciel musi o tym wiedzieć.
            if (machine.Any(m => m.StartsWith("zasada widżetów") && !m.Contains("zasadach grupy")) && widgetUserErrors.Count > 0)
                problems.Add("widżety: Windows nie pozwolił ich " + (widgets ? "włączyć" : "ukryć") + " (ochrona ustawień widżetów)");
            problems.InsertRange(0, machine);

            // Pasek zadań bieżącego konta odświeża się po tym powiadomieniu (pozostałe konta – przy logowaniu).
            SendMessageTimeout(new IntPtr(HWND_BROADCAST), WM_SETTINGCHANGE, IntPtr.Zero, "TraySettings",
                SMTO_ABORTIFHUNG, 1000, out _);
            return problems;
        }

        private static bool WidgetsDisabledByPolicy()
        {
            using (var hklm = Hklm())
            using (var key = hklm.OpenSubKey(WidgetsPolicyKey))
                return key?.GetValue("AllowNewsAndInterests") is int v && v == 0;
        }

        // =====================================================================
        //  Pomocnicze
        // =====================================================================

        private static int? ReadAppInt(string name)
        {
            using (var hklm = Hklm())
            using (var app = hklm.OpenSubKey(AppKey))
                return app?.GetValue(name) is int v ? v : (int?)null;
        }

        private static void WriteAppInt(string name, int value)
        {
            using (var hklm = Hklm())
            using (var app = hklm.CreateSubKey(AppKey))
                app.SetValue(name, value, RegistryValueKind.DWord);
        }

        // ---------- WinAPI ----------

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActiveScheme(IntPtr rootPowerKey, out IntPtr activePolicyGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerSetActiveScheme(IntPtr rootPowerKey, ref Guid schemeGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid,
            ref Guid subGroupGuid, ref Guid settingGuid, out uint value);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid,
            ref Guid subGroupGuid, ref Guid settingGuid, uint value);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid,
            ref Guid subGroupGuid, ref Guid settingGuid, uint value);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr mem);

        private const uint SPI_SETSCREENSAVETIMEOUT = 0x000F;
        private const uint SPI_SETSCREENSAVEACTIVE = 0x0011;
        private const uint SPIF_UPDATE = 0x01 | 0x02; // zapisz + powiadom

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SystemParametersInfo(uint action, uint uParam, IntPtr vParam, uint winIni);

        private const int HWND_BROADCAST = 0xFFFF;
        private const uint WM_SETTINGCHANGE = 0x001A;
        private const uint SMTO_ABORTIFHUNG = 0x0002;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam,
            uint flags, uint timeout, out IntPtr result);
    }
}
