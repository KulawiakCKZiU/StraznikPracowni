using System;
using System.Linq;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace StraznikPracowni
{
    public partial class MainWindow : Window
    {
        // Zakładki tworzone raz – przełączanie zachowuje ich stan (np. wpisane wyjątki stron).
        private DashboardPage _dashboard;
        private LabPage _lab;
        private PilotPage _pilot;
        private WebPage _web;
        private PersonalizationPage _personalization;
        private AccountsPage _accounts;
        private ProgramsPage _programs;
        private DownloadsPage _downloads;
        private CleanupPage _cleanup;

        // Animacje przejść: podświetlenie menu i pojawianie się zawartości zakładki.
        private static readonly Duration HighlightDuration = new Duration(TimeSpan.FromMilliseconds(380));
        private static readonly Duration PageDuration = new Duration(TimeSpan.FromMilliseconds(320));
        private const double PageSlide = 22; // o ile pikseli zawartość „wysuwa się” z dołu

        public MainWindow()
        {
            InitializeComponent();
            AuthorText.Text = "Autor: Rafał Kulawiak  ·  v" + BuildInfo.Version;
            WindowStyler.Apply(this);

            string user = WindowsIdentity.GetCurrent().Name.Split('\\').Last();
            UserName.Text = user;
            UserInitials.Text = AccountItem.InitialsOf(user);
            MachineName.Text = Environment.MachineName;

            // Pozycję podświetlenia znamy dopiero po ułożeniu menu.
            NavArea.Loaded += (s, e) => MoveHighlight(SelectedNav(), animate: false);
            Navigate(NavDashboard);
        }

        /// <summary>Przejście do zakładki z innego miejsca (np. kafelka na pulpicie).</summary>
        public void ShowLab() => NavLab.IsChecked = true;
        public void ShowWeb() => NavWeb.IsChecked = true;
        public void ShowPersonalization() => NavPersonalization.IsChecked = true;
        public void ShowAccounts() => NavAccounts.IsChecked = true;
        public void ShowPrograms() => NavPrograms.IsChecked = true;
        public void ShowDownloads() => NavDownloads.IsChecked = true;
        public void ShowCleanup() => NavCleanup.IsChecked = true;

        private static bool Animate => SystemParameters.ClientAreaAnimation;

        private RadioButton SelectedNav() =>
            NavItems.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true) ?? NavDashboard;

        private void Nav_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsInitialized) return;
            var item = (RadioButton)sender;
            MoveHighlight(item, animate: true);
            Navigate(item);
        }

        private void Navigate(RadioButton item)
        {
            FrameworkElement page;
            if (item == NavDashboard)
            {
                _dashboard = _dashboard ?? new DashboardPage(this);
                _dashboard.RefreshStatus(); // stan blokad/kont mógł się zmienić na innej zakładce
                page = _dashboard;
            }
            else if (item == NavLab) page = _lab = _lab ?? new LabPage();
            else if (item == NavPilot) page = _pilot = _pilot ?? new PilotPage();
            else if (item == NavWeb) page = _web = _web ?? new WebPage();
            else if (item == NavPersonalization) page = _personalization = _personalization ?? new PersonalizationPage();
            else if (item == NavAccounts) page = _accounts = _accounts ?? new AccountsPage();
            else if (item == NavPrograms) page = _programs = _programs ?? new ProgramsPage();
            else if (item == NavDownloads)
            {
                if (_downloads != null) _downloads.Refresh(); // stan blokady stron mógł się zmienić
                page = _downloads = _downloads ?? new DownloadsPage(this);
            }
            else if (item == NavCleanup) page = _cleanup = _cleanup ?? new CleanupPage();
            else return;

            if (PageHost.Content == page) return;
            PageHost.Content = page;
            AnimatePageIn(page);
        }

        /// <summary>Zawartość zakładki płynnie się pojawia: rozjaśnia się i wysuwa lekko z dołu.</summary>
        private static void AnimatePageIn(FrameworkElement page)
        {
            if (!Animate) return;

            var slide = page.RenderTransform as TranslateTransform ?? new TranslateTransform();
            page.RenderTransform = slide;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, PageDuration) { EasingFunction = ease });
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(PageSlide, 0, PageDuration) { EasingFunction = ease });
        }

        /// <summary>Przesuwa wspólne podświetlenie menu (tło + różowy pasek) na wskazaną pozycję.</summary>
        private void MoveHighlight(RadioButton item, bool animate)
        {
            if (!NavArea.IsLoaded) return;
            double y = item.TranslatePoint(new Point(0, 0), NavArea).Y;

            if (!animate || !Animate)
            {
                NavHighlightMove.BeginAnimation(TranslateTransform.YProperty, null);
                NavHighlightMove.Y = y;
                return;
            }

            var move = new DoubleAnimation(y, HighlightDuration)
            {
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 }, // lekkie „dobicie”
            };
            NavHighlightMove.BeginAnimation(TranslateTransform.YProperty, move, HandoffBehavior.SnapshotAndReplace);
        }
    }
}
