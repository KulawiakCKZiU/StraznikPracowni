using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;

namespace StraznikPracowni
{
    internal enum StationState { Unknown, Online, Offline, KeyChanged, Denied, Error }

    /// <summary>Wynik pojedynczego polecenia wysłanego do agenta.</summary>
    internal sealed class AgentReply
    {
        public StationState State;
        public bool Ok;
        public string Error;
        public Dictionary<string, object> Data;
        public List<string> Warnings = new List<string>();
        public string Pin; // odcisk klucza agenta widziany w tym połączeniu
    }

    internal sealed class HandshakeOkException : Exception { }

    /// <summary>Konsola nauczyciela: wyszukiwanie agentów w sieci i wysyłanie poleceń.</summary>
    internal static class LabClient
    {
        private const int ConnectTimeoutMs = 2000;

        /// <summary>Rozgłasza zapytanie w sieci lokalnej i zbiera odpowiedzi agentów (nazwa komputera → adres).</summary>
        public static Dictionary<string, IPAddress> Discover(int waitMs = 1500, int port = LabProtocol.DiscoveryPort)
        {
            var found = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);
            byte[] ask = Encoding.UTF8.GetBytes(LabProtocol.DiscoverMagic);

            using (var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
            {
                udp.EnableBroadcast = true;
                foreach (var target in BroadcastAddresses())
                    try { udp.Send(ask, ask.Length, new IPEndPoint(target, port)); } catch { /* karta bez sieci */ }

                var until = DateTime.UtcNow.AddMilliseconds(waitMs);
                while (true)
                {
                    int left = (int)(until - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0) break;
                    udp.Client.ReceiveTimeout = left;
                    try
                    {
                        var from = new IPEndPoint(IPAddress.Any, 0);
                        string text = Encoding.UTF8.GetString(udp.Receive(ref from));
                        int nl = text.IndexOf('\n');
                        if (nl < 0 || text.Substring(0, nl) != LabProtocol.DiscoverReply) continue;
                        string name = LabProtocol.FromJson(text.Substring(nl + 1)).Str("name");
                        if (!string.IsNullOrWhiteSpace(name)) found[name] = from.Address;
                    }
                    catch (SocketException) { break; } // koniec czasu
                    catch { /* uszkodzona odpowiedź – pomijamy */ }
                }
            }
            return found;
        }

