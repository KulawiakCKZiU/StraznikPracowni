using System;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace StraznikPracowni
{
    /// <summary>Stałe informacje o komputerze (wczytywane raz, w tle – WMI bywa powolne).</summary>
    internal sealed class SystemSnapshot
    {
        public string ComputerName = Environment.MachineName;
        public string OsName = "Windows";
        public string OsVersion = "";
        public string Manufacturer = "";
        public string Model = "";
        public string CpuName = "";
        public int Cores;
        public int Threads = Environment.ProcessorCount;
        public ulong TotalRam;
        public string IpAddress = "brak połączenia";
        public string MacAddress = "—";
        public string Gateway = "—";
        public string AdapterName = "—";
        public string LinkSpeed = "—";
    }

    internal static class SystemInfo
    {
        public static SystemSnapshot Load()
        {
            var s = new SystemSnapshot();
            Try(() => LoadOs(s));
            Try(() => LoadHardware(s));
            Try(() => LoadNetwork(s));
            s.TotalRam = GetMemory().Total;
            return s;
        }

        private static void LoadOs(SystemSnapshot s)
        {
            foreach (var os in Query("SELECT Caption FROM Win32_OperatingSystem"))
                s.OsName = ((string)os["Caption"]).Replace("Microsoft ", "").Trim();

            using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            {
                string display = key?.GetValue("DisplayVersion") as string;  // np. „24H2”
                string build = key?.GetValue("CurrentBuild") as string;
                object ubr = key?.GetValue("UBR");
                s.OsVersion = string.Join(" · ", new[]
                {
                    display != null ? "wersja " + display : null,
                    build != null ? $"kompilacja {build}{(ubr != null ? "." + ubr : "")}" : null,
                }.Where(x => x != null));
            }
        }

        private static void LoadHardware(SystemSnapshot s)
        {
            foreach (var cs in Query("SELECT Manufacturer, Model FROM Win32_ComputerSystem"))
            {
                s.Manufacturer = ((cs["Manufacturer"] as string) ?? "").Trim();
                s.Model = ((cs["Model"] as string) ?? "").Trim();
            }

            foreach (var cpu in Query("SELECT Name, NumberOfCores FROM Win32_Processor"))
            {
                s.CpuName = System.Text.RegularExpressions.Regex.Replace(((string)cpu["Name"]).Trim(), @"\s+", " ");
                s.Cores += Convert.ToInt32(cpu["NumberOfCores"]);
            }
        }

        private static void LoadNetwork(SystemSnapshot s)
        {
            // Aktywna karta sieciowa z bramą domyślną = połączenie, którym komputer „wychodzi” do sieci.
            var nic = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                            && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                            && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .OrderByDescending(n => n.GetIPProperties().GatewayAddresses
                    .Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
                .FirstOrDefault();
            if (nic == null) return;

            var props = nic.GetIPProperties();
            var ip = props.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
            if (ip != null) s.IpAddress = ip.Address.ToString();

            var gw = props.GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork);
            if (gw != null) s.Gateway = gw.Address.ToString();

            var mac = nic.GetPhysicalAddress().GetAddressBytes();
            if (mac.Length > 0) s.MacAddress = string.Join("-", mac.Select(b => b.ToString("X2")));

            s.AdapterName = nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? "Ethernet (kabel)"
                : nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? "Wi-Fi"
                : nic.Name;

            if (nic.Speed > 0)
                s.LinkSpeed = nic.Speed >= 1_000_000_000 ? $"{nic.Speed / 1_000_000_000.0:0.#} Gb/s" : $"{nic.Speed / 1_000_000} Mb/s";
        }

        // ---------- Dane „na żywo” ----------

        public static (ulong Total, ulong Used) GetMemory()
        {
            var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
            if (!GlobalMemoryStatusEx(ref m)) return (0, 0);
            return (m.ullTotalPhys, m.ullTotalPhys - m.ullAvailPhys);
        }

        public static (long Total, long Used) GetSystemDisk()
        {
            var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory));
            return (drive.TotalSize, drive.TotalSize - drive.TotalFreeSpace);
        }

        public static TimeSpan GetUptime() => TimeSpan.FromMilliseconds(GetTickCount64());

        // ---------- Formatowanie ----------

        public static string FormatGb(double bytes) => $"{bytes / (1024.0 * 1024 * 1024):0.#} GB";

        public static string FormatUptime(TimeSpan t)
        {
            // Krótko, żeby zmieściło się na karcie: „3 dni 4 h”, „4 h 12 min”, „12 min”.
            if (t.TotalMinutes < 1) return "przed chwilą";
            if (t.Days > 0) return $"{t.Days} {(t.Days == 1 ? "dzień" : "dni")} {t.Hours} h";
            if (t.Hours > 0) return $"{t.Hours} h {t.Minutes} min";
            return $"{t.Minutes} min";
        }

        // ---------- Pomocnicze ----------

        private static ManagementBaseObject[] Query(string wql)
        {
            using (var searcher = new ManagementObjectSearcher(wql))
                return searcher.Get().Cast<ManagementBaseObject>().ToArray();
        }

        private static void Try(Action action)
        {
            try { action(); } catch { /* brak danej nie może zablokować pulpitu */ }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();
    }

    /// <summary>Obciążenie procesora liczone z różnicy czasów systemowych między kolejnymi odczytami.</summary>
    internal sealed class CpuSampler
    {
        private ulong _idle, _kernel, _user;

        public CpuSampler() => Sample(out _, out _, out _);

        /// <summary>Procent zajętości CPU od poprzedniego wywołania (0–100).</summary>
        public double Next()
        {
            Sample(out ulong idle, out ulong kernel, out ulong user);
            ulong dIdle = idle - _idle, dKernel = kernel - _kernel, dUser = user - _user;
            _idle = idle; _kernel = kernel; _user = user;

            ulong total = dKernel + dUser; // czas jądra zawiera już czas bezczynności
            return total == 0 ? 0 : Math.Max(0, Math.Min(100, (total - dIdle) * 100.0 / total));
        }

        private void Sample(out ulong idle, out ulong kernel, out ulong user)
        {
            GetSystemTimes(out long i, out long k, out long u);
            idle = (ulong)i; kernel = (ulong)k; user = (ulong)u;
            if (_idle == 0 && _kernel == 0) { _idle = idle; _kernel = kernel; _user = user; }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    }
}
