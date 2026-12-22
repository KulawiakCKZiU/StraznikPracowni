using System;
using System.Windows;
using System.Windows.Controls;

namespace StraznikPracowni
{
    /// <summary>Adres strony do otwarcia w przeglądarce na komputerach uczniów.</summary>
    public partial class RemoteUrlWindow : Window
    {
        internal string Url { get; private set; }

        internal RemoteUrlWindow(int online, int offline, bool someBlocked)
        {
            InitializeComponent();
            WindowStyler.Apply(this);
            HeaderCaption.Text = $"Na {online} {UiHelpers.Plural(online, "komputerze", "komputerach", "komputerach")}"
                + (offline > 0 ? $"   ·   {offline} {UiHelpers.Plural(offline, "wyłączony pominięty", "wyłączone pominięte", "wyłączonych pominiętych")}" : "");
            BlockedHint.Visibility = someBlocked ? Visibility.Visible : Visibility.Collapsed;
            if (!string.IsNullOrEmpty(LabStore.LastUrl)) UrlBox.Text = LabStore.LastUrl;
            Loaded += (s, e) => { UrlBox.Focus(); UrlBox.SelectAll(); };
        }

        /// <summary>„scratch.mit.edu” → „https://scratch.mit.edu/”; null, gdy to nie jest adres http/https.</summary>
        internal static string Normalize(string text)
        {
            text = (text ?? "").Trim();
            if (text.Length == 0 || text.Contains(" ")) return null;
            if (!text.Contains("://")) text = "https://" + text;
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return null;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
            if (!uri.Host.Contains(".") && uri.Host != "localhost") return null;
            return uri.AbsoluteUri;
        }

        private void UrlBox_TextChanged(object sender, TextChangedEventArgs e) => ErrorText.Visibility = Visibility.Collapsed;

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            Url = Normalize(UrlBox.Text);
            if (Url == null)
            {
                ErrorText.Text = "To nie wygląda na adres strony – wpisz np. wikipedia.org albo https://…";
                ErrorText.Visibility = Visibility.Visible;
                return;
            }
            LabStore.LastUrl = UrlBox.Text.Trim();
            DialogResult = true;
        }
    }
}
