using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace StraznikPracowni
{
    /// <summary>
    /// Pilot w telefonie: strona http://adres-hotspotu:47814/?k=klucz z podglądem ekranu i przyciskami slajdów.
    /// Przycisk naciska klawisz (→, ←) w oknie, które jest na wierzchu na komputerze nauczyciela – działa z PowerPointem,
    /// PDF-em, Google Slides; „Zamroź widok” – PilotScreen. Wpuszcza tylko sieć hotspotu i tylko z kluczem z kodu QR.
    /// </summary>
    internal static class PilotServer
    {
        public const int Port = 47814;
        private const string FirewallRule = "Straznik Pracowni - pilot w telefonie (HTTP)";

        private static HttpListener _listener;
        private static string _token;
        private static DateTime _lastPhone;

        public static bool IsRunning => _listener != null && _listener.IsListening;
        /// <summary>Strona pilota jest otwarta w telefonie (telefon pyta o stan co 2 s).</summary>
        public static bool PhoneConnected => DateTime.UtcNow - _lastPhone < TimeSpan.FromSeconds(6);

        public static void Start(string token)
        {
            _token = token;
            if (IsRunning) return;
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
            new Thread(() => Loop(listener)) { IsBackground = true, Name = "Pilot HTTP" }.Start();
        }

        public static void Stop()
        {
            PilotScreen.Unfreeze();
            var listener = _listener;
            _listener = null;
            try { listener?.Stop(); listener?.Close(); } catch { }
            Netsh($"advfirewall firewall delete rule name=\"{FirewallRule}\"");
        }

        private static void Loop(HttpListener listener)
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = listener.GetContext(); } catch { return; }
                ThreadPool.QueueUserWorkItem(_ => Handle(ctx));
            }
        }

        private static void Handle(HttpListenerContext ctx)
        {
            try
            {
                var req = ctx.Request;
                // Tylko sieć hotspotu (telefon) – nie pracownia ani sieć szkolna, nawet z kluczem.
                string hotspot = MobileHotspot.HostAddress();
                if (hotspot == null || req.LocalEndPoint?.Address.ToString() != hotspot) { Send(ctx, 403, "text/plain; charset=utf-8", "Pilot działa tylko w sieci hotspotu."); return; }
                if (!TokenOk(req.QueryString["k"])) { Send(ctx, 403, "text/plain; charset=utf-8", "Nieprawidłowy klucz – zeskanuj kod QR w Strażniku jeszcze raz."); return; }

                string path = req.Url.AbsolutePath;
                if (path == "/" && req.HttpMethod == "GET") { Send(ctx, 200, "text/html; charset=utf-8", PilotWebPage.Html); return; }
                if (path == "/api/state")
                {
                    _lastPhone = DateTime.UtcNow;
                    Send(ctx, 200, "application/json; charset=utf-8", StateJson(true));
                    return;
                }
                if (path == "/api/screen")
                {
                    _lastPhone = DateTime.UtcNow;
                    var jpeg = PilotScreen.Preview();
                    if (jpeg == null) { Send(ctx, 204, "text/plain; charset=utf-8", ""); return; }
                    SendBytes(ctx, 200, "image/jpeg", jpeg);
                    return;
                }
                if (path == "/api/key" && req.HttpMethod == "POST")
                {
                    _lastPhone = DateTime.UtcNow;
                    string action = req.QueryString["a"];
                    bool ok = Press(action);
                    Send(ctx, ok ? 200 : 400, "application/json; charset=utf-8", StateJson(ok));
                    return;
                }
                Send(ctx, 404, "text/plain; charset=utf-8", "Nie ma takiej strony.");
            }
            catch { try { ctx.Response.Abort(); } catch { } }
        }

        private static bool TokenOk(string given)
        {
            string token = _token;
            if (string.IsNullOrEmpty(given) || token == null || given.Length != token.Length) return false;
            int diff = 0;
            for (int i = 0; i < token.Length; i++) diff |= given[i] ^ token[i];
            return diff == 0;
        }

        private static string StateJson(bool ok) => LabProtocol.ToJson(new System.Collections.Generic.Dictionary<string, object>
            { ["ok"] = ok, ["window"] = ForegroundTitle(), ["frozen"] = PilotScreen.Frozen });

        private static void Send(HttpListenerContext ctx, int status, string type, string body) =>
            SendBytes(ctx, status, type, Encoding.UTF8.GetBytes(body));

        private static void SendBytes(HttpListenerContext ctx, int status, string type, byte[] data)
        {
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = type;
            ctx.Response.Headers["Cache-Control"] = "no-store";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            ctx.Response.ContentLength64 = data.Length;
            ctx.Response.OutputStream.Write(data, 0, data.Length);
            ctx.Response.Close();
        }

        // ---------- Klawisze ----------

        private static bool Press(string action)
        {
            switch (action)
            {
                case "next": Key(0x27, extended: true); return true;   // →
                case "prev": Key(0x25, extended: true); return true;   // ←
                case "freeze": PilotScreen.ToggleFreeze(); return true; // zamroź / odmroź widok
                default: return false;
            }
        }

        private static void Key(ushort vk, bool extended = false)
        {
            uint flags = extended ? 1u : 0u;
            var inputs = new[]
            {
                new INPUT { type = 1, ki = new KEYBDINPUT { wVk = vk, dwFlags = flags } },
                new INPUT { type = 1, ki = new KEYBDINPUT { wVk = vk, dwFlags = flags | 2 } },
            };
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        }

        /// <summary>Okno na wierzchu (telefon pokazuje, czym steruje).</summary>
        private static string ForegroundTitle()
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return "";
            var sb = new StringBuilder(256);
            GetWindowText(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        // ---------- Klucz i hasło (zapisane w profilu nauczyciela, zaszyfrowane DPAPI) ----------

        public sealed class Settings { public string Ssid, Password, Token; }

        private static string SettingsFile => Path.Combine(LabKeys.ConsoleFolder, "pilot.dat");

        public static Settings LoadSettings(bool regenerate = false)
        {
            if (!regenerate)
                try
                {
                    var plain = ProtectedData.Unprotect(File.ReadAllBytes(SettingsFile), null, DataProtectionScope.CurrentUser);
                    var d = LabProtocol.FromJson(Encoding.UTF8.GetString(plain));
                    if (d.Str("password") != null && d.Str("token") != null)
                        return new Settings { Ssid = d.Str("ssid") ?? "Straznik-Pilot", Password = d.Str("password"), Token = d.Str("token") };
                }
                catch { /* brak pliku – tworzymy nowe */ }

            var s = new Settings { Ssid = "Straznik-Pilot", Password = Random("abcdefghjkmnpqrstuvwxyz23456789", 12), Token = Random("ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789", 24) };
            Directory.CreateDirectory(LabKeys.ConsoleFolder);
            var json = LabProtocol.ToJson(new System.Collections.Generic.Dictionary<string, object> { ["ssid"] = s.Ssid, ["password"] = s.Password, ["token"] = s.Token });
            File.WriteAllBytes(SettingsFile, ProtectedData.Protect(Encoding.UTF8.GetBytes(json), null, DataProtectionScope.CurrentUser));
            return s;
        }

        private static string Random(string alphabet, int length)
        {
            var bytes = new byte[length];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            // 256 % długość alfabetu ≠ 0 daje minimalną nierównomierność – bez znaczenia dla hasła tej długości
            return new string(bytes.Select(b => alphabet[b % alphabet.Length]).ToArray());
        }

        private static void Netsh(string args)
        {
            try
            {
                using (var p = Process.Start(new ProcessStartInfo("netsh.exe", args) { UseShellExecute = false, CreateNoWindow = true }))
                    p.WaitForExit(15000);
            }
            catch { }
        }

        // ---------- WinAPI ----------

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion u; // wyrównanie unii (4 lub 8 bajtów) liczy sam .NET
            public KEYBDINPUT ki { set => u.ki = value; }
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public MOUSEINPUT mi; // największy członek – rozmiar struktury jak w WinAPI
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

        [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    }
}
