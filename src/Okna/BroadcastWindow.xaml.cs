using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace StraznikPracowni
{
    /// <summary>
    /// Mały pasek „Prezentujesz…” u góry ekranu (na wzór Teams): co pokazujesz, ilu uczniów widzi, „Zakończ”.
    /// Po chwili bez myszy chowa się do góry (zostaje wąski uchwyt), po najechaniu wraca.
    /// Jest wyłączony z przechwytywania ekranu, więc uczniowie go nie widzą.
    /// </summary>
    public partial class BroadcastWindow : Window
    {
        private const double Peek = 12;  // tyle paska zostaje widać po zwinięciu (uchwyt)
        private readonly ScreenBroadcast _broadcast;
        private readonly DispatcherTimer _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        private double _shownTop;
        private bool _ended;

        internal BroadcastWindow(ScreenBroadcast broadcast)
        {
            InitializeComponent();
            _broadcast = broadcast;
            ModeText.Text = "Prezentujesz: " + broadcast.Source.Title;
            ModeText.ToolTip = broadcast.Source.Describe;
            broadcast.Changed += () => Dispatcher.BeginInvoke(new Action(Refresh));
            broadcast.Ended += () => Dispatcher.BeginInvoke(new Action(OnEnded));

            SourceInitialized += (s, e) =>
                SetWindowDisplayAffinity(new WindowInteropHelper(this).Handle, 0x11 /* WDA_EXCLUDEFROMCAPTURE */);
            Loaded += (s, e) => { Place(); _hideTimer.Start(); };
            MouseEnter += (s, e) => { _hideTimer.Stop(); Slide(_shownTop); };
            MouseLeave += (s, e) => _hideTimer.Start();
            _hideTimer.Tick += (s, e) => { _hideTimer.Stop(); if (!IsMouseOver) Slide(_shownTop - ActualHeight + Peek); };
            Closed += (s, e) => { _hideTimer.Stop(); _broadcast.Stop(); };
            Refresh();
        }

        /// <summary>Środek górnej krawędzi prezentowanego monitora (dla okna – monitora głównego).</summary>
        private void Place()
        {
            var area = SystemParameters.WorkArea;
            double left = area.Left, width = area.Width, top = area.Top;
            var src = _broadcast.Source;
            if (!src.IsWindow)
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                left = src.Bounds.X / dpi.DpiScaleX;
                width = src.Bounds.Width / dpi.DpiScaleX;
                top = src.Bounds.Y / dpi.DpiScaleY;
            }
            Left = left + (width - ActualWidth) / 2;
            Top = _shownTop = top;
        }

        private void Slide(double to)
        {
            var anim = new DoubleAnimation(to, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            BeginAnimation(TopProperty, anim);
        }

        private void Refresh()
        {
            if (_ended) return;
            int n = _broadcast.Connected, total = _broadcast.Total;
            CountText.Text = $"{n} z {total}";
            string problems = _broadcast.CaptureError ?? _broadcast.Problems;
            bool bad = n < total || _broadcast.CaptureError != null;
            CountText.Foreground = (Brush)FindResource(bad ? "OrangeBrush" : "TextMutedBrush");
            CountText.ToolTip = $"Połączono {n} z {total} {UiHelpers.Plural(total, "komputera", "komputerów", "komputerów")}"
                + (string.IsNullOrEmpty(problems) ? "" : Environment.NewLine + Environment.NewLine + problems);
        }

        private void OnEnded()
        {
            if (_ended) return;
            _ended = true;
            string error = _broadcast.CaptureError;
            if (IsVisible) Close();
            if (error != null) MessageDialog.Error(null, "Prezentacja zakończyła się: " + error);
        }

        private void Stop_Click(object sender, RoutedEventArgs e) => Close();

        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
    }
}
