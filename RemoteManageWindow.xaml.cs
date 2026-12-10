using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace StraznikPracowni
{
    /// <summary>Okno z zakładką konsoli uruchomioną dla zaznaczonych komputerów uczniów.</summary>
    public partial class RemoteManageWindow : Window
    {
        internal RemoteManageWindow(string title, UserControl page, RemoteScope scope)
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            Title = $"{title} – {(scope.Single ? scope.Stations[0].Name : string.Join(", ", scope.Stations.Select(s => s.Name)))}";
            Host.Content = page;
        }
    }
}
