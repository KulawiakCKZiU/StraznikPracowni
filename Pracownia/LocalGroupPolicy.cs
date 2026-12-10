using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace StraznikPracowni
{
    /// <summary>
    /// Lokalne zasady grupy komputera (to samo, co „gpedit.msc” → Konfiguracja komputera → Szablony administracyjne).
    /// Część ustawień (np. widżety w Windows 11) jest chroniona przed zapisem przez programy – Windows dopuszcza
    /// wtedy tylko zasady grupy, które stosuje sam klient zasad grupy. Używamy oficjalnego interfejsu IGroupPolicyObject.
    /// </summary>
    internal static class LocalGroupPolicy
    {
        /// <summary>Ustawia (value != null) albo usuwa (value == null) wartość DWORD zasady komputera i od razu ją stosuje.</summary>
        public static void SetMachineDword(string keyPath, string name, int? value)
        {
            Exception error = null;
            // Obiekt zasad grupy jest obiektem COM wymagającym wątku STA.
            var thread = new Thread(() =>
            {
                try { Write(keyPath, name, value); }
                catch (Exception ex) { error = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error != null) throw error;

            // Klient zasad grupy zapisuje zmianę do rejestru (w tle, zwykle w ciągu kilku sekund).
            RefreshPolicyEx(true, RP_FORCE);
        }

        private static void Write(string keyPath, string name, int? value)
        {
            var gpo = (IGroupPolicyObject)new GroupPolicyObject();
            try
            {
                Check(gpo.OpenLocalMachineGPO(GPO_OPEN_LOAD_REGISTRY), "otwarcie lokalnych zasad grupy");
                Check(gpo.GetRegistryKey(GPO_SECTION_MACHINE, out IntPtr hkey), "odczyt zasad komputera");
                using (var root = RegistryKey.FromHandle(new SafeRegistryHandle(hkey, true)))
                {
                    if (value.HasValue)
                        using (var key = root.CreateSubKey(keyPath))
                            key.SetValue(name, value.Value, RegistryValueKind.DWord);
                    else
                        using (var key = root.OpenSubKey(keyPath, true))
                            key?.DeleteValue(name, false);
                }
                Guid extension = RegistryExtension, snapIn = GpeSnapIn;
                Check(gpo.Save(true, true, ref extension, ref snapIn), "zapis lokalnych zasad grupy");
            }
            finally { Marshal.ReleaseComObject(gpo); }
        }

        private static void Check(int hr, string what)
        {
            if (hr < 0) throw new InvalidOperationException($"{what}: błąd 0x{hr:X8}", Marshal.GetExceptionForHR(hr));
        }

        private const uint GPO_OPEN_LOAD_REGISTRY = 1;
        private const uint GPO_SECTION_MACHINE = 2;
        private const uint RP_FORCE = 1;
        private static readonly Guid RegistryExtension = new Guid("35378EAC-683F-11D2-A89A-00C04FBBCFA2");
        private static readonly Guid GpeSnapIn = new Guid("8FC0B734-A0E1-11D1-A7D3-0000F87571E3");

        [DllImport("userenv.dll", SetLastError = true)]
        private static extern bool RefreshPolicyEx(bool machine, uint options);

        [ComImport, Guid("EA502722-A23D-11D1-A7D3-0000F87571E3")]
        private class GroupPolicyObject { }

        [ComImport, Guid("EA502723-A23D-11D1-A7D3-0000F87571E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IGroupPolicyObject
        {
            [PreserveSig] int New([MarshalAs(UnmanagedType.LPWStr)] string domainName, [MarshalAs(UnmanagedType.LPWStr)] string displayName, uint flags);
            [PreserveSig] int OpenDSGPO([MarshalAs(UnmanagedType.LPWStr)] string path, uint flags);
            [PreserveSig] int OpenLocalMachineGPO(uint flags);
            [PreserveSig] int OpenRemoteMachineGPO([MarshalAs(UnmanagedType.LPWStr)] string computerName, uint flags);
            [PreserveSig] int Save([MarshalAs(UnmanagedType.Bool)] bool machine, [MarshalAs(UnmanagedType.Bool)] bool add, ref Guid extension, ref Guid app);
            [PreserveSig] int Delete();
            [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int maxLength);
            [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int maxLength);
            [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name);
            [PreserveSig] int GetPath([MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int maxPath);
            [PreserveSig] int GetDSPath(uint section, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int maxPath);
            [PreserveSig] int GetFileSysPath(uint section, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int maxPath);
            [PreserveSig] int GetRegistryKey(uint section, out IntPtr key);
            [PreserveSig] int GetOptions(out uint options);
            [PreserveSig] int SetOptions(uint options, uint mask);
            [PreserveSig] int GetType(out int type);
            [PreserveSig] int GetMachineName([MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int maxLength);
            [PreserveSig] int GetPropertySheetPages(out IntPtr pages, out uint count);
        }
    }
}
