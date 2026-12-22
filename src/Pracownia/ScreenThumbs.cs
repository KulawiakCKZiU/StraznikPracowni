using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace StraznikPracowni
{
    /// <summary>
    /// Konsola: stałe połączenie z jednym stanowiskiem, którym przychodzą obrazki ekranu do kafelka (JPEG ~480×270).
    /// Agent wysyła obrazek tylko wtedy, gdy ekran się zmienił, najwyżej raz na <see cref="IntervalMs"/>.
    /// Po zerwaniu połączenia wątek kończy się (<see cref="Running"/> = false) – ponowne połączenie zleca strona Pracowni.
    /// </summary>
    internal sealed class ScreenThumbs
    {
        public const int IntervalMs = 1000;
        /// <summary>Pierwsza wersja agenta, która umie wysyłać obrazki stałym połączeniem.</summary>
        public static readonly Version MinAgent = new Version(2, 14, 2);

        private readonly Station _station;
        private readonly Action<byte[]> _onJpeg;
        private volatile Stream _ssl;
        private volatile bool _stopped;

        public volatile bool Running;
        /// <summary>Ostatni błąd połączenia (null = działało).</summary>
        public volatile string Error;

        private ScreenThumbs(Station station, Action<byte[]> onJpeg)
        {
            _station = station;
            _onJpeg = onJpeg;
        }

        public static bool Supported(Station st) =>
            Version.TryParse(st.Version ?? "", out var v) && v >= MinAgent;

        public static ScreenThumbs Start(Station station, Action<byte[]> onJpeg, X509Certificate2 cert, int port = LabProtocol.TcpPort)
        {
            var t = new ScreenThumbs(station, onJpeg) { Running = true };
            new Thread(() => t.Run(cert, port)) { IsBackground = true, Name = "Obrazki ekranu: " + station.Name }.Start();
            return t;
        }

        public void Stop()
        {
            _stopped = true;
            try { _ssl?.Dispose(); } catch { }
        }

        private void Run(X509Certificate2 cert, int port)
        {
            try
            {
                var ip = _station.Ip ?? LabClient.Resolve(_station.Name);
                if (ip == null) { Error = "nie znam adresu"; return; }
                var request = new System.Collections.Generic.Dictionary<string, object>
                {
                    ["op"] = ScreenProtocol.Op, ["mode"] = "snaps", ["interval"] = IntervalMs,
                };
                var ssl = LabClient.OpenStream(ip, _station.Name, _station.Pin, request, cert, out string error, port);
                if (ssl == null) { Error = error ?? "brak połączenia"; return; }
                _ssl = ssl;
                if (_stopped) { ssl.Dispose(); return; }

                // PING co 5 s – agent rozłącza po 15 s ciszy (przy nieruchomym ekranie obrazki nie przychodzą).
                var pingPacket = ScreenProtocol.Build(ScreenProtocol.Ping, new byte[8]);
                var ping = new Timer(_ =>
                {
                    try { lock (ssl) ssl.Write(pingPacket, 0, pingPacket.Length); }
                    catch { try { ssl.Dispose(); } catch { } }
                }, null, 5000, 5000);
                try
                {
                    for (;;)
                    {
                        var body = ScreenProtocol.ReadPacket(ssl, out byte type);
                        if (body == null || _stopped) break;
                        if (type == ScreenProtocol.Jpeg && body.Length > 1)
                        {
                            var jpeg = new byte[body.Length - 1];
                            Buffer.BlockCopy(body, 1, jpeg, 0, jpeg.Length);
                            Error = null;
                            _onJpeg(jpeg);
                        }
                    }
                }
                finally { ping.Dispose(); }
            }
            catch (Exception ex) { if (!_stopped) Error = ex.Message; }
            finally
            {
                try { _ssl?.Dispose(); } catch { }
                Running = false;
            }
        }
    }
}
