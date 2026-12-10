using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace StraznikPracowni
{
    /// <summary>Potwierdzenie usunięcia konta (z opcją usunięcia folderu profilu). Usuwa w oknie.</summary>
    public partial class DeleteAccountWindow : Window
    {
        private readonly LocalAccount _account;
        private readonly Func<bool, Task<string>> _delete; // null = usunięcie na tym komputerze

        internal DeleteAccountWindow(LocalAccount account) : this(account, null, 0) { }

        /// <param name="delete">usunięcie zdalne (argument: także profil; wynik: błąd albo null)</param>
        internal DeleteAccountWindow(LocalAccount account, Func<bool, Task<string>> delete, int computers)
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            _account = account;
            _delete = delete;

            HeaderText.Text = $"Usunąć konto „{account.Name}”?";
            HeaderCaption.Text = account.FullName.Length > 0 ? account.FullName : (account.IsAdmin ? "Administrator" : "Konto standardowe");
            if (delete != null)
                HeaderCaption.Text += $" · na {computers} {UiHelpers.Plural(computers, "komputerze", "komputerach", "komputerach")}";
            Loaded += (s, e) => CancelButton.Focus();
        }

        private async void Delete_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                if (_delete != null)
                {
                    IsEnabled = false;
                    string error = await _delete(DeleteProfileSwitch.IsChecked == true);
                    if (error != null) throw new InvalidOperationException(error);
                }
                else AccountService.Delete(_account.Name, DeleteProfileSwitch.IsChecked == true);
            }
            catch (Exception ex)
            {
                ErrorText.Text = ex.Message;
                ErrorBox.Visibility = Visibility.Visible;
                return;
            }
            finally
            {
                Mouse.OverrideCursor = null;
                IsEnabled = true;
            }

            DialogResult = true;
        }
    }
}
