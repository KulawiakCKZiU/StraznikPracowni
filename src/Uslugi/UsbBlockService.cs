using Microsoft.Win32;

namespace StraznikPracowni
{
    /// <summary>
    /// Blokada pamięci wymiennych – zasada Windows „Wszystkie klasy magazynów wymiennych: odmów dostępu”
    /// (Szablony administracyjne → System → Dostęp do magazynu wymiennego). Pendrive'y, dyski zewnętrzne,
    /// telefony jako pamięć i płyty są niedostępne; mysz, klawiatura, słuchawki i kamera działają normalnie.
    /// </summary>
    internal static class UsbBlockService
    {
        private const string Key = @"SOFTWARE\Policies\Microsoft\Windows\RemovableStorageDevices";
        private const string Value = "Deny_All";

        public static bool IsBlocked()
        {
            using (var k = Registry.LocalMachine.OpenSubKey(Key))
                return k?.GetValue(Value) is int v && v == 1;
        }

        public static void Block()
        {
            using (var k = Registry.LocalMachine.CreateSubKey(Key))
                k.SetValue(Value, 1, RegistryValueKind.DWord);
        }

        public static void Unblock()
        {
            using (var k = Registry.LocalMachine.OpenSubKey(Key, writable: true))
            {
                if (k == null) return;
                k.DeleteValue(Value, throwOnMissingValue: false);
                if (k.ValueCount > 0 || k.SubKeyCount > 0) return;
            }
            Registry.LocalMachine.DeleteSubKey(Key, throwOnMissingSubKey: false);
        }
    }
}
