using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace StraznikPracowni
{
    /// <summary>Logowanie zaznaczonych komputerów na wskazane konto (np. „Uczeń” na początku lekcji).</summary>
    public partial class RemoteLogonWindow : Window
    {
        internal string UserName { get; private set; }
        internal string Password { get; private set; }

        private readonly List<Station> _online;

        internal RemoteLogonWindow(List<Station> online, int offline)
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            _online = online;

            int logged = online.Count(s => s.User != null), free = online.Count - logged;
            HeaderCaption.Text = $"{online.Count} {UiHelpers.Plural(online.Count, "komputer", "komputery", "komputerów")}"
                + (offline > 0 ? $"   ·   {offline} {UiHelpers.Plural(offline, "wyłączony pominięty", "wyłączone pominięte", "wyłączonych pominiętych")}" : "");
            var warn = new List<string>();
            if (logged > 0) warn.Add($"Zalogowani użytkownicy ({logged}) zostaną wylogowani – niezapisana praca przepadnie.");
            if (free > 0) warn.Add($"Komputery bez zalogowanego użytkownika ({free}) zalogują się od razu.");
            WarnText.Text = string.Join("\n", warn);
            WarnText.Visibility = warn.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            if (!string.IsNullOrEmpty(LabStore.LastLogonUser)) UserBox.Text = LabStore.LastLogonUser;
            Input_Changed(null, null);
            Loaded += async (s, e) =>
            {
                (UserBox.Text.Length > 0 ? (Control)PasswordBox : UserBox).Focus();
                await LoadAccountsAsync();
            };
        }

        /// <summary>Podpowiedzi kont z kilku komputerów (w pracowni zwykle te same).</summary>
        private async Task LoadAccountsAsync()
        {
            var replies = await Task.WhenAll(_online.Take(3).Where(s => s.Ip != null).Select(st =>
                LabClient.SendAsync(st.Ip, st.Name, st.Pin, new Dictionary<string, object> { ["op"] = "session.accounts" },
                    LabKeys.ConsoleCertificate())));
            var names = replies.Where(r => r.State == StationState.Online && r.Ok && r.Data != null)
                .SelectMany(r => r.Data.TryGetValue("accounts", out var a) && a is System.Collections.IEnumerable e
                    ? e.OfType<Dictionary<string, object>>().Select(x => x.Str("name")) : Enumerable.Empty<string>())
                .Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();

            AccountChips.Children.Clear();
            foreach (string name in names)
            {
                var chip = new Button { Style = (Style)FindResource("AccountChip"), Content = name };
                chip.Click += (s, e) => { UserBox.Text = name; PasswordBox.Focus(); };
                AccountChips.Children.Add(chip);
            }
            AccountsHint.Text = names.Count > 0 ? "Konta na komputerach uczniów (kliknij, aby wybrać):"
                : "Nie udało się pobrać listy kont – wpisz nazwę konta (agent może wymagać aktualizacji).";
        }

        private void Input_Changed(object sender, TextChangedEventArgs e)
        {
            OkButton.Content = $"Zaloguj ({_online.Count})";
            OkButton.IsEnabled = UserBox.Text.Trim().Length > 0;
            ErrorText.Visibility = Visibility.Collapsed;
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            string user = UserBox.Text.Trim();
            if (user.Length == 0 || user.IndexOfAny(new[] { '\\', '/', '@' }) >= 0)
            {
                ErrorText.Text = "Podaj nazwę lokalnego konta (bez nazwy komputera i bez adresu e-mail).";
                ErrorText.Visibility = Visibility.Visible;
                return;
            }
            UserName = user;
            Password = PasswordBox.Password;
            LabStore.LastLogonUser = user; // samo konto – hasła nie zapisujemy nigdzie
            DialogResult = true;
        }
    }
}
