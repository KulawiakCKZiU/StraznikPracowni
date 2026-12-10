using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace StraznikPracowni
{
    /// <summary>
    /// Agent: to, co uczeń widzi „od nauczyciela” – blokada ekranu (czarny ekran z komunikatem, mysz i klawiatura
    /// zablokowane) oraz pokaz ekranu nauczyciela (na pełnym ekranie z blokadą albo w zwykłym oknie).
    /// Wyświetla to jeden pomocnik StraznikScreen.exe „display” (konto systemowe, sesja przy monitorze);
    /// strażnik co 2 s uruchamia go ponownie, gdy zniknie (np. ktoś się wylogował i zalogował).
    /// Blokada trwa do odblokowania albo do ponownego uruchomienia komputera.
    /// </summary>
    internal static class ScreenDisplay
    {
        public const string DefaultMessage = "Ekran został zablokowany przez nauczyciela.";

        private static readonly object Sync = new object();
        private static ScreenStream.Helper _helper;
        private static bool _locked;
        private static string _message = DefaultMessage;
        private static Show _show;
        private static Thread _watch;

        private sealed class Show
        {
            public Stream Ssl;
            public TcpClient Client;
            public bool Full;
            public readonly object WriteLock = new object();
        }

        public static bool IsLocked { get { lock (Sync) return _locked; } }

        public static void Lock(string message)
        {
            lock (Sync)
            {
                _locked = true;
                _message = string.IsNullOrWhiteSpace(message) ? DefaultMessage : message.Trim();
                try { Apply(); }
                catch (Exception ex) { AgentLog.Write("Blokada ekranu: " + ex.Message + " (ponowię za chwilę)"); }
            }
            EnsureWatch();
        }

        public static void Unlock()
        {
            lock (Sync)
            {
                _locked = false;
                Apply();
            }
        }

        /// <summary>Połączenie „screen.show”: konsola nadaje obraz swojego ekranu, dopóki go nie zamknie.</summary>
        public static void Serve(Stream ssl, TcpClient client, Dictionary<string, object> request, string remote)
        {
            client.NoDelay = true;
            client.ReceiveTimeout = 20000; // konsola wysyła PING co 5 s
            // Mały bufor odbioru: zaległy obraz nie może czekać w TCP (Windows sam powiększa okno do kilku MB = sekundy obrazu).
            try { client.ReceiveBufferSize = 256 * 1024; } catch { }
            var show = new Show { Ssl = ssl, Client = client, Full = request.Str("mode") != "window" };
            LabProtocol.Write(ssl, new Dictionary<string, object> { ["ok"] = true });

            Show previous;
            lock (Sync)
            {
                previous = _show;
                _show = show;
                try { Apply(); }
                catch (Exception ex) { AgentLog.Write("Ekran nauczyciela: " + ex.Message); }
            }
            if (previous != null) try { previous.Client.Close(); } catch { } // nowy pokaz zastępuje poprzedni
            EnsureWatch();
            AgentLog.Write($"Ekran nauczyciela: początek pokazu ({remote}, {(show.Full ? "pełny ekran" : "okno")})");

            // Sieć -> krótka kolejka -> pomocnik. Odbieramy zawsze na bieżąco; gdy pomocnik nie nadąża,
            // zaległe klatki idą do kosza i czekamy na klatkę kluczową – obraz przeskakuje, ale nie zostaje w tyle.
            const int MaxQueued = 8; // ok. 130 ms przy 60 kl/s
            var queue = new Queue<byte[]>();
            bool waitKey = false, done = false;
            int dropped = 0;
            long lastKeyRequest = 0;
            var writer = new Thread(() =>
            {
                for (;;)
                {
                    byte[] next;
                    lock (queue)
                    {
                        while (queue.Count == 0 && !done) Monitor.Wait(queue);
                        if (queue.Count == 0) return;
                        next = queue.Dequeue();
                    }
                    ScreenStream.Helper h;
                    lock (Sync) h = _helper;
                    if (h != null) Send(h, next);
                }
            }) { IsBackground = true, Name = "Ekran nauczyciela: do pomocnika" };
            writer.Start();

            try
            {
                for (;;)
                {
                    var body = ScreenProtocol.ReadPacket(ssl, out byte type);
                    if (body == null) break;
                    if (type == ScreenProtocol.Ping)
                    {
                        // Odpowiedź podtrzymuje też kierunek agent -> konsola (konsola czeka na dane najwyżej 15 s).
                        var pong = (byte[])body.Clone();
                        pong[0] = ScreenProtocol.Pong;
                        lock (show.WriteLock) ScreenProtocol.WriteBody(ssl, pong);
                        continue;
                    }
                    if (type != ScreenProtocol.Video || body.Length < 13) continue;
                    bool key = (body[9] & 1) != 0; // FrameHeader: width, height, flags (bit 0 = klatka kluczowa)
                    bool askKey = false;
                    lock (queue)
                    {
                        if (waitKey && !key) { dropped++; askKey = true; }
                        else if (queue.Count >= MaxQueued) { dropped += queue.Count + 1; queue.Clear(); waitKey = true; askKey = true; }
                        else { waitKey = false; queue.Enqueue(body); Monitor.Pulse(queue); }
                    }
                    if (askKey && Environment.TickCount - lastKeyRequest > 500)
                    {
                        lastKeyRequest = Environment.TickCount;
                        lock (show.WriteLock) ScreenProtocol.WriteBody(ssl, new[] { ScreenProtocol.KeyFrame });
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is SocketException) { }
            lock (queue) { done = true; queue.Clear(); Monitor.PulseAll(queue); }
            if (dropped > 0) AgentLog.Write($"Ekran nauczyciela: komputer nie nadążał – pominięto {dropped} klatek");

            lock (Sync)
            {
                if (_show == show)
                {
                    _show = null;
                    try { Apply(); } catch { }
                }
            }
            AgentLog.Write($"Ekran nauczyciela: koniec pokazu ({remote})");
        }

        /// <summary>Doprowadza pomocnika do bieżącego stanu (wywoływane pod blokadą Sync).</summary>
        private static void Apply()
        {
            int mode = _show != null ? (_show.Full ? 2 : 3) : _locked ? 1 : 0;
            if (mode == 0)
            {
                if (_helper != null) { var old = _helper; _helper = null; old.Dispose(); } // pomocnik kończy się po zamknięciu wejścia
                return;
            }
            if (_helper == null || _helper.HasExited || _helper.Session != ScreenStream.ConsoleSession())
            {
                if (_helper != null) { try { _helper.Dispose(); } catch { } _helper = null; }
                _helper = ScreenStream.Helper.Start(ScreenStream.HelperExe(), "display");
                var started = _helper;
                new Thread(() => Pump(started)) { IsBackground = true, Name = "Ekran nauczyciela: pomocnik" }.Start();
            }
            byte[] msg = Encoding.UTF8.GetBytes(mode == 1 ? _message : "");
            var body = new byte[3 + msg.Length];
            body[0] = ScreenProtocol.Display;
            body[1] = (byte)mode;
            body[2] = (byte)(mode == 1 || mode == 2 ? 1 : 0); // blokada myszy i klawiatury
            Buffer.BlockCopy(msg, 0, body, 3, msg.Length);
            Send(_helper, body);
        }

        private static void Send(ScreenStream.Helper h, byte[] body)
        {
            try
            {
                lock (h)
                {
                    ScreenProtocol.WriteBody(h.Input, body);
                    h.Input.Flush();
                }
            }
            catch { /* pomocnik się zakończył – strażnik uruchomi go ponownie */ }
        }

        /// <summary>Pomocnik -> konsola: prośby o klatkę kluczową (np. zaraz po uruchomieniu).</summary>
        private static void Pump(ScreenStream.Helper h)
        {
            try
            {
                for (;;)
                {
                    var body = ScreenProtocol.ReadPacket(h.Output, out byte type);
                    if (body == null) break;
                    if (type == ScreenProtocol.Info)
                    {
                        AgentLog.Write("Ekran nauczyciela: " + Encoding.UTF8.GetString(body, 1, body.Length - 1));
                        continue;
                    }
                    if (type != ScreenProtocol.KeyFrame) continue;
                    Show s;
                    lock (Sync) s = _show;
                    if (s == null) continue;
                    try { lock (s.WriteLock) ScreenProtocol.WriteBody(s.Ssl, body); } catch { }
                }
            }
            catch { }
        }

        private static void EnsureWatch()
        {
            lock (Sync)
            {
                if (_watch != null) return;
                _watch = new Thread(() =>
                {
                    for (;;)
                    {
                        Thread.Sleep(2000);
                        lock (Sync)
                        {
                            if (!_locked && _show == null) continue;
                            if (_helper != null && !_helper.HasExited && _helper.Session == ScreenStream.ConsoleSession()) continue;
                            try { Apply(); }
                            catch (Exception ex) { AgentLog.Write("Blokada/ekran nauczyciela: " + ex.Message); }
                        }
                    }
                }) { IsBackground = true, Name = "Ekran nauczyciela: strażnik" };
                _watch.Start();
            }
        }
    }
}