        /// <summary>255.255.255.255 + adres rozgłoszeniowy każdej aktywnej karty (np. 192.168.10.255).</summary>
        internal static IEnumerable<IPAddress> BroadcastAddresses()
        {
            yield return IPAddress.Broadcast;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                    byte[] ip = ua.Address.GetAddressBytes(), mask = ua.IPv4Mask.GetAddressBytes();
                    if (mask.All(b => b == 0)) continue;
                    yield return new IPAddress(ip.Select((b, i) => (byte)(b | ~mask[i])).ToArray());
                }
            }
        }

        /// <summary>
        /// Wysyła jedno polecenie. <paramref name="expectedPin"/> = zapamiętany odcisk klucza agenta
        /// (null = pierwsze połączenie, zapamiętujemy to, co agent pokaże).
        /// </summary>
        public static AgentReply Send(IPAddress address, string machineName, string expectedPin, Dictionary<string, object> request,
                                      X509Certificate2 consoleCert, int port = LabProtocol.TcpPort, int timeoutMs = 30000)
        {
            var reply = new AgentReply();
            try
            {
                using (var tcp = new TcpClient(AddressFamily.InterNetwork))
                {
                    var connect = tcp.ConnectAsync(address, port);
                    if (!connect.Wait(ConnectTimeoutMs) || !tcp.Connected)
                    {
                        reply.State = StationState.Offline;
                        reply.Error = "Komputer nie odpowiada (wyłączony albo agent nie działa).";
                        return reply;
                    }
                    tcp.ReceiveTimeout = tcp.SendTimeout = timeoutMs;

                    bool pinMismatch = false;
                    RemoteCertificateValidationCallback validate = (s, cert, chain, errors) =>
                    {
                        if (cert == null) return false;
                        reply.Pin = LabKeys.Fingerprint(cert);
                        pinMismatch = expectedPin != null && !expectedPin.Equals(reply.Pin, StringComparison.OrdinalIgnoreCase);
                        return !pinMismatch;
                    };
                    LocalCertificateSelectionCallback select = (s, host, local, remote, issuers) => consoleCert;

                    using (var ssl = new SslStream(tcp.GetStream(), false, validate, select))
                    {
                        try
                        {
                            ssl.AuthenticateAsClient(machineName, new X509CertificateCollection { consoleCert },
                                SslProtocols.Tls12, checkCertificateRevocation: false);
                        }
                        catch (AuthenticationException) when (pinMismatch)
                        {
                            reply.State = StationState.KeyChanged;
                            reply.Error = "Agent pokazał inny klucz niż zapamiętany (np. po ponownej instalacji Windows). " +
                                          "Jeśli to ten sam komputer, użyj „Zaufaj ponownie”.";
                            return reply;
                        }

                        try { LabProtocol.Write(ssl, request); }
                        catch (IOException) { throw new HandshakeOkException(); }
                        Dictionary<string, object> response;
                        try { response = LabProtocol.Read(ssl); }
                        catch (IOException) { throw new HandshakeOkException(); }
                        if (response == null) throw new HandshakeOkException();

                        if (response.Bool("denied"))
                            throw new AuthenticationException(response.Str("error"));

                        reply.State = StationState.Online;
                        reply.Ok = response.Bool("ok");
                        reply.Error = response.Str("error");
                        reply.Data = response.Dict("data");
                        reply.Warnings = response.List("warnings");
                        return reply;
                    }
                }
            }
            catch (HandshakeOkException)
            {
                reply.State = StationState.Error;
                reply.Error = "Połączenie zostało przerwane w trakcie wykonywania polecenia.";
                return reply;
            }
            catch (Exception ex) when (ex is IOException || ex is AuthenticationException)
            {
                // Agent zamknął połączenie w trakcie uzgadniania – nie zna klucza tej konsoli.
                reply.State = StationState.Denied;
                reply.Error = "Agent odrzucił połączenie – został zainstalowany z kluczem innego komputera nauczyciela. " +
                              "Zainstaluj go ponownie z instalatora przygotowanego na tym komputerze.";
                return reply;
            }
            catch (Exception ex)
            {
                reply.State = StationState.Error;
                reply.Error = ex.Message;
                return reply;
            }
        }

        /// <summary>
        /// Otwiera połączenie, które po pierwszej odpowiedzi agenta zostaje otwarte (np. podgląd ekranu).
        /// Zwraca strumień TLS albo null (wtedy <paramref name="error"/> mówi dlaczego). Zamknięcie strumienia kończy połączenie.
        /// </summary>
        public static Stream OpenStream(IPAddress address, string machineName, string expectedPin, Dictionary<string, object> request,
                                        X509Certificate2 consoleCert, out string error, int port = LabProtocol.TcpPort,
                                        int sendBuffer = 0)
        {
            error = null;
            var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            if (sendBuffer > 0) tcp.SendBufferSize = sendBuffer; // mały bufor = zator widać od razu w kolejce nadawcy
            try
            {
                var connect = tcp.ConnectAsync(address, port);
                if (!connect.Wait(ConnectTimeoutMs) || !tcp.Connected) { error = "Komputer nie odpowiada."; tcp.Close(); return null; }
                tcp.ReceiveTimeout = 15000;
                tcp.SendTimeout = 15000;
                var ssl = new SslStream(tcp.GetStream(), false,
                    (s, cert, chain, errors) => cert != null && (expectedPin == null || expectedPin.Equals(LabKeys.Fingerprint(cert), StringComparison.OrdinalIgnoreCase)),
                    (s, host, local, remote, issuers) => consoleCert);
                ssl.AuthenticateAsClient(machineName, new X509CertificateCollection { consoleCert }, SslProtocols.Tls12, checkCertificateRevocation: false);
                LabProtocol.Write(ssl, request);
                var response = LabProtocol.Read(ssl);
                if (response == null || !response.Bool("ok"))
                {
                    error = response?.Str("error") ?? "Agent zamknął połączenie (możliwe, że ma starszą wersję – zaktualizuj agenta).";
                    ssl.Dispose(); tcp.Close();
                    return null;
                }
                return ssl;
            }
            catch (Exception ex)
            {
                error = ex is AuthenticationException ? "Agent nie przyjął połączenia (klucz konsoli lub agenta się nie zgadza)." : ex.Message;
                tcp.Close();
                return null;
            }
        }

        public static Task<AgentReply> SendAsync(IPAddress address, string machineName, string expectedPin,
                                                 Dictionary<string, object> request, X509Certificate2 consoleCert, int timeoutMs = 30000) =>
            Task.Run(() => Send(address, machineName, expectedPin, request, consoleCert, timeoutMs: timeoutMs));

        /// <summary>Adres komputera po nazwie (gdy agent nie odpowiedział na rozgłoszenie, np. inna podsieć).</summary>
        public static IPAddress Resolve(string machineName)
        {
            try
            {
                return Dns.GetHostAddresses(machineName).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            }
            catch { return null; }
        }
    }
}
