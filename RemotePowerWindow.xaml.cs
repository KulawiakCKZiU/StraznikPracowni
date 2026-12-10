using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace StraznikPracowni
{
    /// <summary>Zasilanie zaznaczonych komputerów: włącz (Wake-on-LAN), wyłącz, restart, wyloguj, zaloguj – zawsze od razu.</summary>
    public partial class RemotePowerWindow : Window
    {
        /// <summary>„wake”, „logon” albo polecenie agenta („power.shutdown”, „power.restart”, „power.logoff”).</summary>
        internal string Action { get; private set; }

        private readonly int _online, _wakeable, _loggedIn;

        /// <param name="online">włączone (agent odpowiada)</param>
        /// <param name="wakeable">wyłączone, ze znanym adresem MAC</param>
        /// <param name="offlineNoMac">wyłączone, bez znanego adresu MAC</param>
        /// <param name="loggedIn">włączone z zalogowanym uczniem</param>
        internal RemotePowerWindow(int total, int online, int wakeable, int offlineNoMac, int loggedIn)
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            _online = online; _wakeable = wakeable; _loggedIn = loggedIn;

            HeaderCaption.Text = $"Zaznaczone: {total} {Pc(total)}   ·   włączone: {online}";
            WakeCaption.Text = wakeable > 0
                ? $"Wake-on-LAN – wyślę sygnał do {wakeable} {Pc2(wakeable)}." + (offlineNoMac > 0 ? $" {offlineNoMac} bez znanego adresu MAC." : "")
                : offlineNoMac > 0 ? "Wyłączone komputery nie połączyły się jeszcze z konsolą – nie znam ich adresu MAC."
                : "Wszystkie zaznaczone komputery są włączone.";
            ShutdownCaption.Text = online > 0 ? $"{online} {Pc(online)} – pełne wyłączenie z instalacją oczekujących aktualizacji Windows (da się potem włączyć z konsoli)." : "Brak włączonych komputerów.";
            RestartCaption.Text = online > 0 ? $"{online} {Pc(online)} – z instalacją oczekujących aktualizacji Windows." : "Brak włączonych komputerów.";
            LogoffCaption.Text = loggedIn > 0 ? $"{loggedIn} {UiHelpers.Plural(loggedIn, "uczeń", "uczniów", "uczniów")} – komputer zostaje włączony."
                : "Nikt nie jest zalogowany.";
            LogonCaption.Text = online > 0 ? $"{online} {Pc(online)} – wybierz konto i podaj hasło (np. na początku lekcji)." : "Brak włączonych komputerów.";

            WakeOption.IsEnabled = wakeable > 0;
            ShutdownOption.IsEnabled = RestartOption.IsEnabled = LogonOption.IsEnabled = online > 0;
            LogoffOption.IsEnabled = loggedIn > 0;

            if (online > 0) ShutdownOption.IsChecked = true;
            else if (wakeable > 0) WakeOption.IsChecked = true;
            Option_Changed(null, null);
        }

        private static string Pc(int n) => UiHelpers.Plural(n, "komputer", "komputery", "komputerów");
        private static string Pc2(int n) => UiHelpers.Plural(n, "komputera", "komputerów", "komputerów");

        private void Option_Changed(object sender, RoutedEventArgs e)
        {
            if (OkButton == null) return; // wywołanie w trakcie InitializeComponent
            bool destructive = ShutdownOption.IsChecked == true || RestartOption.IsChecked == true || LogoffOption.IsChecked == true;
            WarnText.Visibility = destructive ? Visibility.Visible : Visibility.Collapsed;

            OkButton.IsEnabled = true;
            OkButton.Style = (Style)FindResource(destructive ? "DangerButton" : "PrimaryButton");
            if (WakeOption.IsChecked == true) OkButton.Content = $"Włącz ({_wakeable})";
            else if (ShutdownOption.IsChecked == true) OkButton.Content = $"Wyłącz ({_online})";
            else if (RestartOption.IsChecked == true) OkButton.Content = $"Uruchom ponownie ({_online})";
            else if (LogoffOption.IsChecked == true) OkButton.Content = $"Wyloguj ({_loggedIn})";
            else if (LogonOption.IsChecked == true) OkButton.Content = $"Zaloguj… ({_online})";
            else { OkButton.Content = "Wykonaj"; OkButton.IsEnabled = false; }
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            Action = WakeOption.IsChecked == true ? "wake"
                : ShutdownOption.IsChecked == true ? "power.shutdown"
                : RestartOption.IsChecked == true ? "power.restart"
                : LogoffOption.IsChecked == true ? "power.logoff"
                : LogonOption.IsChecked == true ? "logon" : null;
            if (Action == null) return;
            DialogResult = true;
        }
    }
}
