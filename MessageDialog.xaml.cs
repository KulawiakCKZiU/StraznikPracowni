using System.Windows;

namespace StraznikPracowni
{
    internal enum DialogKind { Info, Warning, Error }

    /// <summary>Okno komunikatu w stylu aplikacji (zamiast systemowego MessageBoxa).</summary>
    public partial class MessageDialog : Window
    {
        private MessageDialog()
        {
            InitializeComponent();
            WindowStyler.Apply(this);
        }

        internal static void Show(Window owner, DialogKind kind, string title, string message)
        {
            var dialog = new MessageDialog();
            if (owner != null && owner.IsLoaded) dialog.Owner = owner;
            else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            dialog.TitleText.Text = title;
            dialog.MessageText.Text = message;
            switch (kind)
            {
                case DialogKind.Error:
                    dialog.IconGlyph.Text = "";
                    dialog.IconTile.Background = (System.Windows.Media.Brush)dialog.FindResource("PinkGradient");
                    break;
                case DialogKind.Warning:
                    dialog.IconGlyph.Text = "";
                    dialog.IconTile.Background = (System.Windows.Media.Brush)dialog.FindResource("OrangeGradient");
                    break;
                default:
                    dialog.IconGlyph.Text = "";
                    break;
            }
            dialog.ShowDialog();
        }

        /// <summary>Pytanie z przyciskami „Anuluj” i <paramref name="confirmText"/>. Zwraca true po potwierdzeniu.</summary>
        internal static bool Confirm(Window owner, string title, string message, string confirmText, bool danger = false)
        {
            var dialog = new MessageDialog();
            if (owner != null && owner.IsLoaded) dialog.Owner = owner;
            else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            dialog.TitleText.Text = title;
            dialog.MessageText.Text = message;
            dialog.IconGlyph.Text = "";
            dialog.IconTile.Background = (System.Windows.Media.Brush)dialog.FindResource(danger ? "PinkGradient" : "OrangeGradient");
            dialog.OkButton.Content = confirmText;
            dialog.OkButton.IsCancel = false;
            dialog.OkButton.IsDefault = false; // Enter = „Anuluj” – nic nie dzieje się przypadkiem
            if (danger) dialog.OkButton.Style = (Style)dialog.FindResource("DangerButton");
            dialog.CancelButton.Visibility = Visibility.Visible;
            dialog.CancelButton.IsDefault = true;
            dialog.Loaded += (s, e) => dialog.CancelButton.Focus();
            return dialog.ShowDialog() == true;
        }

        /// <summary>Pytanie z trzema wyjściami: <paramref name="yesText"/> → true, <paramref name="noText"/> → false, „Anuluj” → null.</summary>
        internal static bool? Ask(Window owner, string title, string message, string yesText, string noText)
        {
            var dialog = new MessageDialog { Width = 520 };
            if (owner != null && owner.IsLoaded) dialog.Owner = owner;
            else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            dialog.TitleText.Text = title;
            dialog.MessageText.Text = message;
            dialog.IconGlyph.Text = "";
            dialog.IconTile.Background = (System.Windows.Media.Brush)dialog.FindResource("OrangeGradient");
            dialog.OkButton.Content = yesText;
            dialog.OkButton.IsCancel = false;
            dialog.OkButton.IsDefault = false;
            dialog.AltButton.Content = noText;
            dialog.AltButton.Visibility = Visibility.Visible;
            dialog.AltButton.IsDefault = true;
            dialog.CancelButton.Visibility = Visibility.Visible;
            dialog.Loaded += (s, e) => dialog.AltButton.Focus();
            bool? result = dialog.ShowDialog();
            return result == true ? true : dialog._alt ? false : (bool?)null;
        }

        private bool _alt;

        private void Alt_Click(object sender, RoutedEventArgs e) { _alt = true; DialogResult = false; }

        private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;

        internal static void Error(Window owner, string message) =>
            Show(owner, DialogKind.Error, "Coś poszło nie tak", message);

        internal static void Warning(Window owner, string message) =>
            Show(owner, DialogKind.Warning, "Uwaga", message);
    }
}
