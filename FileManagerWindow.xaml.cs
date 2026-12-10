using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace StraznikPracowni
{
    /// <summary>Dwupanelowy menedżer plików: komputer nauczyciela ↔ komputer ucznia (przez agenta).</summary>
    public partial class FileManagerWindow : Window
    {
        private readonly IFileSource _local, _remote;
        private CancellationTokenSource _cancel;

        internal FileManagerWindow(Station station) : this(new LocalFileSource(), new RemoteFileSource(station), station.Name) { }

        internal FileManagerWindow(IFileSource local, IFileSource remote, string remoteName)
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            _local = local;
            _remote = remote;
            Title = "Pliki – " + remoteName;
            HeaderText.Text = "Pliki – " + remoteName;

            LocalPane.StateChanged += (s, e) => UpdateButtons();
            RemotePane.StateChanged += (s, e) => UpdateButtons();
            Loaded += async (s, e) =>
            {
                UpdateButtons();
                await Task.WhenAll(LocalPane.InitAsync(_local, remote: false), RemotePane.InitAsync(_remote, remote: true));
                if (RemoteStartPath != null) await RemotePane.NavigateAsync(RemoteStartPath);
                UpdateButtons();
            };
        }

        /// <summary>Folder komputera ucznia otwierany na start (np. folder programu z okna „Programy”).</summary>
        internal string RemoteStartPath { get; set; }

        private bool Busy => _cancel != null;

        private void UpdateButtons()
        {
            ToRemoteButton.IsEnabled = !Busy && LocalPane.Selected.Count > 0 && RemotePane.CurrentPath != null;
            ToLocalButton.IsEnabled = !Busy && RemotePane.Selected.Count > 0 && LocalPane.CurrentPath != null;
            LocalPane.IsEnabled = RemotePane.IsEnabled = !Busy;
        }

        private async void ToRemote_Click(object sender, RoutedEventArgs e) => await CopyAsync(LocalPane, RemotePane);
        private async void ToLocal_Click(object sender, RoutedEventArgs e) => await CopyAsync(RemotePane, LocalPane);

        private async Task CopyAsync(FilePane from, FilePane to)
        {
            var items = from.Selected;
            string target = to.CurrentPath;
            if (items.Count == 0 || target == null || Busy) return;

            // Kopiowanie folderu do samego siebie (ten sam komputer) nie ma sensu – tu oba panele to różne komputery,
            // więc wystarczy sprawdzić konflikty nazw w folderze docelowym.
            var existing = to.CurrentNames;
            var conflicts = items.Where(i => existing.Contains(i.Name)).ToList();
            bool overwrite = false;
            if (conflicts.Count > 0)
            {
                string names = string.Join("\n", conflicts.Take(8).Select(c => "• " + c.Name)) + (conflicts.Count > 8 ? $"\n• … i {conflicts.Count - 8} więcej" : "");
                var answer = MessageDialog.Ask(this, "Te nazwy już istnieją",
                    $"W folderze docelowym są już:\n\n{names}\n\nZastąpić je? Foldery zostaną scalone, a pliki o tych samych nazwach nadpisane.",
                    "Zastąp", "Pomiń istniejące");
                if (answer == null) return;
                overwrite = answer.Value;
                if (!overwrite && conflicts.Count == items.Count) return;
            }

            _cancel = new CancellationTokenSource();
            UpdateButtons();
            bool toStudent = to == RemotePane;
            ProgressTitle.Text = toStudent ? $"Kopiowanie na {_remote.Title}…" : "Kopiowanie na ten komputer…";
            ProgressNumbers.Text = "";
            ProgressFile.Text = "Przygotowanie listy plików…";
            Progress.Value = 0;
            CancelButton.IsEnabled = true;
            ProgressCard.Visibility = Visibility.Visible;

            var progress = new Progress<TransferProgress>(p =>
            {
                Progress.Value = p.BytesTotal > 0 ? (double)p.BytesDone / p.BytesTotal : (p.FilesTotal > 0 ? (double)p.FilesDone / p.FilesTotal : 0);
                ProgressNumbers.Text = $"{p.FilesDone} / {p.FilesTotal}   ·   {FsEntry.FormatSize(p.BytesDone)} z {FsEntry.FormatSize(p.BytesTotal)}";
                if (p.CurrentFile != null) ProgressFile.Text = p.CurrentFile;
            });

            List<string> problems = null;
            string error = null;
            bool cancelled = false;
            try
            {
                problems = await FileTransfer.CopyAsync(from.Source, items, to.Source, target, overwrite, existing, progress, _cancel.Token);
            }
            catch (OperationCanceledException) { cancelled = true; }
            catch (Exception ex) { error = ex.Message; }
            finally
            {
                _cancel.Dispose();
                _cancel = null;
                ProgressCard.Visibility = Visibility.Collapsed;
                UpdateButtons();
            }

            await to.RefreshAsync();

            if (cancelled)
                MessageDialog.Show(this, DialogKind.Info, "Przerwano", "Kopiowanie przerwane. Pliki skopiowane do tej chwili zostały w folderze docelowym.");
            else if (error != null)
                MessageDialog.Error(this, error);
            else if (problems != null && problems.Count > 0)
                MessageDialog.Warning(this, "Część plików nie została skopiowana:\n\n• " + string.Join("\n• ", problems.Take(12))
                    + (problems.Count > 12 ? $"\n• … i {problems.Count - 12} więcej" : ""));
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            _cancel?.Cancel();
            CancelButton.IsEnabled = false;
            ProgressFile.Text = "Przerywanie…";
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (Busy)
            {
                if (!MessageDialog.Confirm(this, "Przerwać kopiowanie?", "Kopiowanie jeszcze trwa. Zamknięcie okna je przerwie.", "Przerwij i zamknij"))
                {
                    e.Cancel = true;
                    return;
                }
                _cancel?.Cancel();
            }
            base.OnClosing(e);
        }
    }
}
