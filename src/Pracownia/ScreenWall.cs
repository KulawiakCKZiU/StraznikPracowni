using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace StraznikPracowni
{
    /// <summary>
    /// Konsola: okno „Podgląd pracowni” – miniatury wszystkich stanowisk na żywo.
    /// Okno to natywny StraznikScreen.exe w trybie „wall”; do każdego stanowiska otwieramy połączenie
    /// „screen.stream” w trybie miniatury (480×270, do 10 kl/s, ok. 0,4 Mb/s) i przekazujemy obraz z numerem kafelka.
    /// </summary>
    internal sealed class ScreenWall
    {
        private const byte WallVideo = 8, WallText = 9, WallOpen = 10;

        private static ScreenWall _current;

        private readonly List<Station> _stations;
        private readonly Action<Station, bool> _open;      // (stanowisko, sterowanie) – na wątku interfejsu
        private readonly int _port;
        private readonly X509Certificate2 _cert;
        private readonly object _toWallLock = new object();
        private readonly Link[] _links;
        private Process _wall;
        private Stream _toWall;
        private volatile bool _closed;

        private sealed class Link
        {
            public readonly object WriteLock = new object();
            public volatile Stream Ssl;
        }

        private ScreenWall(List<Station> stations, Action<Station, bool> open, int port, X509Certificate2 cert)
        {
            _stations = stations;
            _open = open;
            _port = port;
            _cert = cert;
            _links = stations.Select(_ => new Link()).ToArray();
        }

        /// <summary>Otwiera okno (albo pokazuje już otwarte). null = działa; inaczej opis błędu.</summary>
        public static string Open(IEnumerable<Station> stations, Action<Station, bool> open,
                                  int port = LabProtocol.TcpPort, X509Certificate2 cert = null)
        {
            var cur = _current;
            if (cur != null && !cur._closed && !cur._wall.HasExited)
            {
                SetForegroundWindow(cur._wall.MainWindowHandle);
                return null;
            }
            var list = stations.Take(250).ToList();
            if (list.Count == 0) return "Na liście nie ma żadnego komputera.";
            var wall = new ScreenWall(list, open, port, cert ?? LabKeys.ConsoleCertificate());
            string error = wall.Start();
            if (error == null) _current = wall;
            return error;
        }

        private string Start()
        {
            string exe;
            try { exe = ScreenProtocol.Extract(ScreenViewer.Folder); }
            catch (Exception ex) { return "Nie udało się przygotować okna podglądu: " + ex.Message; }
            try
            {
                _wall = Process.Start(new ProcessStartInfo(exe, "wall \"Podgląd pracowni\"")
                {
                    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                });
            }
            catch (Exception ex) { return "Nie udało się otworzyć okna podglądu: " + ex.Message; }
            _toWall = _wall.StandardInput.BaseStream;

            for (int i = 0; i < _stations.Count; i++)
            {
                SendText(i, 0, _stations[i].Name);
                int idx = i;
                new Thread(() => StationLoop(idx)) { IsBackground = true, Name = "Podgląd pracowni: " + _stations[i].Name }.Start();
            }
            new Thread(WallOutput) { IsBackground = true, Name = "Podgląd pracowni: okno" }.Start();
            new Thread(PingLoop) { IsBackground = true, Name = "Podgląd pracowni: ping" }.Start();
            return null;
        }

        /// <summary>Jedno stanowisko: łączy, przekazuje obraz, po zerwaniu ponawia.</summary>
        private void StationLoop(int idx)
        {
            var st = _stations[idx];
            var link = _links[idx];
            int delay = 0;
            while (!_closed)
            {
                if (delay > 0) { Thread.Sleep(delay); if (_closed) break; }
                delay = 5000;
                var ip = st.Ip ?? LabClient.Resolve(st.Name);
                if (ip == null) { SendText(idx, 1, "nie znam adresu"); continue; }

                var request = new Dictionary<string, object> { ["op"] = ScreenProtocol.Op, ["mode"] = "thumb" };
                var ssl = LabClient.OpenStream(ip, st.Name, st.Pin, request, _cert, out string error, _port);
                if (ssl == null)
                {
                    SendText(idx, 1, error != null && error.StartsWith("Komputer nie odpowiada") ? "wyłączony" : Short(error));
                    continue;
                }
                SendText(idx, 1, "");
                link.Ssl = ssl;
                try
                {
                    for (;;)
                    {
                        var body = ScreenProtocol.ReadPacket(ssl, out byte type);
                        if (body == null || _closed) break;
                        if (type == ScreenProtocol.Info)
                        {
                            // Kłopot u ucznia (np. przechwytywanie, koder) – pokazujemy na kafelku; „koder: …” to tylko informacja.
                            string info = Encoding.UTF8.GetString(body, 1, body.Length - 1);
                            if (!info.StartsWith("koder:")) SendText(idx, 1, Short(info));
                            continue;
                        }
                        if (type != ScreenProtocol.Video) continue;
                        // [typ][nagłówek + H.264] -> [WallVideo][numer][nagłówek + H.264]
                        var wrapped = new byte[body.Length + 1];
                        wrapped[0] = WallVideo;
                        wrapped[1] = (byte)idx;
                        Buffer.BlockCopy(body, 1, wrapped, 2, body.Length - 1);
                        ToWall(wrapped);
                    }
                }
                catch { }
                link.Ssl = null;
                try { ssl.Dispose(); } catch { }
                if (_closed) break;
                SendText(idx, 1, "rozłączono – ponawiam…");
                delay = 2000;
            }
        }

        /// <summary>Okno -> konsola: prośby o klatkę kluczową, otwarcie pełnego podglądu.</summary>
        private void WallOutput()
        {
            try
            {
                var from = _wall.StandardOutput.BaseStream;
                for (;;)
                {
                    var body = ScreenProtocol.ReadPacket(from, out byte type);
                    if (body == null) break;
                    if (body.Length < 2 || body[1] >= _links.Length) continue;
                    int idx = body[1];
                    if (type == ScreenProtocol.KeyFrame) Send(_links[idx], ScreenProtocol.KeyFrame, null);
                    else if (type == WallOpen && body.Length >= 3) _open(_stations[idx], body[2] == 1);
                }
            }
            catch { }
            Close();
        }

        /// <summary>Co 5 s PING do każdego połączenia – agent bez ruchu po 15 s zamyka połączenie.</summary>
        private void PingLoop()
        {
            while (!_closed)
            {
                Thread.Sleep(5000);
                foreach (var l in _links) Send(l, ScreenProtocol.Ping, new byte[8]);
                if (_wall.HasExited) Close();
            }
        }

        private static void Send(Link link, byte type, byte[] data)
        {
            var ssl = link.Ssl;
            if (ssl == null) return;
            try
            {
                var p = ScreenProtocol.Build(type, data);
                lock (link.WriteLock) ssl.Write(p, 0, p.Length);
            }
            catch { try { ssl.Dispose(); } catch { } } // wątek stanowiska zauważy zerwanie i połączy ponownie
        }

        private void SendText(int idx, byte field, string text)
        {
            var t = Encoding.UTF8.GetBytes(text ?? "");
            var body = new byte[3 + t.Length];
            body[0] = WallText; body[1] = (byte)idx; body[2] = field;
            Buffer.BlockCopy(t, 0, body, 3, t.Length);
            ToWall(body);
        }

        private void ToWall(byte[] body)
        {
            try
            {
                lock (_toWallLock)
                {
                    ScreenProtocol.WriteBody(_toWall, body);
                    _toWall.Flush();
                }
            }
            catch { Close(); }
        }

        private void Close()
        {
            if (_closed) return;
            _closed = true;
            foreach (var l in _links) { try { l.Ssl?.Dispose(); } catch { } }
            try { _toWall.Dispose(); } catch { }
        }

        private static string Short(string error)
        {
            if (string.IsNullOrEmpty(error)) return "brak połączenia";
            int dot = error.IndexOf(". ", StringComparison.Ordinal);
            return dot > 0 && dot < 70 ? error.Substring(0, dot) : (error.Length > 70 ? error.Substring(0, 70) + "…" : error);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
    }
}
