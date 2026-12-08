using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

namespace StraznikPracowni
{
    /// <summary>
    /// Rozsyłanie plików i folderów z komputera nauczyciela na wszystkie zaznaczone komputery naraz
    /// (np. materiały na lekcję na Pulpit każdego ucznia).
    /// </summary>
    public partial class RemoteSendWindow : Window
    {
        private const int Parallel = 4; // tylu komputerom naraz – żeby nie zapchać sieci

        private readonly List<Station> _online;
        private readonly int _offline;
        private readonly ObservableCollection<FsEntry> _items = new ObservableCollection<FsEntry>();
        private readonly ObservableCollection<SendRow> _rows = new ObservableCollection<SendRow>();
        private CancellationTokenSource _cancel;
        private bool _finished;

        internal RemoteSendWindow(List<Station> online, int offline)
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            _online = online;
            _offline = offline;
            HeaderCaption.Text = $"Na {online.Count} {Pc(online.Count)}"
                + (offline > 0 ? $"   ·   {offline} {UiHelpers.Plural(offline, "wyłączony zostanie pominięty", "wyłączone zostaną pominięte", "wyłączonych zostanie pominiętych")}" : "");
            ItemsList.ItemsSource = _items;
            RowsList.ItemsSource = _rows;
            _items.CollectionChanged += (s, e) => UpdateSetup();
            Dest_Checked(null, null);
            UpdateSetup();
        }

        private static string Pc(int n) => UiHelpers.Plural(n, "komputer", "komputery", "komputerów");

        // ---------- Wybór plików ----------

