using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SendRow = StraznikPracowni.RemoteSendWindow.SendRow;

namespace StraznikPracowni
{
    /// <summary>
    /// „Zbierz prace”: u każdego zalogowanego ucznia otwiera się okno „Oddaj pracę”; wysłane pliki trafiają do
    /// wybranego folderu nauczyciela. Okno nie blokuje programu – nauczyciel może w tym czasie robić coś innego.
    /// </summary>
    public partial class CollectWindow : Window
    {
        private readonly List<Station> _online;
        private readonly Action _save;
        private readonly ObservableCollection<SendRow> _rows = new ObservableCollection<SendRow>();
        private readonly SemaphoreSlim _downloads = new SemaphoreSlim(3);
        private CancellationTokenSource _stop;
        private string _id, _folder;
        private bool _running, _finished;

        internal CollectWindow(List<Station> online, int offline, Action save)
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            _online = online;
            _save = save;
            HeaderCaption.Text = $"Od {online.Count} {UiHelpers.Plural(online.Count, "komputera", "komputerów", "komputerów")}"
                + (offline > 0 ? $"   ·   {offline} {UiHelpers.Plural(offline, "wyłączony pominięty", "wyłączone pominięte", "wyłączonych pominiętych")}" : "");
            RowsList.ItemsSource = _rows;
            FolderBox.Text = DefaultFolder();
            StartButton.Content = $"Poproś o prace ({online.Count})";
        }

