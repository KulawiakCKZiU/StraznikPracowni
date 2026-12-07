using System;
using System.Windows;
using System.Windows.Input;

namespace StraznikPracowni
{
    /// <summary>Dodawanie (existing = null) lub edycja lokalnego konta. Zapis odbywa się w oknie.</summary>
    public partial class AccountEditWindow : Window
    {
        private readonly LocalAccount _existing;

        internal AccountData Result { get; private set; }

        internal AccountEditWindow(LocalAccount existing)
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            _existing = existing;

            if (existing != null)
            {
                HeaderGlyph.Text = "";
                HeaderText.Text = "Edycja konta";
                HeaderCaption.Text = existing.Name;
                SaveButton.Content = "Zapisz zmiany";
                PasswordHint.Text = "Zostaw pola hasła puste, aby nie zmieniać hasła.";
                ClearPassword.Visibility = Visibility.Visible;
                RenameHint.Visibility = Visibility.Visible;

                NameBox.Text = existing.Name;
                FullNameBox.Text = existing.FullName;
                AdminRadio.IsChecked = existing.IsAdmin;
                StandardRadio.IsChecked = !existing.IsAdmin;
                EnabledSwitch.IsChecked = existing.Enabled;
                NeverExpiresSwitch.IsChecked = existing.PasswordNeverExpires;
                CannotChangeSwitch.IsChecked = existing.CannotChangePassword;

                // Własnemu kontu nie można odebrać praw ani go wyłączyć (sprawdza to też AccountService).
                if (existing.IsCurrentUser)
                    StandardRadio.IsEnabled = AdminRadio.IsEnabled = EnabledSwitch.IsEnabled = false;
            }

            Loaded += (s, e) => { NameBox.Focus(); NameBox.SelectAll(); };
        }

        private void ClearPassword_Changed(object sender, RoutedEventArgs e) =>
            PasswordBox.IsEnabled = PasswordBox2.IsEnabled = ClearPassword.IsChecked != true;

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            string name = NameBox.Text.Trim();
            string error = AccountService.ValidateName(name);
            if (error != null) { ShowError(error); NameBox.Focus(); return; }

            if (PasswordBox.Password != PasswordBox2.Password)
            {
                ShowError("Hasła nie są takie same.");
                PasswordBox.Focus();
                return;
            }

            string password;
            if (_existing == null) password = PasswordBox.Password;                       // nowe: puste = bez hasła
            else if (ClearPassword.IsChecked == true) password = "";                       // edycja: usuń hasło
            else password = PasswordBox.Password.Length > 0 ? PasswordBox.Password : null; // edycja: puste = bez zmiany

            var data = new AccountData
            {
                Name = name,
                FullName = FullNameBox.Text.Trim(),
                Password = password,
                IsAdmin = AdminRadio.IsChecked == true,
                Enabled = EnabledSwitch.IsChecked == true,
                PasswordNeverExpires = NeverExpiresSwitch.IsChecked == true,
                CannotChangePassword = CannotChangeSwitch.IsChecked == true,
            };

            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                if (_existing == null) AccountService.Create(data);
                else AccountService.Update(_existing.Name, data);
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
                return;
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }

            Result = data;
            DialogResult = true;
        }

        private void ShowError(string message)
        {
            ErrorText.Text = message;
            ErrorBox.Visibility = Visibility.Visible;
        }
    }
}
