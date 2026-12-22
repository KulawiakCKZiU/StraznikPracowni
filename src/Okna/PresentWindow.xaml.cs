using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace StraznikPracowni
{
    /// <summary>Wybór, co pokazać uczniom: cały monitor albo jedno okno (z miniaturami odświeżanymi co 2 s).</summary>
    public partial class PresentWindow : Window
    {
        internal PresentSource Choice { get; private set; }

        private List<PresentSource> _monitors = new List<PresentSource>(), _windows = new List<PresentSource>();
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        private int _refreshing;

        internal PresentWindow(int online, int offline)
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            HeaderCaption.Text = $"Na {online} {UiHelpers.Plural(online, "komputerze", "komputerach", "komputerach")}"
                + (offline > 0 ? $"   ·   {offline} {UiHelpers.Plural(offline, "wyłączony pominięty", "wyłączone pominięte", "wyłączonych pominiętych")}" : "");
            Loaded += async (s, e) =>
            {
                await LoadAsync();
                _timer.Tick += async (s2, e2) => await RefreshPreviewsAsync();
                _timer.Start();
            };
            Closed += (s, e) => _timer.Stop();
        }

        private async Task LoadAsync()
        {
            var lists = await Task.Run(() => (PresentSources.Monitors(), PresentSources.Windows()));
            _monitors = lists.Item1;
            _windows = lists.Item2;
            ShowList();
            await RefreshPreviewsAsync();
        }

        private List<PresentSource> Current => WindowsTab.IsChecked == true ? _windows : _monitors;

        private void ShowList()
        {
            var list = Current;
            Sources.ItemsSource = list;
            EmptyText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Sources.SelectedItem = WindowsTab.IsChecked == true ? null : list.FirstOrDefault(m => m.Primary) ?? list.FirstOrDefault();
            OkButton.IsEnabled = Sources.SelectedItem != null;
        }

        /// <summary>Miniatury widocznej listy (w tle; kolejne odświeżenie czeka na poprzednie).</summary>
        private async Task RefreshPreviewsAsync()
        {
            if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
            try
            {
                foreach (var s in Current.ToList())
                {
                    var img = await Task.Run(() => PresentSources.Snapshot(s));
                    if (img != null || s.IsWindow) s.Preview = img ?? s.Preview;
                }
            }
            finally { _refreshing = 0; }
        }

        private async void Tab_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            if (sender == WindowsTab) _windows = await Task.Run(() => PresentSources.Windows()); // lista okien zawsze aktualna
            ShowList();
            await RefreshPreviewsAsync();
        }

        private void Sources_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
            OkButton.IsEnabled = Sources.SelectedItem != null;

        private void Sources_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (Sources.SelectedItem != null && (e.OriginalSource as DependencyObject) is DependencyObject d
                && ItemsControl.ContainerFromElement(Sources, d) != null) Ok_Click(sender, e);
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            var s = Sources.SelectedItem as PresentSource;
            if (s == null) return;
            if (!PresentSources.Exists(s))
            {
                MessageDialog.Warning(this, "To okno zostało już zamknięte – wybierz inne.");
                Tab_Checked(WindowsTab, null);
                return;
            }
            Choice = s;
            DialogResult = true;
        }
    }
}