        private static string DefaultFolder()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string today = Path.Combine(docs, "Prace uczniów", DateTime.Today.ToString("yyyy-MM-dd"));
            // Ten sam dzień – ten sam folder co ostatnio; inny dzień – nowy folder z datą.
            return !string.IsNullOrEmpty(LabStore.LastCollectFolder) && LabStore.LastCollectFolder.Contains(DateTime.Today.ToString("yyyy-MM-dd"))
                ? LabStore.LastCollectFolder : today;
        }

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog
                   { Description = "Folder, do którego trafią prace uczniów", ShowNewFolderButton = true })
            {
                string current = FolderBox.Text.Trim();
                if (Directory.Exists(current)) dlg.SelectedPath = current;
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) FolderBox.Text = dlg.SelectedPath;
            }
        }

        // ---------- Start / koniec ----------

        private async void Start_Click(object sender, RoutedEventArgs e)
        {
            if (_finished) { Close(); return; }
            if (_running) { Stop(); return; }

            string folder = FolderBox.Text.Trim();
            try
            {
                if (folder.Length < 3 || !Path.IsPathRooted(folder)) throw new IOException("Podaj pełną ścieżkę folderu.");
                Directory.CreateDirectory(folder);
            }
            catch (Exception ex)
            {
                ErrorText.Text = "Nie można użyć tego folderu: " + ex.Message;
                ErrorText.Visibility = Visibility.Visible;
                return;
            }

            _folder = folder;
            LabStore.LastCollectFolder = folder;
            _save?.Invoke();
            _id = Guid.NewGuid().ToString("N");
            _stop = new CancellationTokenSource();
            _running = true;
            string message = MessageBoxInput.Text.Trim();

            SetupPanel.Visibility = Visibility.Collapsed;
            ProgressPanel.Visibility = Visibility.Visible;
            OpenFolderButton.Visibility = Visibility.Visible;
            StartButton.Content = "Zakończ zbieranie";
            CloseButton.Content = "Zamknij";
            foreach (var st in _online) _rows.Add(new SendRow { Name = st.Name, Station = st });
            UpdateSummary();

            await Task.WhenAll(_rows.Select(r => CollectFromAsync(r, message, _stop.Token)));

            _running = false;
            _finished = true;
            StartButton.Content = "Gotowe";
            CloseButton.Visibility = Visibility.Collapsed;
            UpdateSummary();
        }

        /// <summary>Kończy zbieranie: okna u uczniów, którzy jeszcze nic nie wysłali, zostaną zamknięte.</summary>
        private void Stop()
        {
            _stop?.Cancel();
            StartButton.IsEnabled = false;
            StartButton.Content = "Kończenie…";
        }

        // ---------- Jeden komputer ----------

        private Task<AgentReply> Call(Station st, string op) =>
            st.Ip == null
                ? Task.FromResult(new AgentReply { State = StationState.Offline, Error = "Nie znam adresu komputera." })
                : LabClient.SendAsync(st.Ip, st.Name, st.Pin, new Dictionary<string, object> { ["op"] = op, ["id"] = _id }, LabKeys.ConsoleCertificate());

        private async Task CollectFromAsync(SendRow row, string message, CancellationToken stop)
        {
            var st = row.Station;
            row.Set("Otwieram okno u ucznia…", SendRow.Busy);
            var start = await LabClient.SendAsync(st.Ip, st.Name, st.Pin, new Dictionary<string, object>
                { ["op"] = "collect.start", ["id"] = _id, ["message"] = message }, LabKeys.ConsoleCertificate());
            if (start.State != StationState.Online || !start.Ok)
            {
                string err = start.Error ?? "agent nie przyjął polecenia";
                if (err.Contains("zalogowany")) { row.Set("Pominięty – nikt nie jest zalogowany", SendRow.Muted); row.Skipped = true; }
                else { row.Details = err; row.Set("Błąd: " + err, SendRow.Bad); }
                UpdateSummary();
                return;
            }
            string user = start.Data?.Str("user") ?? "uczen";
            row.Set($"Czeka, aż {user} wybierze plik…", SendRow.Busy);
            UpdateSummary();

            int failures = 0;
            while (true)
            {
                try { await Task.Delay(2000, stop); }
                catch (OperationCanceledException)
                {
                    await Call(st, "collect.done");
                    row.Set("Zakończono – uczeń nie wysłał pracy", SendRow.Muted);
                    row.Skipped = true;
                    UpdateSummary();
                    return;
                }

                var r = await Call(st, "collect.status");
                if (r.State != StationState.Online || !r.Ok)
                {
                    if (++failures >= 8) { row.Details = r.Error; row.Set("Utracono połączenie z komputerem", SendRow.Bad); UpdateSummary(); return; }
                    continue;
                }
                failures = 0;
                string state = r.Data?.Str("state");
                if (state == "waiting") continue;
                if (state != "ready")
                {
                    await Call(st, "collect.done");
                    row.Set("Uczeń nie wysłał pracy", SendRow.Warn);
                    row.Skipped = true;
                    UpdateSummary();
                    return;
                }

                await DownloadAsync(row, user, r.Data);
                await Call(st, "collect.done");
                UpdateSummary();
                return;
            }
        }

        private async Task DownloadAsync(SendRow row, string user, Dictionary<string, object> d)
        {
            string name = d.Str("name"), path = d.Str("path");
            long size = d.Long("size");
            string target = Unique(Path.Combine(_folder, Safe($"{row.Station.Name} - {user} - {name}")));
            string partial = target + ".pobieranie";

            await _downloads.WaitAsync(); // najwyżej 3 pobierania naraz
            try
            {
                row.Set($"Pobieranie: {name}", SendRow.Busy);
                var remote = new RemoteFileSource(row.Station);
                // Pobierania nie przerywamy przyciskiem „Zakończ” – uczeń już oddał pracę.
                using (var fs = new FileStream(partial, FileMode.Create, FileAccess.Write))
                {
                    long offset = 0;
                    while (true)
                    {
                        var (data, total) = await remote.ReadAsync(path, offset, FileCommands.MaxChunk);
                        await fs.WriteAsync(data, 0, data.Length);
                        offset += data.Length;
                        row.Progress = total > 0 ? (double)offset / total : 1;
                        if (data.Length == 0 || offset >= total) break;
                    }
                }
                File.Move(partial, target);
                row.Progress = 1;
                row.Details = target;
                row.Set($"Odebrano: {name} ({FsEntry.FormatSize(size)})", SendRow.Ok);
                row.Done = true;
            }
            catch (Exception ex)
            {
                try { File.Delete(partial); } catch { }
                row.Details = ex.Message;
                row.Set("Błąd pobierania: " + ex.Message, SendRow.Bad);
            }
            finally { _downloads.Release(); }
        }

        private static string Safe(string name) =>
            new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());

        private static string Unique(string path)
        {
            if (!File.Exists(path)) return path;
            string dir = Path.GetDirectoryName(path), stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
            for (int i = 2; ; i++)
            {
                string p = Path.Combine(dir, $"{stem} ({i}){ext}");
                if (!File.Exists(p)) return p;
            }
        }

        private void UpdateSummary()
        {
            int done = _rows.Count(r => r.Done), skipped = _rows.Count(r => r.Skipped);
            int errors = _rows.Count(r => r.Brush == SendRow.Bad), waiting = _rows.Count - done - skipped - errors;
            ProgressSummary.Text = $"Odebrane prace: {done} z {_rows.Count}"
                + (waiting > 0 && !_finished ? $"   ·   czekam na: {waiting}" : "")
                + (skipped > 0 ? $"   ·   bez pracy / pominięte: {skipped}" : "")
                + (errors > 0 ? $"   ·   błędy: {errors}" : "");
        }

        private void OpenFolder_Click(object sender, RoutedEventArgs e)
        {
            try { Process.Start("explorer.exe", "\"" + _folder + "\""); } catch { }
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_running)
            {
                if (!MessageDialog.Confirm(this, "Zakończyć zbieranie?",
                        "Okna u uczniów, którzy jeszcze nie wysłali pracy, zostaną zamknięte. Prace już wysłane zostaną pobrane do końca.",
                        "Zakończ i zamknij"))
                { e.Cancel = true; return; }
                _stop?.Cancel();
            }
            base.OnClosing(e);
        }
    }
}
