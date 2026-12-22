using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace StraznikPracowni
{
    /// <summary>
    /// Konsola: okno podglądu na żywo jednego komputera (wersja testowa).
    /// Okno to natywny StraznikScreen.exe w trybie „view” – dekoduje i rysuje kartą graficzną; tu tylko
    /// przekazujemy pakiety z połączenia TLS do jego wejścia, mierzymy czas odpowiedzi (PING) i przekazujemy prośby o klatkę kluczową.
    /// </summary>
    internal static class ScreenViewer
    {
        internal static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StraznikPracowni", "Podglad");

        /// <summary>Otwiera podgląd. null = działa; inaczej opis błędu.</summary>
        public static Task<string> OpenAsync(Station st, IPAddress ip, bool hardwareEncoder, bool control,
                                              int port = LabProtocol.TcpPort, System.Security.Cryptography.X509Certificates.X509Certificate2 cert = null) => Task.Run(() =>
        {
            string exe;
            try { exe = ScreenProtocol.Extract(Folder); }
            catch (Exception ex) { return "Nie udało się przygotować okna podglądu: " + ex.Message; }

            var request = new Dictionary<string, object> { ["op"] = ScreenProtocol.Op, ["encoder"] = hardwareEncoder ? "hw" : "sw" };
            var ssl = LabClient.OpenStream(ip, st.Name, st.Pin, request, cert ?? LabKeys.ConsoleCertificate(), out string error, port);
            if (ssl == null) return error;

            Process view;
            try
            {
                var psi = new ProcessStartInfo(exe, "view \"" + st.Name.Replace("\"", "") + "\"" + (control ? " control" : ""))
                {
                    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                };
                view = Process.Start(psi);
            }
            catch (Exception ex) { ssl.Dispose(); return "Nie udało się otworzyć okna podglądu: " + ex.Message; }

            var toView = view.StandardInput.BaseStream;
            var fromView = view.StandardOutput.BaseStream;
            var writeLock = new object();
            var clock = Stopwatch.StartNew();
            int closed = 0;
            void Close()
            {
                if (Interlocked.Exchange(ref closed, 1) == 1) return;
                try { ssl.Dispose(); } catch { }
                try { toView.Dispose(); } catch { } // okno pokaże „połączenie zakończone”
            }
            void Send(byte type, byte[] data)
            {
                var p = ScreenProtocol.Build(type, data);
                lock (writeLock) ssl.Write(p, 0, p.Length);
            }

            // Agent -> okno (PONG zamieniamy na statystykę czasu odpowiedzi).
            new Thread(() =>
            {
                try
                {
                    for (;;)
                    {
                        var body = ScreenProtocol.ReadPacket(ssl, out byte type);
                        if (body == null) break;
                        if (type == ScreenProtocol.Pong)
                        {
                            if (body.Length < 9) continue;
                            double rtt = clock.Elapsed.TotalMilliseconds - BitConverter.ToDouble(body, 1);
                            var stat = new byte[9];
                            stat[0] = ScreenProtocol.Stat;
                            Buffer.BlockCopy(BitConverter.GetBytes(rtt), 0, stat, 1, 8);
                            body = stat;
                        }
                        ScreenProtocol.WriteBody(toView, body);
                        toView.Flush();
                    }
                }
                catch { }
                Close();
            }) { IsBackground = true, Name = "Podgląd: odbiór" }.Start();

            // Okno -> agent: prośby o klatkę kluczową i mysz/klawiatura (sterowanie); koniec wyjścia = okno zamknięte.
            new Thread(() =>
            {
                try
                {
                    for (;;)
                    {
                        var body = ScreenProtocol.ReadPacket(fromView, out byte type);
                        if (body == null) break;
                        if (type == ScreenProtocol.KeyFrame || type == ScreenProtocol.Input)
                            lock (writeLock) ScreenProtocol.WriteBody(ssl, body);
                    }
                }
                catch { }
                Close();
            }) { IsBackground = true, Name = "Podgląd: okno" }.Start();

            // Co sekundę PING – pomiar sieci i podtrzymanie połączenia.
            new Thread(() =>
            {
                try
                {
                    while (Volatile.Read(ref closed) == 0 && !view.HasExited)
                    {
                        Send(ScreenProtocol.Ping, BitConverter.GetBytes(clock.Elapsed.TotalMilliseconds));
                        Thread.Sleep(1000);
                    }
                }
                catch { }
                Close();
            }) { IsBackground = true, Name = "Podgląd: ping" }.Start();
            return null;
        });
    }
}
