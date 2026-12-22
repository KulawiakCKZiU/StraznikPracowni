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
    /// <summary>Konto przygotowane do wyświetlenia (lista + panel szczegółów).</summary>
    public sealed class AccountItem
    {
        private static readonly string[] AvatarGradients =
            { "PrimaryGradient", "PinkGradient", "CyanGradient", "GreenGradient", "OrangeGradient" };

        internal LocalAccount Account { get; }

        /// <summary>Tryb zdalny: komputery, na których jest to konto, i liczba komputerów, które odpowiedziały.</summary>
        internal List<Station> PresentOn { get; }
        internal List<Station> Missing { get; }

        internal AccountItem(LocalAccount account) => Account = account;

        internal AccountItem(LocalAccount account, List<Station> presentOn, List<Station> missing)
        {
            Account = account;
            PresentOn = presentOn;
            Missing = missing;
        }

        public string Name => Account.Name;
        public string DisplayName => Account.Name + (Account.IsCurrentUser ? " (Ty)" : "");
        public string Subtitle => (Account.FullName.Length > 0 ? Account.FullName : TypeText)
            + (Missing != null && Missing.Count > 0 ? $" · na {PresentOn.Count} z {PresentOn.Count + Missing.Count}" : "");

        public Visibility PresenceVisibility => PresentOn != null ? Visibility.Visible : Visibility.Collapsed;
        public string PresenceText => PresentOn == null ? null
            : Missing.Count == 0 ? $"Na wszystkich ({PresentOn.Count})"
            : $"Na {PresentOn.Count} z {PresentOn.Count + Missing.Count} · brak na: {string.Join(", ", Missing.Select(s => s.Name))}";
        public Brush PresenceBrush => (Brush)Application.Current.FindResource(
            Missing != null && Missing.Count > 0 ? "OrangeBrush" : "TextBrush");
        public string FullNameText => Account.FullName.Length > 0 ? Account.FullName : "—";
        public string Initials => InitialsOf(Account.FullName.Length > 0 ? Account.FullName : Account.Name);
        public string TypeText => Account.IsAdmin ? "Administrator" : "Standardowe (uczeń)";
        public string StatusText =>
            !Account.Enabled ? "Wyłączone – logowanie zablokowane"
            : Account.IsLockedOut ? "Zablokowane po zbyt wielu błędnych hasłach"
            : "Aktywne";
        public Brush StatusBrush => (Brush)Application.Current.FindResource(
            !Account.Enabled ? "PinkBrush" : Account.IsLockedOut ? "OrangeBrush" : "GreenBrush");
        public Visibility LockedOutBadge => Account.IsLockedOut ? Visibility.Visible : Visibility.Collapsed;
        public string LastLogonText => Account.LastLogon?.ToString("dd.MM.yyyy, HH:mm") ?? "nigdy";
        public Visibility AdminBadge => Account.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
        public Visibility LockBadge => Account.HasPassword == true ? Visibility.Visible : Visibility.Collapsed;
        public double RowOpacity => Account.Enabled ? 1 : 0.5;
        public bool CanDelete => !Account.IsCurrentUser && !Account.IsBuiltInAdmin;

        public string PasswordText
        {
            get
            {
                if (Account.HasPassword == false) return "Brak hasła – logowanie bez hasła";
                string text = (Account.PasswordNeverExpires ? "nigdy nie wygasa" : "wygasa wg zasad systemu") +
                              (Account.CannotChangePassword ? " · użytkownik nie może go zmienić" : "");
                return Account.HasPassword == true
                    ? "Ustawione · " + text
                    : char.ToUpper(text[0]) + text.Substring(1);
            }
        }

        public string Note =>
            Account.IsCurrentUser ? "To konto, na którym działa program – nie można go usunąć ani odebrać mu uprawnień."
            : Account.IsBuiltInAdmin ? "Wbudowane konto administratora Windows – można je wyłączyć, ale nie usunąć."
            : null;
        public Visibility NoteVisibility => Note != null ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>Kolor awatara zależny od nazwy – to samo konto ma zawsze ten sam kolor.</summary>
        public Brush AvatarBrush
        {
            get
            {
                int hash = Account.Name.ToLowerInvariant().Aggregate(17, (h, c) => h * 31 + c);
                return (Brush)Application.Current.FindResource(AvatarGradients[Math.Abs(hash % AvatarGradients.Length)]);
            }
        }

        /// <summary>„Jan Kowalski” → „JK”, „uczen01” → „U”.</summary>
        public static string InitialsOf(string text)
        {
            var words = (text ?? "").Split(new[] { ' ', '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) return "?";
            string initials = words.Length >= 2
                ? $"{words[0][0]}{words[1][0]}"
                : words[0][0].ToString();
            return initials.ToUpperInvariant();
        }
    }

    /// <summary>Zakładka „Konta użytkowników”.</summary>
    public partial class AccountsPage : UserControl
    {
        private List<AccountItem> _all = new List<AccountItem>();
        private readonly RemoteScope _remote; // null = konta tego komputera

        public AccountsPage() : this(null) { }

        internal AccountsPage(RemoteScope remote)
        {
            InitializeComponent();
            _remote = remote;
            if (remote != null)
                PageCaption.Text = $"Lokalne konta {remote.On} – zmiany wykonują się na wszystkich naraz.";
            if (remote == null) Reload();
            else Loaded += (s, e) => { if (_all.Count == 0) Reload(); };
        }

        private AccountItem Selected => AccountList.SelectedItem as AccountItem;
        private Window Owner => Window.GetWindow(this);

        private async void Reload(string selectName = null)
        {
            selectName = selectName ?? Selected?.Name;
            if (_remote != null)
            {
                await ReloadRemoteAsync(selectName);
                return;
            }
            try
            {
                _all = AccountService.GetAccounts().Select(a => new AccountItem(a)).ToList();
            }
            catch (Exception ex)
            {
                _all = new List<AccountItem>();
                MessageDialog.Error(Owner, "Nie udało się odczytać listy kont:\n" + ex.Message);
            }
            ApplyFilter(selectName);
        }

        // ---------- Tryb zdalny: konta wszystkich zaznaczonych komputerów ----------

        private async Task ReloadRemoteAsync(string selectName)
        {
            Mouse.OverrideCursor = Cursors.AppStarting;
            var results = await _remote.SendAllAsync(new Dictionary<string, object> { ["op"] = "accounts.list" });
            Mouse.OverrideCursor = null;

            var answered = results.Where(r => RemoteScope.Succeeded(r.Reply)).ToList();
            var perStation = answered.ToDictionary(r => r.Station,
                r => Dto.FromList<LocalAccount>(r.Reply.Data?["accounts"]));

            // To samo konto (po nazwie) na wielu komputerach = jeden wiersz.
            _all = perStation.SelectMany(p => p.Value.Select(a => (Station: p.Key, Account: a)))
                .GroupBy(x => x.Account.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var first = g.First().Account;
                    first.LastLogon = g.Max(x => x.Account.LastLogon);
                    first.IsLockedOut = g.Any(x => x.Account.IsLockedOut);
                    var present = g.Select(x => x.Station).ToList();
                    var missing = perStation.Keys.Where(st => !present.Contains(st)).ToList();
                    return new AccountItem(first, present, missing);
                })
                .OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            var failed = results.Where(r => !RemoteScope.Succeeded(r.Reply)).ToList();
            PageCaption.Text = $"Lokalne konta {_remote.On} – zmiany wykonują się na wszystkich naraz." +
                (failed.Count > 0 ? $"  Nie odpowiedziały: {string.Join(", ", failed.Select(f => f.Station.Name))}." : "");
            ApplyFilter(selectName);
        }

        /// <summary>
        /// Zapis zdalny używany przez okna edycji/usuwania. Błąd zwracany do okna (zostaje otwarte) tylko wtedy,
        /// gdy nie udało się nigdzie; częściowy wynik pokazujemy po zamknięciu okna.
        /// </summary>
        private async Task<string> RemoteRunAsync(Dictionary<string, object> request, IEnumerable<Station> only = null)
        {
            var results = await _remote.SendAllAsync(request, only);
            if (!results.Any(r => RemoteScope.Succeeded(r.Reply)))
                return string.Join("\n", results.Select(r => (results.Count > 1 ? r.Station.Name + ": " : "") + RemoteScope.Error(r.Reply)).Distinct());
            _pendingSummary = results.All(r => RemoteScope.Succeeded(r.Reply) && r.Reply.Warnings.Count == 0) ? null : RemoteScope.Summary(results);
            return null;
        }

        private string _pendingSummary;

        private void ShowPendingSummary(string title)
        {
            if (_pendingSummary == null) return;
            MessageDialog.Show(Owner, DialogKind.Warning, title, _pendingSummary);
            _pendingSummary = null;
        }

        private Func<AccountData, Task<string>> RemoteSave(AccountItem item) => _remote == null ? null : (Func<AccountData, Task<string>>)(data =>
            RemoteRunAsync(item == null
                ? new Dictionary<string, object> { ["op"] = "accounts.create", ["account"] = Dto.ToDict(data) }
                : new Dictionary<string, object> { ["op"] = "accounts.update", ["name"] = item.Name, ["account"] = Dto.ToDict(data) },
                item?.PresentOn));

        private void ApplyFilter(string selectName)
        {
            string q = SearchBox.Text.Trim();
            var visible = q.Length == 0 ? _all : _all.Where(a =>
                a.Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
                a.Account.FullName.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0).ToList();

            AccountList.ItemsSource = visible;
            AccountList.SelectedItem = visible.FirstOrDefault(a => a.Name == selectName) ?? visible.FirstOrDefault();
            ShowDetail();
        }

        private void ShowDetail()
        {
            var item = Selected;
            Detail.DataContext = item;
            Detail.Visibility = item != null ? Visibility.Visible : Visibility.Collapsed;
            EmptyState.Visibility = item == null ? Visibility.Visible : Visibility.Collapsed;
        }

        // ---------- Zdarzenia ----------

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (IsLoaded) ApplyFilter(Selected?.Name);
        }

        private void AccountList_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowDetail();

        private void AccountList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            // Tylko dwuklik na wierszu (nie na pustym miejscu listy).
            if (ItemsControl.ContainerFromElement(AccountList, (DependencyObject)e.OriginalSource) is ListBoxItem)
                Edit_Click(sender, e);
        }

        private void Refresh_Click(object sender, RoutedEventArgs e) => Reload();

        private void Add_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new AccountEditWindow(null, RemoteSave(null), _remote?.On) { Owner = Owner };
            if (dialog.ShowDialog() != true) return;
            ShowPendingSummary("Nowe konto");
            Reload(dialog.Result.Name);
        }

        private void Edit_Click(object sender, RoutedEventArgs e)
        {
            var item = Selected;
            if (item == null) return;
            var dialog = new AccountEditWindow(item.Account, RemoteSave(item), item.PresentOn == null ? null
                : $"na {item.PresentOn.Count} {UiHelpers.Plural(item.PresentOn.Count, "komputerze", "komputerach", "komputerach")}") { Owner = Owner };
            if (dialog.ShowDialog() != true) return;
            ShowPendingSummary("Edycja konta");
            Reload(dialog.Result.Name);
        }

        private async void Unlock_Click(object sender, RoutedEventArgs e)
        {
            var item = Selected;
            if (item == null) return;
            if (_remote != null)
            {
                string error = await RemoteRunAsync(new Dictionary<string, object> { ["op"] = "accounts.unlock", ["name"] = item.Name }, item.PresentOn);
                if (error != null) MessageDialog.Error(Owner, "Nie udało się odblokować konta:\n" + error);
                ShowPendingSummary("Odblokowanie konta");
                Reload(item.Name);
                return;
            }
            try
            {
                AccountService.Unlock(item.Name);
            }
            catch (Exception ex)
            {
                MessageDialog.Error(Owner, "Nie udało się odblokować konta:\n" + ex.Message);
            }
            Reload(item.Name);
        }

        private void Delete_Click(object sender, RoutedEventArgs e)
        {
            var item = Selected;
            if (item == null || !item.CanDelete) return;
            Func<bool, Task<string>> remoteDelete = _remote == null ? null : (Func<bool, Task<string>>)(profile =>
                RemoteRunAsync(new Dictionary<string, object> { ["op"] = "accounts.delete", ["name"] = item.Name, ["deleteProfile"] = profile },
                    item.PresentOn));
            var dialog = new DeleteAccountWindow(item.Account, remoteDelete, item.PresentOn?.Count ?? 0) { Owner = Owner };
            if (dialog.ShowDialog() != true) return;
            ShowPendingSummary("Usuwanie konta");
            Reload();
        }
    }
}
