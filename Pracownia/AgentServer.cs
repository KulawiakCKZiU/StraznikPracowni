using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using System.Text;
using System.Threading;

namespace StraznikPracowni
{
    /// <summary>Agent jako usługa Windows (konto systemowe, start razem z komputerem).</summary>
    internal sealed class AgentService : ServiceBase
    {
        public const string Name = "StraznikPracowniAgent";
        private AgentServer _server;

        public AgentService()
        {
            ServiceName = Name;
            CanStop = true;
            CanShutdown = true;
        }

        protected override void OnStart(string[] args)
        {
            AgentLog.Write("Start agenta, wersja " + BuildInfo.Describe(BuildInfo.Version, BuildInfo.Stamp));
            _server = new AgentServer(LabKeys.AgentCertificate(create: false), LabKeys.TrustedConsoles,
                IPAddress.Any, LabProtocol.TcpPort, LabProtocol.DiscoveryPort);
            _server.Start();
            new Thread(AgentInstaller.CleanupUpdater) { IsBackground = true }.Start();
            PowerCommands.PrepareWakeOnLanLater(); // komputer wyłączony z menu Start też ma się dać włączyć z konsoli
            SessionCommands.CleanupLegacy();       // ustawienia autologowania po wersji 2.7.0
            CollectCommands.CleanupOld();          // resztki przerwanego zbierania prac
            new Thread(CredentialProviderSetup.Ensure) { IsBackground = true }.Start(); // zdalne logowanie bez wpisywania
        }

        protected override void OnStop() => StopServer();
        protected override void OnShutdown() => StopServer();

        private void StopServer()
        {
            _server?.Stop();
            AgentLog.Write("Zatrzymanie agenta");
        }
    }

    /// <summary>
    /// Serwer agenta: polecenia przez TLS (tylko od zaufanej konsoli) + odpowiedzi na wyszukiwanie w sieci (UDP).
    /// Konstruktor przyjmuje wszystko z zewnątrz, żeby dało się go uruchomić także w teście (bez usługi).
    /// </summary>
    internal sealed class AgentServer
    {
        private readonly X509Certificate2 _cert;
        private readonly Func<HashSet<string>> _trusted;
        private readonly TcpListener _tcp;
        private readonly UdpClient _udp;
        private volatile bool _running;

        public AgentServer(X509Certificate2 cert, Func<HashSet<string>> trusted, IPAddress bind, int tcpPort, int discoveryPort)
        {
            _cert = cert;
            _trusted = trusted;
            _tcp = new TcpListener(bind, tcpPort);
            if (discoveryPort > 0)
            {
                _udp = new UdpClient(AddressFamily.InterNetwork);
                _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _udp.Client.Bind(new IPEndPoint(bind, discoveryPort));
            }
        }

        public int Port => ((IPEndPoint)_tcp.LocalEndpoint).Port;

        public void Start()
        {
            _running = true;
            _tcp.Start();
            new Thread(AcceptLoop) { IsBackground = true, Name = "Agent TCP" }.Start();
            if (_udp != null) new Thread(DiscoveryLoop) { IsBackground = true, Name = "Agent UDP" }.Start();
        }

        public void Stop()
        {
            _running = false;
            try { _tcp.Stop(); } catch { }
            try { _udp?.Close(); } catch { }
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient client;
                try { client = _tcp.AcceptTcpClient(); }
                catch { if (!_running) return; Thread.Sleep(200); continue; }
                ThreadPool.QueueUserWorkItem(_ => Handle(client));
            }
        }

        private void DiscoveryLoop()
        {
            byte[] reply = Encoding.UTF8.GetBytes(LabProtocol.DiscoverReply + "\n" + LabProtocol.ToJson(new Dictionary<string, object>
            {
                ["name"] = Environment.MachineName,
                ["port"] = Port,
                ["version"] = LabProtocol.Version,
            }));

            while (_running)
            {
                try
                {
                    var from = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = _udp.Receive(ref from);
                    if (Encoding.UTF8.GetString(data).Trim() == LabProtocol.DiscoverMagic)
                        _udp.Send(reply, reply.Length, from);
                }
                catch { if (!_running) return; Thread.Sleep(200); }
            }
        }

