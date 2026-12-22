using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace StraznikPracowni
{
    /// <summary>
    /// Zdalna personalizacja zaznaczonych komputerów: ekran i uśpienie, motyw, pasek zadań, tapeta.
    /// „Zastosuj” wysyła ustawienia z bieżącej zakładki; okno zostaje otwarte, żeby można było przejść do następnej.
    /// </summary>
    public partial class RemotePersonalizeWindow : Window
    {
        private static readonly (int Value, string Label)[] DisplayChoices =
            { (0, "Nigdy"), (5, "5 min"), (15, "15 min"), (30, "30 min"), (60, "1 h") };
        private static readonly (int Value, string Label)[] SaverChoices =
            { (0, "Wyłączony"), (5, "5 min"), (15, "15 min"), (30, "30 min") };
        private static readonly (int Value, string Label)[] SleepChoices =
            { (0, "Nigdy"), (15, "15 min"), (30, "30 min"), (60, "1 h"), (120, "2 h") };

        private readonly List<Station> _targets;
        private readonly Func<string, Dictionary<string, object>, Task> _apply;

        /// <param name="targets">zaznaczone komputery (wyłączone dostaną zmiany po włączeniu)</param>
        /// <param name="apply">wysyła polecenie (tytuł, żądanie) i pokazuje wynik</param>
        internal RemotePersonalizeWindow(List<Station> targets, Func<string, Dictionary<string, object>, Task> apply)
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            _targets = targets;
            _apply = apply;

            int offline = targets.Count(s => !s.IsOnline);
            HeaderCaption.Text = $"Dla {targets.Count} {UiHelpers.Plural(targets.Count, "komputera", "komputerów", "komputerów")} – wszystkie konta"
                + (offline > 0 ? $"   ·   wyłączone ({offline}) dostaną zmiany po włączeniu" : "");

            // Wartości domyślne – zastąpimy je ustawieniami odczytanymi z pierwszego komputera.
            Fill(DisplayOptions, "Display", DisplayChoices, 0);
            Fill(SaverOptions, "Saver", SaverChoices, 0);
            Fill(SleepOptions, "Sleep", SleepChoices, 0);
            Fill(SearchOptions, "Search", new[] { (0, "Ukryte"), (1, "Ikona"), (2, "Pole wyszukiwania") }, 1);
            Fill(TaskViewOptions, "TaskView", new[] { (0, "Ukryty"), (1, "Widoczny") }, 1);
            Fill(WidgetsOptions, "Widgets", new[] { (0, "Ukryte"), (1, "Widoczne") }, 0);
            FillWallpaper(null);

            Tab_Checked(null, null);
            Loaded += async (s, e) => await LoadStateAsync();
        }

        // ---------- Odczyt bieżących ustawień ----------

        private async Task LoadStateAsync()
        {
            foreach (var st in _targets.Where(s => s.IsOnline && s.Ip != null).Take(3))
            {
                var reply = await LabClient.SendAsync(st.Ip, st.Name, st.Pin,
                    new Dictionary<string, object> { ["op"] = "personalize.get" }, LabKeys.ConsoleCertificate());
                if (reply.State != StationState.Online || !reply.Ok || reply.Data == null) continue;
                ShowState(reply.Data);
                StateCaption.Text = _targets.Count > 1
                    ? $"Pokazane ustawienia odczytano z komputera {st.Name}."
                    : $"Bieżące ustawienia komputera {st.Name}.";
                return;
            }
            StateCaption.Text = "Nie udało się odczytać bieżących ustawień (agent może wymagać aktualizacji) – pokazane są wartości domyślne.";
        }

        private void ShowState(Dictionary<string, object> d)
        {
            Fill(DisplayOptions, "Display", DisplayChoices, (int)d.Long("display"));
            Fill(SaverOptions, "Saver", SaverChoices, (int)d.Long("saver"));
            Fill(SleepOptions, "Sleep", SleepChoices, (int)d.Long("sleep"));
            ScreenLock.IsChecked = d.Bool("screenLocked");

            DarkTheme.IsChecked = d.Bool("dark");
            LightTheme.IsChecked = !d.Bool("dark");
            ThemeLock.IsChecked = d.Bool("themeLocked");

            Select(SearchOptions, (int)d.Long("search"));
            Select(TaskViewOptions, d.Bool("taskView") ? 1 : 0);
            Select(WidgetsOptions, d.Bool("widgets") ? 1 : 0);
            TaskbarLock.IsChecked = d.Bool("taskbarLocked");

            string wall = d.Str("wallpaper");
            FillWallpaper(wall != null && wall.StartsWith("#") ? wall : null);
            WallpaperLock.IsChecked = d.Bool("wallpaperLocked");
        }

        // ---------- Przyciski wyboru ----------

        /// <summary>Przyciski wyboru; wartość spoza listy (np. 10 min) dostaje własny przycisk.</summary>
        private void Fill(StackPanel host, string group, (int Value, string Label)[] choices, int current)
        {
            var list = choices.ToList();
            bool minutes = host == DisplayOptions || host == SaverOptions || host == SleepOptions;
            if (minutes && !list.Any(c => c.Value == current))
            {
                list.Add((current, current % 60 == 0 ? $"{current / 60} h" : $"{current} min"));
                list = list.OrderBy(c => c.Value).ToList();
            }

            host.Children.Clear();
            foreach (var (value, label) in list)
                host.Children.Add(new RadioButton
                {
                    Style = (Style)FindResource("Segment"),
                    GroupName = group,
                    Content = label,
                    Tag = value,
                    Height = 36,
                    IsChecked = value == current,
                });
        }

        private static void Select(StackPanel host, int value)
        {
            foreach (var r in host.Children.OfType<RadioButton>()) r.IsChecked = (int)r.Tag == value;
        }

        private static int Selected(StackPanel host) =>
            host.Children.OfType<RadioButton>().Where(r => r.IsChecked == true).Select(r => (int)r.Tag).FirstOrDefault();

        // ---------- Tapeta ----------

        private void FillWallpaper(string current)
        {
            ColorOptions.Children.Clear();
            ColorOptions.Children.Add(Swatch(null, "Każdy zostaje przy swojej tapecie (zmienia się tylko blokada)", new Border
            {
                Width = 110, Height = 44, CornerRadius = new CornerRadius(9),
                Background = (Brush)FindResource("InputBrush"),
                Child = new TextBlock
                {
                    Text = "Bez zmian", Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            }, current == null));

            var colors = PersonalizationPage.Palette.ToList();
            if (current != null && !colors.Any(c => c.Hex.Equals(current, StringComparison.OrdinalIgnoreCase)))
                colors.Add((current, "Własny kolor"));
            foreach (var (hex, name) in colors)
                ColorOptions.Children.Add(Swatch(hex, name, new Border
                {
                    Width = 56, Height = 44, CornerRadius = new CornerRadius(9),
                    Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
                    BorderThickness = new Thickness(1),
                }, hex.Equals(current, StringComparison.OrdinalIgnoreCase)));
        }

        private RadioButton Swatch(string choice, string tooltip, UIElement content, bool selected) => new RadioButton
        {
            Style = (Style)FindResource("Swatch"), Content = content, Tag = choice, ToolTip = tooltip, IsChecked = selected,
        };

        // ---------- Zakładki i zapis ----------

        private void Tab_Checked(object sender, RoutedEventArgs e)
        {
            if (OkButton == null) return; // wywołanie w trakcie InitializeComponent
            ScreenPage.Visibility = ScreenTab.IsChecked == true ? Visibility.Visible : Visibility.Hidden;
            ThemePage.Visibility = ThemeTab.IsChecked == true ? Visibility.Visible : Visibility.Hidden;
            TaskbarPage.Visibility = TaskbarTab.IsChecked == true ? Visibility.Visible : Visibility.Hidden;
            WallpaperPage.Visibility = WallpaperTab.IsChecked == true ? Visibility.Visible : Visibility.Hidden;

            string what = ScreenTab.IsChecked == true ? "ekran i uśpienie"
                : ThemeTab.IsChecked == true ? "motyw"
                : TaskbarTab.IsChecked == true ? "pasek zadań" : "tapetę";
            OkButton.Content = $"Zastosuj {what} ({_targets.Count})";
        }

        private async void Ok_Click(object sender, RoutedEventArgs e)
        {
            string title;
            Dictionary<string, object> request;
            if (ScreenTab.IsChecked == true)
            {
                title = "Ekran i uśpienie";
                request = new Dictionary<string, object>
                {
                    ["op"] = "personalize.screen",
                    ["display"] = Selected(DisplayOptions), ["saver"] = Selected(SaverOptions), ["sleep"] = Selected(SleepOptions),
                    ["locked"] = ScreenLock.IsChecked == true,
                };
            }
            else if (ThemeTab.IsChecked == true)
            {
                title = "Motyw systemu";
                request = new Dictionary<string, object>
                {
                    ["op"] = "personalize.theme", ["dark"] = DarkTheme.IsChecked == true, ["locked"] = ThemeLock.IsChecked == true,
                };
            }
            else if (TaskbarTab.IsChecked == true)
            {
                title = "Pasek zadań";
                request = new Dictionary<string, object>
                {
                    ["op"] = "personalize.taskbar",
                    ["search"] = Selected(SearchOptions), ["taskView"] = Selected(TaskViewOptions) == 1,
                    ["widgets"] = Selected(WidgetsOptions) == 1, ["locked"] = TaskbarLock.IsChecked == true,
                };
            }
            else
            {
                title = "Tapeta";
                request = new Dictionary<string, object>
                {
                    ["op"] = "wallpaper",
                    ["choice"] = (string)ColorOptions.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag,
                    ["locked"] = WallpaperLock.IsChecked == true,
                };
            }

            OkButton.IsEnabled = false;
            try { await _apply(title, request); }
            finally { OkButton.IsEnabled = true; }
        }
    }
}
