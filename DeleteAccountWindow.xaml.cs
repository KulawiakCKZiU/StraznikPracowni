using System;
using System.Windows;
using System.Windows.Input;

namespace StraznikPracowni
{
    /// <summary>Potwierdzenie usunięcia konta (z opcją usunięcia folderu profilu). Usuwa w oknie.</summary>
    public partial class DeleteAccountWindow : Window
    {
        private readonly LocalAccount _account;

        internal DeleteAccountWindow(LocalAccount account)
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            _account = account;

            HeaderText.Text = $"Usunąć konto „{account.Name}”?";
            HeaderCaption.Text = account.FullName.Length > 0 ? account.FullName : (account.IsAdmin ? "Administrator" : "Konto standardowe");
            Loaded += (s, e) => CancelButton.Focus();
        }

        private void Delete_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                AccountService.Delete(_account.Name, DeleteProfileSwitch.IsChecked == true);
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
            }

            DialogResult = true;
        }
    }
}
