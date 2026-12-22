using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace StraznikPracowni
{
    /// <summary>
    /// Hotspot mobilny Windows (ten sam co w Ustawieniach → Sieć → Hotspot mobilny): komputer nauczyciela tworzy
    /// własną sieć Wi-Fi, do której łączy się telefon z pilotem. Obsługa przez interfejs WinRT
    /// NetworkOperatorTetheringManager – wywoływany z PowerShella (bez dodatkowych bibliotek w Strażniku).
    /// </summary>
    internal static class MobileHotspot
    {
        public sealed class State
        {
            public bool On;
            public int Clients;
            public string Ssid;
            public string Error;
        }

        public static State Status() => Run("status", null, null);
        public static State Start(string ssid, string password) => Run("start", ssid, password);
        public static State Stop() => Run("stop", null, null);

        /// <summary>Adres tego komputera w sieci hotspotu (Windows nadaje zwykle 192.168.137.1); null = jeszcze go nie ma.</summary>
        public static string HostAddress()
        {
            string fallback = null;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                bool virtualAp = nic.Description.IndexOf("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) >= 0;
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                {
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = a.Address.ToString();
                    // 169.254.x.x – adres awaryjny karty bez sieci (np. drugiej karty Wi-Fi Direct albo hotspotu tuż
                    // po włączeniu, zanim Windows nada mu właściwy) – telefon pod nim komputera nie znajdzie.
                    if (ip.StartsWith("169.254.")) continue;
                    if (ip.StartsWith("192.168.137.")) return ip; // adres hotspotu Windows
                    if (virtualAp && fallback == null) fallback = ip;
                }
            }
            return fallback;
        }

        private const string Script = @"
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
function Out-State($h) { $h | ConvertTo-Json -Compress }
try {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $ext = [System.WindowsRuntimeSystemExtensions].GetMethods()
    $asOp = $ext | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select-Object -First 1
    $asAct = $ext | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction' } | Select-Object -First 1
    function Wait-Op($op, [Type]$t) { $task = $asOp.MakeGenericMethod($t).Invoke($null, @($op)); $null = $task.Wait(60000); $task.Result }
    function Wait-Act($a) { $task = $asAct.Invoke($null, @($a)); $null = $task.Wait(60000) }
    $null = [Windows.Networking.Connectivity.NetworkInformation, Windows.Networking.Connectivity, ContentType = WindowsRuntime]
    $null = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager, Windows.Networking.NetworkOperators, ContentType = WindowsRuntime]
    $resultType = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult]

    $profile = [Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile()
    if (-not $profile) { Out-State @{ error = 'Ten komputer nie ma połączenia z siecią – Windows włącza hotspot tylko przy działającym połączeniu.' }; exit }
    $cap = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::GetTetheringCapabilityFromConnectionProfile($profile)
    if ($cap -ne 'Enabled') { Out-State @{ error = ""Hotspot mobilny jest niedostępny na tym komputerze ($cap)."" }; exit }
    $m = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::CreateFromConnectionProfile($profile)

    $op = $env:STRAZNIK_HOTSPOT_OP
    if ($op -eq 'start') {
        $c = $m.GetCurrentAccessPointConfiguration()
        if ($c.Ssid -ne $env:STRAZNIK_HOTSPOT_SSID -or $c.Passphrase -ne $env:STRAZNIK_HOTSPOT_PASS) {
            if ($m.TetheringOperationalState -eq 'On') { $null = Wait-Op ($m.StopTetheringAsync()) $resultType }
            $c.Ssid = $env:STRAZNIK_HOTSPOT_SSID
            $c.Passphrase = $env:STRAZNIK_HOTSPOT_PASS
            Wait-Act ($m.ConfigureAccessPointAsync($c))
        }
        if ($m.TetheringOperationalState -ne 'On') {
            $r = Wait-Op ($m.StartTetheringAsync()) $resultType
            if ($r.Status -ne 'Success') { Out-State @{ error = ""Windows nie włączył hotspotu ($($r.Status)) $($r.AdditionalErrorMessage)"".Trim() }; exit }
        }
    }
    elseif ($op -eq 'stop') {
        if ($m.TetheringOperationalState -eq 'On') { $null = Wait-Op ($m.StopTetheringAsync()) $resultType }
    }
    Out-State @{ on = ($m.TetheringOperationalState -eq 'On'); clients = $m.ClientCount; ssid = $m.GetCurrentAccessPointConfiguration().Ssid }
}
catch { Out-State @{ error = 'Hotspot: ' + $_.Exception.Message } }
";

        private static State Run(string op, string ssid, string password)
        {
            var psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(Script)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            // Nazwa i hasło sieci w zmiennych środowiskowych procesu – nie w wierszu poleceń (widocznym dla innych programów).
            psi.EnvironmentVariables["STRAZNIK_HOTSPOT_OP"] = op;
            psi.EnvironmentVariables["STRAZNIK_HOTSPOT_SSID"] = ssid ?? "";
            psi.EnvironmentVariables["STRAZNIK_HOTSPOT_PASS"] = password ?? "";
            try
            {
                using (var p = Process.Start(psi))
                {
                    p.StandardError.ReadToEndAsync();
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(90000);
                    string line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("{"));
                    if (line == null) return new State { Error = "Hotspot: brak odpowiedzi z Windows." };
                    var d = LabProtocol.FromJson(line);
                    return new State { On = d.Bool("on"), Clients = (int)d.Long("clients"), Ssid = d.Str("ssid"), Error = d.Str("error") };
                }
            }
            catch (Exception ex) { return new State { Error = "Hotspot: " + ex.Message }; }
        }
    }
}
