using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace StraznikPracowni
{
    /// <summary>Zdalna blokada stron: lista wyjątków i zamknięcie przeglądarek.</summary>
    public partial class RemoteWebWindow : Window
    {
        internal List<string> Domains { get; private set; } = new List<string>();
        internal bool CloseBrowsers { get; private set; }

        internal RemoteWebWindow(int count, IEnumerable<string> allowed)
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            HeaderCaption.Text = $"Dla {count} {UiHelpers.Plural(count, "komputera", "komputerów", "komputerów")} – wszystkie konta";
            AllowBox.Text = string.Join(Environment.NewLine, allowed);
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            Domains = AllowBox.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(PolicyService.NormalizeDomain).Where(d => d.Length > 0).Distinct().ToList();
            CloseBrowsers = CloseSwitch.IsChecked == true;
            DialogResult = true;
        }
    }
}
