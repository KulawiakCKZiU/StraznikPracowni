using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace StraznikPracowni
{
    /// <summary>
    /// Blokada całego internetu Zaporą Windows: jedna reguła „blokuj ruch wychodzący” do wszystkich adresów poza siecią
    /// lokalną. Działa dla każdego programu (nie tylko przeglądarek); sieć szkolna (konsola nauczyciela, udostępnianie
    /// plików, drukarki) działa dalej. Uczeń bez uprawnień administratora reguły nie zmieni.
    /// </summary>
    internal static class InternetBlockService
    {
        private const string RuleName = "Straznik Pracowni - blokada internetu";

        // Wszystko poza adresami prywatnymi (10/8, 172.16/12, 192.168/16), lokalnymi (127/8, 169.254/16)
        // i rozgłoszeniowymi (224.0.0.0 i wyżej) – IPv4; w IPv6 poza fc00::/7, fe80::/10 i ff00::/8.
        private const string BlockedRanges =
            "0.0.0.0-9.255.255.255,11.0.0.0-126.255.255.255,128.0.0.0-169.253.255.255,169.255.0.0-172.15.255.255," +
            "172.32.0.0-192.167.255.255,192.169.0.0-223.255.255.255," +
            "::-fbff:ffff:ffff:ffff:ffff:ffff:ffff:ffff,fe00::-fe7f:ffff:ffff:ffff:ffff:ffff:ffff:ffff," +
            "fec0::-feff:ffff:ffff:ffff:ffff:ffff:ffff:ffff";

        private const string PolicyKey = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy";
        private static readonly string[] Profiles = { "DomainProfile", "StandardProfile", "PublicProfile" };

        /// <summary>Czy reguła blokady jest w zaporze (odczyt z rejestru – bez uruchamiania netsh przy każdym odświeżeniu).</summary>
        public static bool IsBlocked()
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(PolicyKey + @"\FirewallRules"))
                {
                    if (k == null) return false;
                    foreach (string name in k.GetValueNames())
                        if (k.GetValue(name) is string rule && rule.IndexOf("|Name=" + RuleName + "|", StringComparison.Ordinal) >= 0)
                            return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>Włącza blokadę; zwraca ostrzeżenia (np. że trzeba było włączyć wyłączoną zaporę).</summary>
        public static List<string> Block()
        {
            var warnings = new List<string>();
            Netsh($"advfirewall firewall delete rule name=\"{RuleName}\"", ignoreErrors: true);
            Netsh($"advfirewall firewall add rule name=\"{RuleName}\" dir=out action=block remoteip={BlockedRanges} profile=any enable=yes");
            // Wyłączona zapora nie stosuje żadnych reguł – blokada działa tylko przy włączonej.
            if (!IsFirewallOn())
            {
                Netsh("advfirewall set allprofiles state on");
                warnings.Add("Zapora Windows była wyłączona – została włączona (bez niej blokada internetu nie działa).");
            }
            return warnings;
        }

        public static void Unblock() =>
            Netsh($"advfirewall firewall delete rule name=\"{RuleName}\"", ignoreErrors: true);

        private static bool IsFirewallOn()
        {
            foreach (string profile in Profiles)
            {
                using (var k = Registry.LocalMachine.OpenSubKey(PolicyKey + "\\" + profile))
                    if (k?.GetValue("EnableFirewall") is int on && on == 0) return false;
                // Zasady grupy mogą zaporę wyłączyć niezależnie od ustawienia powyżej.
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\WindowsFirewall\" + profile))
                    if (k?.GetValue("EnableFirewall") is int on && on == 0) return false;
            }
            return true;
        }

        private static void Netsh(string args, bool ignoreErrors = false)
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using (var p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0 && !ignoreErrors)
                    throw new InvalidOperationException("Zapora Windows: " + output.Trim());
            }
        }
    }
}