        private void Handle(TcpClient client)
        {
            string remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
            try
            {
                using (client)
                {
                    client.ReceiveTimeout = client.SendTimeout = 60000;
                    using (var ssl = new SslStream(client.GetStream(), false, ValidateConsole))
                    {
                        ssl.AuthenticateAsServer(_cert, clientCertificateRequired: true, SslProtocols.Tls12, checkCertificateRevocation: false);

                        // Klucz konsoli sprawdzamy po uzgodnieniu TLS, żeby odpowiedzieć wprost „brak dostępu”
                        // (konsola pokaże wtedy jasny komunikat). Żadne polecenie nie jest wykonywane przed tym sprawdzeniem.
                        if (ssl.RemoteCertificate == null || !_trusted().Contains(LabKeys.Fingerprint(ssl.RemoteCertificate)))
                        {
                            AgentLog.Write($"Odrzucono połączenie z {remote} (nieznany klucz konsoli)");
                            LabProtocol.Read(ssl); // odbieramy (i ignorujemy) polecenie – inaczej zamknięcie zerwałoby odpowiedź
                            LabProtocol.Write(ssl, new Dictionary<string, object>
                            {
                                ["ok"] = false, ["denied"] = true,
                                ["error"] = "Ten komputer nauczyciela nie ma dostępu do agenta.",
                            });
                            return;
                        }

                        while (_running)
                        {
                            var request = LabProtocol.Read(ssl);
                            if (request == null) break;
                            if (request.Str("op") == ScreenProtocol.Op)
                            {
                                // Od tej chwili połączenie przenosi tylko obraz ekranu (aż konsola je zamknie).
                                ScreenStream.Serve(ssl, client, request, remote);
                                break;
                            }
                            if (request.Str("op") == ScreenProtocol.ShowOp)
                            {
                                // Pokaz ekranu nauczyciela: połączenie przenosi obraz od konsoli do ucznia.
                                ScreenDisplay.Serve(ssl, client, request, remote);
                                break;
                            }
                            LabProtocol.Write(ssl, AgentCommands.Execute(request, remote));
                        }
                    }
                }
            }
            catch (AuthenticationException)
            {
                AgentLog.Write($"Odrzucono połączenie z {remote} (nieznany klucz konsoli)");
            }
            catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException)
            {
                // przerwane połączenie – nic do zrobienia
            }
            catch (Exception ex)
            {
                AgentLog.Write($"Błąd połączenia z {remote}: {ex.Message}");
            }
        }

        /// <summary>
        /// Certyfikaty konsol mają własny podpis, więc Windows ich nie uzna – tu wymagamy tylko, żeby konsola
        /// jakiś pokazała (TLS sprawdza, że ma do niego klucz prywatny). Czy to zaufana konsola – zaraz po uzgodnieniu.
        /// </summary>
        private static bool ValidateConsole(object sender, X509Certificate cert, X509Chain chain, SslPolicyErrors errors) =>
            cert != null;
    }

    /// <summary>Krótki dziennik agenta: C:\ProgramData\StraznikPracowni\agent.log (do 1 MB).</summary>
    internal static class AgentLog
    {
        private static readonly object Sync = new object();
        public static readonly string File = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "StraznikPracowni", "agent.log");

        public static void Write(string line)
        {
            try
            {
                lock (Sync)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(File));
                    var info = new FileInfo(File);
                    if (info.Exists && info.Length > 1024 * 1024)
                    {
                        System.IO.File.Delete(File + ".old");
                        System.IO.File.Move(File, File + ".old");
                    }
                    System.IO.File.AppendAllText(File, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}", Encoding.UTF8);
                }
            }
            catch { /* dziennik nie może zatrzymać agenta */ }
        }
    }
}
