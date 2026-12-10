using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace StraznikPracowni
{
    /// <summary>
    /// Konsola: pokaz ekranu nauczyciela na komputerach uczniów.
    /// Lokalny StraznikScreen.exe „capture” koduje ekran nauczyciela raz, a ten sam strumień H.264 idzie do każdego
    /// stanowiska osobnym połączeniem „screen.show” (zawsze pełny ekran z blokadą myszy i klawiatury ucznia). Każde połączenie ma własną,
    /// krótką kolejkę – gdy stanowisko nie nadąża, zaległe klatki są wyrzucane i czeka ono na najbliższą klatkę kluczową,
    /// więc wolny komputer nie spowalnia pozostałych.
    /// </summary>
    internal sealed class ScreenBroadcast
    {
        private const int MaxQueued = 10;         // ok. 1/6 s przy 60 kl/s
        private const int KeyFrameGapMs = 400;    // prośby o klatkę kluczową najwyżej co tyle

        public static ScreenBroadcast Current { get; private set; }

        private readonly List<Station> _stations;
        private readonly PresentSource _source;
        private readonly int _port;
        private readonly X509Certificate2 _cert;
        private readonly Link[] _links;
        private Process _capture;
        private Stream _toCapture;
        private readonly object _captureLock = new object();
        private volatile bool _closed;
        private volatile bool _keyWanted;
        private long _lastKeyRequest;
        private volatile string _captureError;

        /// <summary>Zmiana stanu połączeń (z dowolnego wątku).</summary>
        public event Action Changed;
        /// <summary>Pokaz się zakończył (zatrzymany albo przechwytywanie przestało działać).</summary>
        public event Action Ended;

        public PresentSource Source => _source;
        public int Total => _links.Length;
        public int Connected => _links.Count(l => l.Connected);
        public string CaptureError => _captureError;

        /// <summary>Opis stanowisk bez połączenia (do podpowiedzi w oknie pokazu).</summary>
        public string Problems =>
            string.Join("\n", _links.Where(l => !l.Connected && l.Status != null).Select(l => $"{l.Station.Name}: {l.Status}"));

        private sealed class Link
        {
            public Station Station;
            public readonly object Sync = new object();       // kolejka
            public readonly object WriteLock = new object();  // zapis do połączenia
            public readonly Queue<byte[]> Queue = new Queue<byte[]>();
            public volatile Stream Ssl;
            public volatile bool Connected;
            public bool WaitKey = true;
            public volatile string Status = "łączenie…";
        }

        private ScreenBroadcast(List<Station> stations, PresentSource source, int port, X509Certificate2 cert)
        {
            _stations = stations;
            _source = source;
            _port = port;
            _cert = cert;
            _links = stations.Select(s => new Link { Station = s }).ToArray();
        }

        /// <summary>Zaczyna pokaz (poprzedni się kończy). null = działa; inaczej opis błędu.</summary>
        public static string Start(IEnumerable<Station> stations, PresentSource source, out ScreenBroadcast broadcast,
                                   int port = LabProtocol.TcpPort, X509Certificate2 cert = null)
        {
            broadcast = null;
            Current?.Stop();
            var list = stations.Take(250).ToList();
            if (list.Count == 0) return "Nie wybrano żadnego komputera.";
            var b = new ScreenBroadcast(list, source, port, cert ?? LabKeys.ConsoleCertificate());
            string error = b.StartCapture();
            if (error != null) return error;
            Current = broadcast = b;
            for (int i = 0; i < b._links.Length; i++)
            {
                var link = b._links[i];
                new Thread(() => b.LinkLoop(link)) { IsBackground = true, Name = "Pokaz ekranu: " + link.Station.Name }.Start();
            }
            new Thread(b.CaptureLoop) { IsBackground = true, Name = "Pokaz ekranu: przechwytywanie" }.Start();
            new Thread(b.TimerLoop) { IsBackground = true, Name = "Pokaz ekranu: zegar" }.Start();
            return null;
        }

        private string StartCapture()
        {
            string exe;
            try { exe = ScreenProtocol.Extract(ScreenViewer.Folder); }
            catch (Exception ex) { return "Nie udało się przygotować przechwytywania ekranu: " + ex.Message; }
            try
            {
                _capture = Process.Start(new ProcessStartInfo(exe, _source.CaptureArgs)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
                });
            }
            catch (Exception ex) { return "Nie udało się uruchomić przechwytywania ekranu: " + ex.Message; }
            _toCapture = _capture.StandardInput.BaseStream;
            return null;
        }

        public void Stop()
        {
            if (_closed) return;
            _closed = true;
            foreach (var l in _links)
            {
                l.Connected = false;
                lock (l.Sync) { l.Queue.Clear(); Monitor.PulseAll(l.Sync); }
                try { l.Ssl?.Dispose(); } catch { } // agent wraca do poprzedniego stanu (np. blokady)
            }
            try { _toCapture?.Dispose(); } catch { }
            try { if (_capture != null && !_capture.WaitForExit(1500)) _capture.Kill(); } catch { }
            if (Current == this) Current = null;
            Ended?.Invoke();
        }

        /// <summary>Przechwytywanie -> wszystkie stanowiska.</summary>
        private void CaptureLoop()
        {
            try
            {
                var from = _capture.StandardOutput.BaseStream;
                for (;;)
                {
                    var body = ScreenProtocol.ReadPacket(from, out byte type);
                    if (body == null || _closed) break;
                    if (type == ScreenProtocol.Info)
                    {
                        string info = System.Text.Encoding.UTF8.GetString(body, 1, body.Length - 1);
                        if (!info.StartsWith("koder:")) { _captureError = info; Changed?.Invoke(); }
                        continue;
                    }
                    if (type != ScreenProtocol.Video || body.Length < 13) continue;
                    bool key = (body[9] & 1) != 0; // FrameHeader: width, height, flags (bit 0 = klatka kluczowa)
                    var packet = new byte[4 + body.Length]; // jeden gotowy pakiet dla wszystkich stanowisk
                    int len = body.Length;
                    packet[0] = (byte)(len >> 24); packet[1] = (byte)(len >> 16); packet[2] = (byte)(len >> 8); packet[3] = (byte)len;
                    Buffer.BlockCopy(body, 0, packet, 4, len);

                    foreach (var l in _links)
                    {
                        if (!l.Connected) continue;
                        lock (l.Sync)
                        {
                            if (l.WaitKey && !key) continue;
                            l.WaitKey = false;
                            if (l.Queue.Count >= MaxQueued)
                            {
                                // Stanowisko nie nadąża – wyrzucamy zaległości i zaczynamy od nowej klatki kluczowej.
                                l.Queue.Clear();
                                l.WaitKey = true;
                                _keyWanted = true;
                                continue;
                            }
                            l.Queue.Enqueue(packet);
                            Monitor.Pulse(l.Sync);
                        }
                    }
                }
            }
            catch { }
            if (!_closed)
            {
                if (_captureError == null) _captureError = "Przechwytywanie ekranu przestało działać.";
                Stop();
            }
        }

        /// <summary>Jedno stanowisko: łączy, wysyła kolejkę, po zerwaniu ponawia.</summary>
        private void LinkLoop(Link link)
        {
            var st = link.Station;
            int delay = 0;
            while (!_closed)
            {
                if (delay > 0) { Thread.Sleep(delay); if (_closed) break; }
                delay = 5000;
                var ip = st.Ip ?? LabClient.Resolve(st.Name);
                if (ip == null) { SetStatus(link, "nie znam adresu"); continue; }

                var request = new Dictionary<string, object> { ["op"] = ScreenProtocol.ShowOp, ["mode"] = "full" };
                var ssl = LabClient.OpenStream(ip, st.Name, st.Pin, request, _cert, out string error, _port, sendBuffer: 128 * 1024);
                if (ssl == null)
                {
                    SetStatus(link, error != null && error.StartsWith("Komputer nie odpowiada") ? "wyłączony" : error ?? "brak połączenia");
                    continue;
                }
                if (_closed) { try { ssl.Dispose(); } catch { } break; }

                link.Ssl = ssl;
                lock (link.Sync) { link.Queue.Clear(); link.WaitKey = true; }
                link.Connected = true;
                link.Status = null;
                _keyWanted = true;
                Changed?.Invoke();

                var reader = new Thread(() => ReadLoop(link, ssl)) { IsBackground = true, Name = "Pokaz ekranu: odbiór " + st.Name };
                reader.Start();
                try
                {
                    for (;;)
                    {
                        byte[] packet;
                        lock (link.Sync)
                        {
                            while (link.Queue.Count == 0 && link.Connected && !_closed) Monitor.Wait(link.Sync, 1000);
                            if (!link.Connected || _closed) break;
                            packet = link.Queue.Dequeue();
                        }
                        lock (link.WriteLock) ssl.Write(packet, 0, packet.Length);
                    }
                }
                catch { }
                link.Connected = false;
                link.Ssl = null;
                try { ssl.Dispose(); } catch { }
                if (_closed) break;
                SetStatus(link, "rozłączono – ponawiam…");
                delay = 2000;
            }
        }

        /// <summary>Stanowisko -> konsola: prośby o klatkę kluczową, odpowiedzi na PING.</summary>
        private void ReadLoop(Link link, Stream ssl)
        {
            try
            {
                for (;;)
                {
                    var body = ScreenProtocol.ReadPacket(ssl, out byte type);
                    if (body == null) break;
                    if (type == ScreenProtocol.KeyFrame) { lock (link.Sync) link.WaitKey = true; _keyWanted = true; }
                }
            }
            catch { }
            link.Connected = false;
            lock (link.Sync) Monitor.PulseAll(link.Sync);
        }

        /// <summary>PING co 5 s i prośby o klatkę kluczową (zbierane, żeby 14 komputerów nie wymusiło 14 klatek naraz).</summary>
        private void TimerLoop()
        {
            var ping = Stopwatch.StartNew();
            while (!_closed)
            {
                Thread.Sleep(50);
                long now = Environment.TickCount;
                if (_keyWanted && now - Interlocked.Read(ref _lastKeyRequest) >= KeyFrameGapMs)
                {
                    _keyWanted = false;
                    Interlocked.Exchange(ref _lastKeyRequest, now);
                    try
                    {
                        lock (_captureLock)
                        {
                            ScreenProtocol.WriteBody(_toCapture, new[] { ScreenProtocol.KeyFrame });
                            _toCapture.Flush();
                        }
                    }
                    catch { }
                }
                if (ping.ElapsedMilliseconds >= 5000)
                {
                    ping.Restart();
                    var p = ScreenProtocol.Build(ScreenProtocol.Ping, new byte[8]);
                    foreach (var l in _links)
                    {
                        var ssl = l.Ssl;
                        if (ssl == null || !l.Connected) continue;
                        // Zapis bez czekania na kolejkę wideo – gdyby się zablokował, wątek stanowiska i tak to zauważy.
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            try { lock (l.WriteLock) ssl.Write(p, 0, p.Length); } catch { try { ssl.Dispose(); } catch { } }
                        });
                    }
                }
            }
        }

        private void SetStatus(Link link, string status)
        {
            link.Status = status;
            Changed?.Invoke();
        }
    }
}