        private void AddPaths(IEnumerable<string> paths)
        {
            foreach (string p in paths)
            {
                if (_items.Any(i => string.Equals(i.Path, p, StringComparison.OrdinalIgnoreCase))) continue;
                if (Directory.Exists(p))
                {
                    long size = 0;
                    try { size = new DirectoryInfo(p).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); } catch { }
                    _items.Add(new FsEntry { Name = Path.GetFileName(p.TrimEnd('\\')), Path = p, IsDir = true, Size = size });
                }
                else if (File.Exists(p))
                    _items.Add(new FsEntry { Name = Path.GetFileName(p), Path = p, Size = new FileInfo(p).Length });
            }
        }

        private void AddFiles_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Pliki do wysłania na komputery uczniów" };
            if (dlg.ShowDialog(this) == true) AddPaths(dlg.FileNames);
        }

        private void AddFolder_Click(object sender, RoutedEventArgs e)
        {
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog
                   { Description = "Folder do wysłania na komputery uczniów (razem z zawartością)", ShowNewFolderButton = false })
            {
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) AddPaths(new[] { dlg.SelectedPath });
            }
        }

        private void DropZone_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && SetupPanel.IsEnabled ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void DropZone_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) AddPaths(paths);
        }

        private void RemoveItem_Click(object sender, RoutedEventArgs e) =>
            _items.Remove((FsEntry)((FrameworkElement)sender).Tag);

        private void UpdateSetup()
        {
            EmptyHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            long size = _items.Sum(i => i.Size);
            SendButton.Content = _items.Count == 0 ? "Wyślij" : $"Wyślij ({FsEntry.FormatSize(size)})";
            SendButton.IsEnabled = _items.Count > 0 && _online.Count > 0;
        }

        private void Dest_Checked(object sender, RoutedEventArgs e)
        {
            if (DestHint == null) return; // w trakcie InitializeComponent
            CustomPath.Visibility = DestCustom.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            DestHint.Text =
                DestDesktop.IsChecked == true ? "Pulpit ucznia zalogowanego teraz na danym komputerze (komputery bez zalogowanego ucznia zostaną pominięte)."
                : DestDocuments.IsChecked == true ? "Dokumenty ucznia zalogowanego teraz na danym komputerze (komputery bez zalogowanego ucznia zostaną pominięte)."
                : DestPublic.IsChecked == true ? "C:\\Users\\Public\\Desktop – pliki widać na Pulpicie każdego konta. Uczeń może je otworzyć i skopiować, ale nie usunąć."
                : "Ta sama ścieżka na każdym komputerze, np. C:\\Materiały (folder zostanie utworzony).";
        }

        // ---------- Wysyłanie ----------

        private async void Send_Click(object sender, RoutedEventArgs e)
        {
            if (_finished) { Close(); return; }

            string sub = SubfolderBox.Text.Trim();
            if (sub.Length > 0 && (sub.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || sub == "." || sub == ".."))
            { ShowError("Nazwa podfolderu nie może zawierać znaków \\ / : * ? \" < > |"); return; }
            string custom = CustomPath.Text.Trim();
            if (DestCustom.IsChecked == true && (custom.Length < 3 || !Path.IsPathRooted(custom) || custom.IndexOfAny(Path.GetInvalidPathChars()) >= 0))
            { ShowError("Podaj pełną ścieżkę folderu, np. C:\\Materiały."); return; }
            ErrorText.Visibility = Visibility.Collapsed;

            bool overwrite = OverwriteSwitch.IsChecked == true;
            string dest = DestCustom.IsChecked == true ? "custom" : DestPublic.IsChecked == true ? "public"
                : DestDocuments.IsChecked == true ? "documents" : "desktop";
            var items = _items.ToList();
            _cancel = new CancellationTokenSource();
            SetupPanel.IsEnabled = false;
            SetupPanel.Visibility = Visibility.Collapsed;
            ProgressPanel.Visibility = Visibility.Visible;
            SendButton.IsEnabled = false;
            CloseButton.Content = "Przerwij";
            foreach (var st in _online) _rows.Add(new SendRow { Name = st.Name, Station = st });
            UpdateSummary();

            var gate = new SemaphoreSlim(Parallel);
            await Task.WhenAll(_rows.Select(async row =>
            {
                await gate.WaitAsync();
                try { await SendToAsync(row, items, dest, sub, custom, overwrite, _cancel.Token); }
                finally { gate.Release(); UpdateSummary(); }
            }));

            _finished = true;
            _cancel.Dispose();
            _cancel = null;
            CloseButton.Visibility = Visibility.Collapsed;
            SendButton.Content = "Gotowe";
            SendButton.IsEnabled = true;
            UpdateSummary();
        }

        private async Task SendToAsync(SendRow row, List<FsEntry> items, string dest, string sub, string custom, bool overwrite,
            CancellationToken cancel)
        {
            try
            {
                cancel.ThrowIfCancellationRequested();
                row.Set("Łączenie…", SendRow.Busy);
                var remote = new RemoteFileSource(row.Station);

                string folder;
                if (dest == "custom") folder = custom;
                else if (dest == "public") folder = @"C:\Users\Public\Desktop";
                else
                {
                    string prefix = dest == "documents" ? "Dokumenty" : "Pulpit";
                    var place = (await remote.PlacesAsync()).FirstOrDefault(p => p.Current && p.Name.StartsWith(prefix));
                    if (place == null) { row.Set("Pominięty – nikt nie jest zalogowany", SendRow.Muted); row.Skipped = true; return; }
                    folder = place.Path;
                }
                if (sub.Length > 0) folder = Path.Combine(folder, sub);
                await remote.MkdirAsync(folder);

                ISet<string> existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!overwrite)
                    try { existing = new HashSet<string>((await remote.ListAsync(folder)).Entries.Select(x => x.Name), StringComparer.OrdinalIgnoreCase); }
                    catch { }

                row.Set("Wysyłanie…", SendRow.Busy);
                var progress = new Progress<TransferProgress>(p =>
                {
                    row.Progress = p.BytesTotal > 0 ? (double)p.BytesDone / p.BytesTotal : p.FilesTotal > 0 ? (double)p.FilesDone / p.FilesTotal : 0;
                    row.Set($"Wysyłanie… {p.FilesDone}/{p.FilesTotal}   ·   {FsEntry.FormatSize(p.BytesDone)} z {FsEntry.FormatSize(p.BytesTotal)}", SendRow.Busy);
                });
                var problems = await FileTransfer.CopyAsync(new LocalFileSource(), items, remote, folder, overwrite, existing, progress, cancel);

                row.Progress = 1;
                row.Details = folder + (problems.Count > 0 ? "\n\n" + string.Join("\n", problems.Take(15)) : "");
                if (problems.Count == 0) { row.Set("Gotowe – " + folder, SendRow.Ok); row.Done = true; }
                else row.Set($"Częściowo – {problems.Count} {UiHelpers.Plural(problems.Count, "problem", "problemy", "problemów")} (najedź, aby zobaczyć)", SendRow.Warn);
            }
            catch (OperationCanceledException) { row.Set("Przerwano", SendRow.Muted); }
            catch (Exception ex) { row.Details = ex.Message; row.Set("Błąd: " + ex.Message, SendRow.Bad); }
        }

        private void UpdateSummary()
        {
            int done = _rows.Count(r => r.Done), skipped = _rows.Count(r => r.Skipped);
            int failed = _rows.Count(r => r.Brush == SendRow.Bad || r.Brush == SendRow.Warn);
            ProgressSummary.Text = !_finished
                ? $"Wysyłanie na {_rows.Count} {Pc(_rows.Count)}… gotowe: {done}"
                : $"Zakończono. Gotowe: {done} z {_rows.Count}" + (skipped > 0 ? $", pominięte: {skipped}" : "") + (failed > 0 ? $", z błędami: {failed}" : "") + ".";
        }

        private void ShowError(string text)
        {
            ErrorText.Text = text;
            ErrorText.Visibility = Visibility.Visible;
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            if (_cancel != null) { _cancel.Cancel(); CloseButton.IsEnabled = false; return; }
            Close();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_cancel != null)
            {
                if (!MessageDialog.Confirm(this, "Przerwać wysyłanie?", "Wysyłanie jeszcze trwa. Zamknięcie okna je przerwie.", "Przerwij i zamknij"))
                { e.Cancel = true; return; }
                _cancel.Cancel();
            }
            base.OnClosing(e);
        }

        /// <summary>Wiersz postępu dla jednego komputera.</summary>
        internal sealed class SendRow : INotifyPropertyChanged
        {
            public static readonly Brush Busy = Make(0x19, 0xC3, 0xFF), Ok = Make(0x2E, 0xE6, 0xA6), Warn = Make(0xFF, 0xB5, 0x47),
                Bad = Make(0xFF, 0x7A, 0xAE), Muted = Make(0xA2, 0x9E, 0xCB);

            public event PropertyChangedEventHandler PropertyChanged;
            public Station Station;
            public bool Done, Skipped;
            public Brush Brush = Muted;

            public string Name { get; set; }
            public string Status { get; private set; } = "Oczekuje…";
            public Brush StatusBrush => Brush;
            private string _details;
            public string Details { get => _details; set { _details = value; On(nameof(Details)); } }
            private double _progress;
            public double Progress { get => _progress; set { _progress = value; On(nameof(Progress)); } }

            public void Set(string status, Brush brush)
            {
                Status = status;
                Brush = brush;
                On(nameof(Status));
                On(nameof(StatusBrush));
            }

            private void On(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

            private static Brush Make(byte r, byte g, byte b)
            {
                var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
                brush.Freeze();
                return brush;
            }
        }
    }
}
