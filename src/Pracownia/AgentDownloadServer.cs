using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace StraznikPracowni
{
    /// <summary>
    /// Udostępnianie instalatora agenta w sieci szkolnej (jak link do farmy renderującej):
    /// konsola nauczyciela wystawia stronę http://adres-nauczyciela:47812/ z przyciskiem pobierania.
    /// Działa tylko, gdy jest włączone i program jest otwarty; zapora wpuszcza wyłącznie sieć lokalną.
    /// </summary>
    internal static class AgentDownloadServer
    {
        public const int Port = 47812;
        private const string FirewallRule = "Straznik Pracowni - instalator agenta (HTTP)";

        private static HttpListener _listener;
        private static byte[] _package;
        private static string _fingerprint;
        private static int _downloads;

        public static bool IsRunning => _listener != null && _listener.IsListening;
        public static int Downloads => _downloads;
        public static event EventHandler Downloaded;

        public static void Start()
        {
            if (IsRunning) return;
            _package = AgentPackage.Build();
            _fingerprint = LabKeys.ShortFingerprint(LabKeys.Fingerprint(LabKeys.ConsoleCertificate()));

            Netsh($"advfirewall firewall delete rule name=\"{FirewallRule}\"");
            Netsh($"advfirewall firewall add rule name=\"{FirewallRule}\" dir=in action=allow protocol=TCP localport={Port} remoteip=localsubnet profile=any");

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://+:{Port}/");
            try { listener.Start(); }
            catch
            {
                Netsh($"advfirewall firewall delete rule name=\"{FirewallRule}\"");
                throw;
            }
            _listener = listener;
            new Thread(() => Loop(listener)) { IsBackground = true, Name = "Instalator agenta HTTP" }.Start();
        }

        public static void Stop()
        {
            var listener = _listener;
            _listener = null;
            try { listener?.Stop(); listener?.Close(); } catch { }
            Netsh($"advfirewall firewall delete rule name=\"{FirewallRule}\"");
        }

        /// <summary>Adresy, pod którymi uczniowie znajdą stronę (po jednym na kartę sieciową).</summary>
        public static List<string> Links()
        {
            var links = new List<string>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = nic.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                                                  && !g.Address.Equals(IPAddress.Any));
                foreach (var ua in props.UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address)
                        && !ua.Address.ToString().StartsWith("169.254."))
                    {
                        string link = $"http://{ua.Address}:{Port}/";
                        if (hasGateway) links.Insert(0, link); else links.Add(link); // karta z bramą (sieć szkolna) – pierwsza
                    }
            }
            return links;
        }

        private static void Loop(HttpListener listener)
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = listener.GetContext(); }
                catch { return; } // zatrzymano
                ThreadPool.QueueUserWorkItem(_ => Serve(ctx));
            }
        }

        private static void Serve(HttpListenerContext ctx)
        {
            try
            {
                var res = ctx.Response;
                string path = ctx.Request.Url.AbsolutePath;
                if (path.Equals("/" + AgentPackage.DownloadName, StringComparison.OrdinalIgnoreCase))
                {
                    res.ContentType = "application/octet-stream";
                    res.AddHeader("Content-Disposition", $"attachment; filename=\"{AgentPackage.DownloadName}\"");
                    res.ContentLength64 = _package.Length;
                    res.OutputStream.Write(_package, 0, _package.Length);
                    Interlocked.Increment(ref _downloads);
                    Downloaded?.Invoke(null, EventArgs.Empty);
                }
                else if (path.Equals("/instaluj.ps1", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] script = Encoding.UTF8.GetBytes(InstallScript(BaseUrl(ctx)));
                    res.ContentType = "text/plain; charset=utf-8";
                    res.ContentLength64 = script.Length;
                    res.OutputStream.Write(script, 0, script.Length);
                }
                else if (path == "/" || path.Equals("/index.html", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] html = Encoding.UTF8.GetBytes(Page(BaseUrl(ctx)));
                    res.ContentType = "text/html; charset=utf-8";
                    res.ContentLength64 = html.Length;
                    res.OutputStream.Write(html, 0, html.Length);
                }
                else res.StatusCode = 404;
                res.Close();
            }
            catch { try { ctx.Response.Abort(); } catch { } }
        }

        /// <summary>Adres, którym uczeń wszedł na stronę (ten sam trafia do polecenia i skryptu).</summary>
        private static string BaseUrl(HttpListenerContext ctx) => "http://" + ctx.Request.Url.Authority + "/";

        private static void Netsh(string args)
        {
            try
            {
                using (var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), args)
                       { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }))
                {
                    p.StandardOutput.ReadToEnd();
                    p.WaitForExit();
                }
            }
            catch { /* bez reguły zapory strona może być niewidoczna – sprawdzi to nauczyciel */ }
        }

        /// <summary>
        /// Polecenie do wklejenia w Wierszu polecenia (cmd), PowerShellu albo oknie Uruchom (Win+R).
        /// PowerShell pobiera plik bez znacznika „pobrano z internetu”, więc Inteligentna kontrola aplikacji
        /// go nie blokuje (tak jak przy farmie renderującej).
        /// </summary>
        public static string InstallCommand(string baseUrl) =>
            $"powershell -NoProfile -ExecutionPolicy Bypass -Command \"irm '{baseUrl.TrimEnd('/')}/instaluj.ps1' | iex\"";

        /// <summary>Skrypt pobierany przez polecenie: ściąga agenta do TEMP i uruchamia jego instalator (UAC).</summary>
        private static string InstallScript(string baseUrl) =>
            "$ErrorActionPreference = 'Stop'\r\n" +
            "$dir = Join-Path $env:TEMP 'StraznikPracowni'\r\n" +
            "New-Item -ItemType Directory -Force -Path $dir | Out-Null\r\n" +
            $"$exe = Join-Path $dir '{AgentPackage.DownloadName}'\r\n" +
            "Write-Host 'Pobieram agenta Straznika Pracowni...'\r\n" +
            $"Invoke-WebRequest -UseBasicParsing -Uri '{baseUrl.TrimEnd('/')}/{AgentPackage.DownloadName}' -OutFile $exe\r\n" +
            "Unblock-File -Path $exe\r\n" +
            "Write-Host 'Uruchamiam instalator - potwierdz uprawnienia administratora.'\r\n" +
            "try { Start-Process -FilePath $exe }\r\n" +
            "catch {\r\n" +
            "    Write-Host ''\r\n" +
            "    Write-Host 'Windows zablokowal instalator (Inteligentna kontrola aplikacji).' -ForegroundColor Yellow\r\n" +
            "    Write-Host 'Wylacz ja w Zabezpieczeniach Windows: Kontrola aplikacji i przegladarki ->'\r\n" +
            "    Write-Host 'Ustawienia Inteligentnej kontroli aplikacji -> Wylaczone, potem wklej polecenie instalacji jeszcze raz.'\r\n" +
            "    try { Start-Process 'windowsdefender://appbrowser' } catch { }\r\n" +
            $"    Write-Host '{baseUrl}'\r\n" +
            "}\r\n";

        private static string Page(string baseUrl) => $@"<!DOCTYPE html>
