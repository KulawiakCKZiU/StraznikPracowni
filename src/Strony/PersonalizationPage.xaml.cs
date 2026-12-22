using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace StraznikPracowni
{
    /// <summary>Zakładka „Personalizacja”: ekran i uśpienie, motyw systemu, tapeta.</summary>
    public partial class PersonalizationPage : UserControl
    {
        private static readonly (int Minutes, string Label)[] DisplayChoices =
            { (0, "Nigdy"), (5, "5 min"), (15, "15 min"), (30, "30 min"), (60, "1 h") };
        private static readonly (int Minutes, string Label)[] SaverChoices =
            { (0, "Wyłączony"), (5, "5 min"), (15, "15 min"), (30, "30 min") };
        private static readonly (int Minutes, string Label)[] SleepChoices =
            { (0, "Nigdy"), (15, "15 min"), (30, "30 min"), (60, "1 h"), (120, "2 h") };

        // Podczas wczytywania stanu zaznaczanie przycisków nie może niczego zapisywać.
        private bool _loading = true;

        public PersonalizationPage()
        {
            InitializeComponent();
            try
            {
                Fill(DisplayOptions, "Display", DisplayChoices, PersonalizationService.GetDisplayOffMinutes());
                Fill(SaverOptions, "Saver", SaverChoices, PersonalizationService.GetScreenSaverMinutes());
                Fill(SleepOptions, "Sleep", SleepChoices, PersonalizationService.GetSleepMinutes());
                ScreenLock.IsChecked = PersonalizationService.IsScreenLocked();

                var taskbar = PersonalizationService.GetTaskbar();
                FillChoices(SearchOptions, "Search", new[] { (0, "Ukryte"), (1, "Ikona"), (2, "Pole wyszukiwania") }, taskbar.Search);
                FillChoices(TaskViewOptions, "TaskView", new[] { (0, "Ukryty"), (1, "Widoczny") }, taskbar.TaskView ? 1 : 0);
                FillChoices(WidgetsOptions, "Widgets", new[] { (0, "Ukryte"), (1, "Widoczne") }, taskbar.Widgets ? 1 : 0);
                TaskbarLock.IsChecked = taskbar.Locked;

                bool dark = PersonalizationService.IsDarkTheme();
                DarkTheme.IsChecked = dark;
                LightTheme.IsChecked = !dark;
                ThemeLock.IsChecked = PersonalizationService.IsThemeLocked();
            }
            catch (Exception ex)
            {
                MessageDialog.Error(Window.GetWindow(this), "Nie udało się odczytać ustawień:\n" + ex.Message);
            }
            FillWallpaperOptions();
            RefreshWallpaper();
            _loading = false;
        }

        // ---------- Ekran i uśpienie ----------

        /// <summary>Przyciski wyboru; wartość spoza listy (np. 10 min) dostaje własny przycisk.</summary>
        private void Fill(StackPanel host, string group, (int Minutes, string Label)[] choices, int current)
        {
            var list = choices.ToList();
            if (!list.Any(c => c.Minutes == current))
            {
                list.Add((current, current % 60 == 0 ? $"{current / 60} h" : $"{current} min"));
                list = list.OrderBy(c => c.Minutes).ToList();
            }

            foreach (var (minutes, label) in list)
            {
                var radio = new RadioButton
                {
                    Style = (Style)FindResource("Segment"),
                    GroupName = group,
                    Content = label,
                    Tag = minutes,
                    Height = 36,
                    IsChecked = minutes == current,
                };
                radio.Checked += Screen_Changed;
                host.Children.Add(radio);
            }
        }

        private static int Selected(StackPanel host) =>
            host.Children.OfType<RadioButton>().Where(r => r.IsChecked == true).Select(r => (int)r.Tag).FirstOrDefault();

        private void Screen_Changed(object sender, RoutedEventArgs e) => ApplyScreen();

        private void ScreenLock_Click(object sender, RoutedEventArgs e) => ApplyScreen();

        private void ApplyScreen()
        {
            if (_loading) return;
            int display = Selected(DisplayOptions), saver = Selected(SaverOptions), sleep = Selected(SleepOptions);
            bool locked = ScreenLock.IsChecked == true;
            RunForAllAccounts(() => PersonalizationService.SetScreen(display, saver, sleep, locked));
        }

        // ---------- Pasek zadań ----------

        private void FillChoices(StackPanel host, string group, (int Value, string Label)[] choices, int current)
        {
            foreach (var (value, label) in choices)
            {
                var radio = new RadioButton
                {
                    Style = (Style)FindResource("Segment"),
                    GroupName = group,
                    Content = label,
                    Tag = value,
                    Height = 36,
                    IsChecked = value == current,
                };
                radio.Checked += Taskbar_Changed;
                host.Children.Add(radio);
            }
        }

        private void Taskbar_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            int search = Selected(SearchOptions);
            bool taskView = Selected(TaskViewOptions) == 1, widgets = Selected(WidgetsOptions) == 1;
            bool locked = TaskbarLock.IsChecked == true;
            RunForAllAccounts(() => PersonalizationService.SetTaskbar(search, taskView, widgets, locked));
        }

        // ---------- Motyw ----------

        private void Theme_Changed(object sender, RoutedEventArgs e) => ApplyTheme();

        private void ThemeLock_Click(object sender, RoutedEventArgs e) => ApplyTheme();

        private void ApplyTheme()
        {
            if (_loading) return;
            bool dark = DarkTheme.IsChecked == true, locked = ThemeLock.IsChecked == true;
            RunForAllAccounts(() => PersonalizationService.SetTheme(dark, locked));
        }

        // ---------- Tapeta ----------

        internal static readonly (string Hex, string Name)[] Palette =
        {
            ("#000000", "Czarny"), ("#1F2430", "Grafitowy"), ("#0B1D3A", "Granatowy"), ("#1E3A8A", "Niebieski"),
            ("#3B1E73", "Fioletowy"), ("#0F4C3A", "Zielony"), ("#5C1A2E", "Bordowy"), ("#6B7280", "Szary"),
            ("#F2F2F2", "Biały"),
        };

        private void FillWallpaperOptions()
        {
            var (choice, locked) = PolicyService.GetWallpaperState();
            WallpaperLock.IsChecked = locked;

            // „Bez zmian” + paleta (kolor spoza palety – np. ustawiony wcześniej – dostaje własny kafelek).
            ColorOptions.Children.Add(MakeSwatch(null, "Każdy zostaje przy swojej tapecie", new Border
            {
                Width = 110, Height = 44, CornerRadius = new CornerRadius(9),
                Background = (Brush)FindResource("InputBrush"),
                Child = new TextBlock
                {
                    Text = "Bez zmian", Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            }, choice == null));

            var colors = Palette.ToList();
            if (choice != null && choice.StartsWith("#") && !colors.Any(c => c.Hex.Equals(choice, StringComparison.OrdinalIgnoreCase)))
                colors.Add((choice, "Własny kolor"));
            foreach (var (hex, name) in colors)
                ColorOptions.Children.Add(MakeSwatch(hex, name, new Border
                {
                    Width = 56, Height = 44, CornerRadius = new CornerRadius(9),
                    Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
                    BorderThickness = new Thickness(1),
                }, hex.Equals(choice, StringComparison.OrdinalIgnoreCase)));

            // Tapety systemowe – miniatury wczytujemy w tle (pełne obrazy mają po 1–2 MB).
            Task.Run(() =>
            {
                var thumbs = new List<(string Path, ImageSource Thumb)>();
                foreach (var path in PolicyService.GetSystemWallpapers())
                {
                    try
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.UriSource = new Uri(path);
                        bmp.DecodePixelWidth = 220;
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.EndInit();
                        bmp.Freeze();
                        thumbs.Add((path, bmp));
                    }
                    catch { /* uszkodzony obraz – pomijamy */ }
                }
                Dispatcher.BeginInvoke(new Action(() => ShowImageOptions(thumbs, choice)));
            });
        }

        private void ShowImageOptions(List<(string Path, ImageSource Thumb)> thumbs, string choice)
        {
            ImageOptions.Children.Clear();
            if (thumbs.Count == 0)
                ImageOptions.Children.Add(new TextBlock { Text = "Nie znaleziono tapet systemowych.", Style = (Style)FindResource("Caption") });

            _suppressWallpaper = true; // zaznaczenie bieżącej tapety niczego nie zapisuje
            foreach (var (path, thumb) in thumbs)
                ImageOptions.Children.Add(MakeSwatch(path, System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)) + " – " + System.IO.Path.GetFileName(path),
                    new Border
                    {
                        Width = 136, Height = 84, CornerRadius = new CornerRadius(9),
                        Background = new ImageBrush(thumb) { Stretch = Stretch.UniformToFill },
                    }, path.Equals(choice, StringComparison.OrdinalIgnoreCase)));
            _suppressWallpaper = false;
        }

        private bool _suppressWallpaper;

        private RadioButton MakeSwatch(string choice, string tooltip, UIElement content, bool selected)
        {
            var radio = new RadioButton
            {
                Style = (Style)FindResource("Swatch"),
                Content = content,
                Tag = choice,
                ToolTip = tooltip,
                IsChecked = selected,
            };
            radio.Checked += Wallpaper_Checked;
            return radio;
        }

        private void Wallpaper_Checked(object sender, RoutedEventArgs e)
        {
            if (_loading || _suppressWallpaper) return;
            string choice = (string)((RadioButton)sender).Tag;
            bool locked = WallpaperLock.IsChecked == true;
            RunForAllAccounts(() => PolicyService.ApplyWallpaper(choice, locked));
        }

        private void WallpaperLock_Click(object sender, RoutedEventArgs e)
        {
            var selected = ColorOptions.Children.OfType<RadioButton>()
                .Concat(ImageOptions.Children.OfType<RadioButton>())
                .FirstOrDefault(r => r.IsChecked == true);
            // Miniatury mogły się jeszcze nie wczytać – wtedy bierzemy zapamiętany wybór.
            string choice = selected != null ? (string)selected.Tag : PolicyService.GetWallpaperState().Choice;
            bool locked = WallpaperLock.IsChecked == true;
            RunForAllAccounts(() => PolicyService.ApplyWallpaper(choice, locked));
        }

        private void RefreshWallpaper()
        {
            var (choice, locked) = PolicyService.GetWallpaperState();
            string what = choice == null ? "Każdy ma swoją tapetę"
                : choice.StartsWith("#") ? "Jednolity kolor: " + (Palette.FirstOrDefault(c => c.Hex.Equals(choice, StringComparison.OrdinalIgnoreCase)).Name ?? choice)
                : "Tapeta systemowa";
            WallpaperCaption.Text = what + (locked ? " · zmiana zablokowana" : " · uczniowie mogą zmienić");
        }

        // ---------- Pomocnicze ----------

        /// <summary>Wykonuje zmianę zapisywaną do profilu każdego konta i pokazuje ewentualne problemy.</summary>
        private void RunForAllAccounts(Func<List<string>> action)
        {
            List<string> problems = null;
            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                problems = action();
            }
            catch (Exception ex)
            {
                MessageDialog.Error(Window.GetWindow(this), "Nie udało się zapisać ustawień:\n" + ex.Message);
            }
            finally
            {
                Mouse.OverrideCursor = null;
                RefreshWallpaper();
            }

            if (problems != null && problems.Count > 0)
                MessageDialog.Warning(Window.GetWindow(this),
                    "Nie udało się zmienić ustawień dla części kont:\n\n" + string.Join("\n", problems) +
                    "\n\nJeśli to konto jest teraz zalogowane w tle, wyloguj je i spróbuj ponownie.");
        }
    }
}
