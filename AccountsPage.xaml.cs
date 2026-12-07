using System;
using System.Collections.Generic;
using System.Linq;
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

        internal AccountItem(LocalAccount account) => Account = account;

        public string Name => Account.Name;
        public string DisplayName => Account.Name + (Account.IsCurrentUser ? " (Ty)" : "");
        public string Subtitle => Account.FullName.Length > 0 ? Account.FullName : TypeText;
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

        public AccountsPage()
        {
            InitializeComponent();
            Reload();
        }

        private AccountItem Selected => AccountList.SelectedItem as AccountItem;
        private Window Owner => Window.GetWindow(this);

        private void Reload(string selectName = null)
        {
            selectName = selectName ?? Selected?.Name;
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
            var dialog = new AccountEditWindow(null) { Owner = Owner };
            if (dialog.ShowDialog() == true) Reload(dialog.Result.Name);
        }

        private void Edit_Click(object sender, RoutedEventArgs e)
        {
            var item = Selected;
            if (item == null) return;
            var dialog = new AccountEditWindow(item.Account) { Owner = Owner };
            if (dialog.ShowDialog() == true) Reload(dialog.Result.Name);
        }

        private void Unlock_Click(object sender, RoutedEventArgs e)
        {
            var item = Selected;
            if (item == null) return;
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
            var dialog = new DeleteAccountWindow(item.Account) { Owner = Owner };
            if (dialog.ShowDialog() == true) Reload();
        }
    }
}
