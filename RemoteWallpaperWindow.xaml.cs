using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace StraznikPracowni
{
    /// <summary>Zdalna tapeta: jednolity kolor albo „bez zmian” + blokada zmiany.</summary>
    public partial class RemoteWallpaperWindow : Window
    {
        internal string Choice { get; private set; } // null = bez zmian, „#RRGGBB” = kolor
        internal bool Locked { get; private set; }

        internal RemoteWallpaperWindow(int count)
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            HeaderCaption.Text = $"Dla {count} {UiHelpers.Plural(count, "komputera", "komputerów", "komputerów")} – wszystkie konta";

            ColorOptions.Children.Add(Swatch(null, "Każdy zostaje przy swojej tapecie (zmienia się tylko blokada)", new Border
            {
                Width = 110, Height = 44, CornerRadius = new CornerRadius(9),
                Background = (Brush)FindResource("InputBrush"),
                Child = new TextBlock
                {
                    Text = "Bez zmian", Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            }, selected: false));

            foreach (var (hex, name) in PersonalizationPage.Palette)
                ColorOptions.Children.Add(Swatch(hex, name, new Border
                {
                    Width = 56, Height = 44, CornerRadius = new CornerRadius(9),
                    Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
                    BorderThickness = new Thickness(1),
                }, selected: hex == "#000000"));
        }

        private RadioButton Swatch(string choice, string tooltip, UIElement content, bool selected) => new RadioButton
        {
            Style = (Style)FindResource("Swatch"), Content = content, Tag = choice, ToolTip = tooltip, IsChecked = selected,
        };

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            Choice = (string)ColorOptions.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag;
            Locked = LockSwitch.IsChecked == true;
            DialogResult = true;
        }
    }
}
