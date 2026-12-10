using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace StraznikPracowni
{
    /// <summary>
    /// Zakładki konsoli (Konta, Programy, Pobieranie, Czyszczenie) uruchomione dla komputerów uczniów:
    /// lista komputerów i wysyłanie do nich poleceń. null w zakładce = działa na komputerze nauczyciela.
    /// </summary>
    internal sealed class RemoteScope
    {
        public List<Station> Stations { get; }

        public RemoteScope(IEnumerable<Station> stations) => Stations = stations.ToList();

        public bool Single => Stations.Count == 1;

        /// <summary>„STANOWISKO3” albo „14 komputerów”.</summary>
        public string Describe => Single ? Stations[0].Name
            : $"{Stations.Count} {UiHelpers.Plural(Stations.Count, "komputer", "komputery", "komputerów")}";

        /// <summary>„na STANOWISKO3” / „na 14 komputerach”.</summary>
        public string On => Single ? "na " + Stations[0].Name
            : $"na {Stations.Count} {UiHelpers.Plural(Stations.Count, "komputerze", "komputerach", "komputerach")}";

        /// <summary>Wysyła polecenie równolegle do wskazanych komputerów (domyślnie – wszystkich).</summary>
        public async Task<List<(Station Station, AgentReply Reply)>> SendAllAsync(Dictionary<string, object> request,
            IEnumerable<Station> only = null, int timeoutMs = 30000)
        {
            var targets = (only ?? Stations).ToList();
            var replies = await Task.WhenAll(targets.Select(st => StationClient.SendAsync(st, request, timeoutMs)));
            return targets.Zip(replies, (st, r) => (st, r)).ToList();
        }

        public static bool Succeeded(AgentReply r) => r.State == StationState.Online && r.Ok;

        /// <summary>Podsumowanie wyniku: „Gotowe na 12 z 14” + błędy i ostrzeżenia komputerów.</summary>
        public static string Summary(List<(Station Station, AgentReply Reply)> results, string done = "Gotowe")
        {
            int ok = results.Count(r => Succeeded(r.Reply));
            string text = $"{done} na {ok} z {results.Count} {UiHelpers.Plural(results.Count, "komputera", "komputerów", "komputerów")}.";
            var problems = results.Where(r => !Succeeded(r.Reply)).Select(r => $"• {r.Station.Name}: {Error(r.Reply)}")
                .Concat(results.Where(r => Succeeded(r.Reply) && r.Reply.Warnings.Count > 0)
                    .Select(r => $"• {r.Station.Name}: {string.Join("; ", r.Reply.Warnings)}"))
                .ToList();
            if (problems.Count > 0) text += "\n\n" + string.Join("\n", problems);
            return text;
        }

        public static string Error(AgentReply r) =>
            r.Error ?? (r.State == StationState.Offline ? "komputer jest wyłączony" : "nieznany błąd");
    }

    /// <summary>Wysyłanie polecenia do jednego stanowiska (adres z listy albo wyszukany po nazwie).</summary>
    internal static class StationClient
    {
        public static async Task<AgentReply> SendAsync(Station st, Dictionary<string, object> request, int timeoutMs = 30000)
        {
            var ip = st.Ip;
            if (ip == null)
            {
                ip = await Task.Run(() => LabClient.Resolve(st.Name));
                if (ip == null) return new AgentReply { State = StationState.Offline, Error = "Nie znam adresu komputera." };
                st.Address = ip.ToString();
            }
            return await LabClient.SendAsync(ip, st.Name, st.Pin, request, LabKeys.ConsoleCertificate(), timeoutMs: timeoutMs);
        }
    }
}
