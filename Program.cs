using System;
using System.Linq;
using System.ServiceProcess;

namespace StraznikPracowni
{
    /// <summary>
    /// Punkt startowy. Jeden plik .exe działa w kilku trybach:
    ///   bez parametrów – okno programu (na komputerze nauczyciela także konsola pracowni),
    ///   /install       – instaluje agenta na komputerze ucznia (App.OnStartup),
    ///   /uninstall     – usuwa agenta (App.OnStartup),
    ///   /service       – agent uruchomiony przez Windows jako usługa (bez okna),
    ///   /apply-update  – podmiana programu agenta na nowszą wersję przysłaną przez konsolę,
    ///   /logon-input   – pomocnik zdalnego logowania na ekranie logowania (uruchamia go agent).
    /// </summary>
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Any(a => a.Equals("/service", StringComparison.OrdinalIgnoreCase)))
            {
                ServiceBase.Run(new AgentService());
                return 0;
            }

            // Aktualizacja agenta (uruchamia ją agent, konto systemowe, bez okna).
            if (args.Any(a => a.Equals("/apply-update", StringComparison.OrdinalIgnoreCase)))
            {
                AgentInstaller.ApplyUpdate();
                return 0;
            }

            // Pomocnik zdalnego logowania (uruchamia go agent na ekranie logowania, konto systemowe).
            if (args.Any(a => a.Equals("/logon-input", StringComparison.OrdinalIgnoreCase)))
                return LogonInput.Run(args.FirstOrDefault(a => a.StartsWith("/target=", StringComparison.OrdinalIgnoreCase))?.Substring(8)); // /target= tylko w testach

            var app = new App();
            app.InitializeComponent();
            return app.Run();
        }
    }
}
