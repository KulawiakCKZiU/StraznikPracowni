using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace StraznikPracowni
{
    /// <summary>Zasilanie zaznaczonych komputerów: włącz (Wake-on-LAN), wyłącz, restart, wyloguj, anuluj.</summary>
    public partial class RemotePowerWindow : Window
    {
        /// <summary>„wake” albo polecenie agenta („power.shutdown”, „power.restart”, „power.logoff”, „power.cancel”).</summary>
        internal string Action { get; private set; }
        internal int Delay { get; private set; }
        internal string Message { get; private set; }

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
            ShutdownCaption.Text = online > 0 ? $"{online} {Pc(online)} – pełne wyłączenie (da się potem włączyć z konsoli)." : "Brak włączonych komputerów.";
            RestartCaption.Text = online > 0 ? $"{online} {Pc(online)}." : "Brak włączonych komputerów.";
            LogoffCaption.Text = loggedIn > 0 ? $"{loggedIn} {UiHelpers.Plural(loggedIn, "uczeń", "uczniów", "uczniów")} – komputer zostaje włączony."
                : "Nikt nie jest zalogowany.";

            WakeOption.IsEnabled = wakeable > 0;
            ShutdownOption.IsEnabled = RestartOption.IsEnabled = CancelOption.IsEnabled = online > 0;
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
            bool timed = ShutdownOption.IsChecked == true || RestartOption.IsChecked == true || LogoffOption.IsChecked == true;
            DelayPanel.Visibility = timed ? Visibility.Visible : Visibility.Collapsed;

            OkButton.IsEnabled = true;
            OkButton.Style = (Style)FindResource(ShutdownOption.IsChecked == true || RestartOption.IsChecked == true || LogoffOption.IsChecked == true
                ? "DangerButton" : "PrimaryButton");
            if (WakeOption.IsChecked == true) OkButton.Content = $"Włącz ({_wakeable})";
            else if (ShutdownOption.IsChecked == true) OkButton.Content = $"Wyłącz ({_online})";
            else if (RestartOption.IsChecked == true) OkButton.Content = $"Uruchom ponownie ({_online})";
            else if (LogoffOption.IsChecked == true) OkButton.Content = $"Wyloguj ({_loggedIn})";
            else if (CancelOption.IsChecked == true) OkButton.Content = "Anuluj zaplanowane";
            else { OkButton.Content = "Wykonaj"; OkButton.IsEnabled = false; }
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            Action = WakeOption.IsChecked == true ? "wake"
                : ShutdownOption.IsChecked == true ? "power.shutdown"
                : RestartOption.IsChecked == true ? "power.restart"
                : LogoffOption.IsChecked == true ? "power.logoff"
                : CancelOption.IsChecked == true ? "power.cancel" : null;
            if (Action == null) return;
            var delay = new[] { Delay0, Delay30, Delay60, Delay300 }.FirstOrDefault(r => r.IsChecked == true);
            Delay = delay != null ? int.Parse((string)delay.Tag) : 60;
            Message = string.IsNullOrWhiteSpace(MessageInput.Text) ? null : MessageInput.Text.Trim();
            DialogResult = true;
        }
    }
}
