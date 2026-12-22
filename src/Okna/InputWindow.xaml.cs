using System.IO;
using System.Windows;

namespace StraznikPracowni
{
    /// <summary>Proste okno z jednym polem tekstowym (nazwa folderu, nowa nazwa pliku).</summary>
    public partial class InputWindow : Window
    {
        private InputWindow()
        {
            InitializeComponent();
            WindowStyler.Apply(this);
        }

        /// <summary>Pyta o nazwę pliku/folderu; null = anulowano.</summary>
        internal static string Ask(Window owner, string title, string label, string initial, string okText)
        {
            var w = new InputWindow { Owner = owner };
            w.HeaderText.Text = title;
            w.LabelText.Text = label;
            w.ValueBox.Text = initial;
            w.OkButton.Content = okText;
            w.Loaded += (s, e) =>
            {
                w.ValueBox.Focus();
                // Zaznaczamy nazwę bez rozszerzenia (jak w Eksploratorze).
                int dot = initial.LastIndexOf('.');
                w.ValueBox.Select(0, dot > 0 ? dot : initial.Length);
            };
            return w.ShowDialog() == true ? w.ValueBox.Text.Trim() : null;
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            string name = ValueBox.Text.Trim();
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name == "." || name == "..")
            {
                ErrorText.Text = "Nazwa nie może być pusta ani zawierać znaków \\ / : * ? \" < > |";
                ErrorText.Visibility = Visibility.Visible;
                return;
            }
            DialogResult = true;
        }
    }
}