<html lang=""pl""><head><meta charset=""utf-8""><meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<title>Agent Strażnika Pracowni</title>
<style>
body{{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;font-family:'Segoe UI',system-ui,sans-serif;
color:#fff;background:radial-gradient(circle at 15% 20%,#4B2BFF55,transparent 40%),radial-gradient(circle at 85% 80%,#FF1F7A44,transparent 40%),#110F2A}}
.card{{max-width:640px;margin:24px;padding:36px 40px;border-radius:22px;background:#201D4ACC;border:1px solid #ffffff2b}}
h1{{margin:0 0 6px;font-size:26px}} h2{{font-size:17px;margin:26px 0 4px}} p,li{{color:#A29ECB;line-height:1.55}} li{{margin:6px 0}} b{{color:#fff}}
.btn{{display:inline-block;margin:10px 0 6px;padding:12px 22px;border-radius:14px;color:#fff;text-decoration:none;font-weight:600;border:0;
font-size:15px;cursor:pointer;background:linear-gradient(135deg,#4B2BFF,#8A3CFF)}} .ghost{{background:#ffffff1a;border:1px solid #ffffff33}}
textarea{{width:100%;box-sizing:border-box;margin-top:8px;padding:12px;border-radius:12px;border:1px solid #3D3A7A;background:#14123399;
color:#19C3FF;font:13px Consolas,monospace;resize:none}} .key{{font-family:Consolas,monospace;color:#19C3FF}} small{{color:#6E6A9A}}
</style>
<script>function kopiuj(id,ok){{var t=document.getElementById(id);t.select();try{{navigator.clipboard.writeText(t.value)}}catch(e){{document.execCommand('copy')}}
document.getElementById(ok).textContent='Skopiowano';}}</script></head><body><div class=""card"">
<h1>🛡️ Agent Strażnika Pracowni</h1>
<p>Instalator agenta dla komputerów uczniów w tej pracowni. Agent przyjmuje polecenia wyłącznie z komputera nauczyciela
<b>{WebUtility.HtmlEncode(Environment.MachineName)}</b>.</p>

<h2>Instalacja poleceniem (zalecana)</h2>
<textarea id=""cmd"" rows=""3"" readonly onclick=""this.select()"">{WebUtility.HtmlEncode(InstallCommand(baseUrl))}</textarea>
<button class=""btn"" onclick=""kopiuj('cmd','ok')"">Kopiuj polecenie</button> <small id=""ok""></small>
<ol>
<li>Naciśnij <b>Win + R</b> (albo otwórz <b>Wiersz polecenia</b>), wklej polecenie i naciśnij <b>Enter</b>.</li>
<li>Potwierdź uprawnienia administratora i kliknij <b>Zainstaluj agenta</b> (albo <b>Zaktualizuj agenta</b>).</li>
</ol>

<h2>Gdy Windows blokuje instalator</h2>
<p>Komunikat „Zasady kontroli aplikacji zablokowały ten plik” oznacza włączoną <b>Inteligentną kontrolę aplikacji</b>.
Wyłącza się ją w ustawieniach Windows (potrzebne konto administratora):</p>
<ol>
<li>Otwórz <b>Zabezpieczenia Windows</b> (przycisk poniżej albo Start → Zabezpieczenia Windows).</li>
<li><b>Kontrola aplikacji i przeglądarki</b> → <b>Ustawienia Inteligentnej kontroli aplikacji</b> → <b>Wyłączone</b>.</li>
<li>Wklej ponownie polecenie instalacji z góry strony.</li>
</ol>
<a class=""btn ghost"" href=""windowsdefender://appbrowser"">Otwórz Zabezpieczenia Windows</a>
<p><small>Ponowne włączenie tej funkcji wymaga reinstalacji Windows. Windows Defender działa dalej.</small></p>

<h2>Albo pobierz plik</h2>
<p>Działa tylko tam, gdzie Windows nie blokuje programów pobranych przeglądarką (Inteligentna kontrola aplikacji).</p>
<a class=""btn ghost"" href=""/{AgentPackage.DownloadName}"">⬇ Pobierz {AgentPackage.DownloadName}</a>

<p><small>Klucz komputera nauczyciela: <span class=""key"">{_fingerprint}</span> – instalator pokaże ten sam.</small></p>
</div></body></html>";
    }
}
