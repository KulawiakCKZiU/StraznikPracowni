using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace StraznikPracowni
{
    /// <summary>Panel z listą plików jednego komputera (nauczyciela albo ucznia) w oknie „Pliki”.</summary>
    public partial class FilePane : UserControl
    {
        private IFileSource _source;
        private FsListing _listing;
        private bool _loading;

        public FilePane()
        {
            InitializeComponent();
        }

        internal IFileSource Source => _source;
        internal string CurrentPath => _listing?.Path;
        internal List<FsEntry> Selected => List.SelectedItems.Cast<FsEntry>().ToList();
        internal ISet<string> CurrentNames =>
            new HashSet<string>(_listing?.Entries.Select(e => e.Name) ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        /// <summary>Zmiana zaznaczenia albo folderu – okno odświeża przyciski kopiowania.</summary>
        public event EventHandler StateChanged;

        internal async Task InitAsync(IFileSource source, bool remote)
        {
            _source = source;
            TitleText.Text = source.Title;
            if (remote)
            {
                HeaderTile.Background = (Brush)FindResource("PinkGradient");
                HeaderGlyph.Text = "";
            }
            else
            {
                HeaderTile.Background = (Brush)FindResource("CyanGradient");
                HeaderGlyph.Text = "";
            }

            List<FsPlace> places;
            try { places = await source.PlacesAsync(); }
            catch (Exception ex) { ShowOverlay("", ex.Message); return; }

            Places.Children.Clear();
            foreach (var place in places)
            {
                var button = new Button
                {
                    Style = (Style)FindResource("PlaceButton"),
                    Content = place.Name,
                    ToolTip = place.Path,
                };
                button.Click += async (s, e) => await NavigateAsync(place.Path);
                Places.Children.Add(button);
            }

            if (places.Count > 0) await NavigateAsync(places[0].Path);
            else ShowOverlay("", "Brak dostępnych folderów.");
        }

        internal async Task NavigateAsync(string path)
        {
            if (_loading || string.IsNullOrWhiteSpace(path)) return;
            _loading = true;
            ShowOverlay("", "Wczytywanie…");
            try
            {
                var listing = await _source.ListAsync(path);
                _listing = listing;
                List.ItemsSource = listing.Entries;
                PathBox.Text = listing.Path;
                UpButton.IsEnabled = listing.Parent != null;
                Overlay.Visibility = Visibility.Collapsed;
                if (listing.Entries.Count == 0) ShowOverlay("", "Folder jest pusty.", dim: false);
                List.Focus();
            }
            catch (Exception ex)
            {
                // Zostajemy w poprzednim folderze (jeśli był), pokazujemy błąd.
                PathBox.Text = _listing?.Path ?? path;
                ShowOverlay("", ex.Message);
            }
            finally
            {
                _loading = false;
                UpdateStatus();
            }
        }

        internal Task RefreshAsync() => _listing != null ? NavigateAsync(_listing.Path) : Task.CompletedTask;

        private void ShowOverlay(string glyph, string text, bool dim = true)
        {
            OverlayGlyph.Text = glyph;
            OverlayText.Text = text;
            Overlay.Background = dim ? (Brush)new SolidColorBrush(Color.FromArgb(0xB3, 0x20, 0x1D, 0x4A)) : Brushes.Transparent;
            Overlay.IsHitTestVisible = dim;
            Overlay.Visibility = Visibility.Visible;
        }

        private void UpdateStatus()
        {
            int count = _listing?.Entries.Count ?? 0, selected = List.SelectedItems.Count;
            long size = Selected.Where(e => !e.IsDir).Sum(e => e.Size);
            StatusText.Text = _listing == null ? "" :
                $"{count} {UiHelpers.Plural(count, "element", "elementy", "elementów")}" +
                (selected > 0 ? $"   ·   zaznaczone: {selected}" + (size > 0 ? $" ({FsEntry.FormatSize(size)})" : "") : "");
            RenameButton.IsEnabled = selected == 1;
            DeleteButton.IsEnabled = selected > 0;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        // ---------- Obsługa listy ----------

        private async void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if ((e.OriginalSource as DependencyObject) is DependencyObject d && ItemsControl.ContainerFromElement(List, d) is ListBoxItem item
                && item.DataContext is FsEntry entry && entry.IsDir)
                await NavigateAsync(entry.Path);
        }

        private async void List_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && Selected.Count == 1 && Selected[0].IsDir) { e.Handled = true; await NavigateAsync(Selected[0].Path); }
            else if (e.Key == Key.Back) { e.Handled = true; Up_Click(null, null); }
            else if (e.Key == Key.F5) { e.Handled = true; await RefreshAsync(); }
            else if (e.Key == Key.F2 && Selected.Count == 1) { e.Handled = true; Rename_Click(null, null); }
            else if (e.Key == Key.Delete && Selected.Count > 0) { e.Handled = true; Delete_Click(null, null); }
        }

        private void List_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateStatus();

        private async void Up_Click(object sender, RoutedEventArgs e)
        {
            if (_listing?.Parent != null) await NavigateAsync(_listing.Parent);
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

        private async void PathBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await NavigateAsync(PathBox.Text.Trim());
        }

        // ---------- Akcje ----------

        private async void NewFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_listing == null) return;
            string name = InputWindow.Ask(Window.GetWindow(this), "Nowy folder", "Nazwa folderu", "Nowy folder", "Utwórz");
            if (name == null) return;
            await Run(() => _source.MkdirAsync(_source.Combine(_listing.Path, name)));
        }

        private async void Rename_Click(object sender, RoutedEventArgs e)
        {
            if (Selected.Count != 1) return;
            var entry = Selected[0];
            string name = InputWindow.Ask(Window.GetWindow(this), "Zmień nazwę", "Nowa nazwa", entry.Name, "Zmień");
            if (name == null || name == entry.Name) return;
            await Run(() => _source.RenameAsync(entry.Path, name));
        }

        private async void Delete_Click(object sender, RoutedEventArgs e)
        {
            var items = Selected;
            if (items.Count == 0) return;
            string what = items.Count == 1 ? $"„{items[0].Name}”" + (items[0].IsDir ? " (folder z całą zawartością)" : "")
                : $"{items.Count} {UiHelpers.Plural(items.Count, "element", "elementy", "elementów")}";
            if (!MessageDialog.Confirm(Window.GetWindow(this), "Usunąć?",
                    $"Na komputerze {_source.Title} zostanie usunięte: {what}.\n\nPliki nie trafią do Kosza – nie da się ich przywrócić.",
                    "Usuń", danger: true)) return;

            List<string> problems = null;
            await Run(async () => problems = await _source.DeleteAsync(items.Select(i => i.Path)));
            if (problems != null && problems.Count > 0)
                MessageDialog.Warning(Window.GetWindow(this), "Nie wszystko udało się usunąć:\n\n• " + string.Join("\n• ", problems.Take(10)));
        }

        /// <summary>Wykonuje akcję, pokazuje błąd i odświeża listę.</summary>
        private async Task Run(Func<Task> action)
        {
            try { await action(); }
            catch (Exception ex) { MessageDialog.Error(Window.GetWindow(this), ex.Message); }
            await RefreshAsync();
        }
    }
}
