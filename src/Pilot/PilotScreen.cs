using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace StraznikPracowni
{
    /// <summary>
    /// Podgląd ekranu dla pilota i „Zamroź widok”: na monitorze z prezentacją Strażnik pokazuje na wierzchu
    /// nieruchomy zrzut (widzą go projektor i komputery uczniów w „Prezentacji”), a prezentacja pod spodem dalej
    /// przyjmuje klawisze – telefon pokazuje jej prawdziwe okno (kolejne slajdy).
    /// </summary>
    internal static class PilotScreen
    {
        private const int PreviewWidth = 720;
        private static FreezeForm _freeze;
        private static readonly object Sync = new object();

        public static bool Frozen => _freeze != null;

        /// <summary>JPEG do podglądu w telefonie: okno na wierzchu (przy zamrożeniu – spod zamrożonego obrazu) albo jego monitor.</summary>
        public static byte[] Preview()
        {
            return PresentSources.OnPhysicalThread(() =>
            {
                IntPtr fg = GetForegroundWindow();
                using (var full = Frozen ? CaptureWindow(fg) ?? CaptureMonitor(fg) : CaptureMonitor(fg))
                {
                    if (full == null) return null;
                    double scale = Math.Min(1.0, (double)PreviewWidth / full.Width);
                    int w = Math.Max(1, (int)(full.Width * scale)), h = Math.Max(1, (int)(full.Height * scale));
                    using (var small = new Bitmap(w, h))
                    {
                        using (var g = Graphics.FromImage(small))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                            g.DrawImage(full, 0, 0, w, h);
                        }
                        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
                        var args = new EncoderParameters(1) { Param = { [0] = new EncoderParameter(Encoder.Quality, 70L) } };
                        using (var ms = new MemoryStream()) { small.Save(ms, codec, args); return ms.ToArray(); }
                    }
                }
            });
        }

        /// <summary>Przełącza zamrożenie; zwraca nowy stan.</summary>
        public static bool ToggleFreeze()
        {
            lock (Sync)
            {
                if (_freeze != null) { Unfreeze(); return false; }
                var ready = new ManualResetEventSlim();
                var thread = new Thread(() =>
                {
                    // Piksele fizyczne (monitory z różnym skalowaniem) – jak przy przechwytywaniu do „Prezentacji”.
                    try { SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch { }
                    FreezeForm form = null;
                    try
                    {
                        var rect = MonitorRect(GetForegroundWindow());
                        var shot = new Bitmap(rect.Width, rect.Height);
                        using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(rect.Left, rect.Top, 0, 0, shot.Size);
                        form = new FreezeForm(rect, shot);
                        _freeze = form;
                    }
                    catch { }
                    finally { ready.Set(); }
                    if (form != null) Application.Run(form);
                }) { IsBackground = true, Name = "Pilot – zamrożony widok" };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                ready.Wait(5000);
                return _freeze != null;
            }
        }

        public static void Unfreeze()
        {
            var form = _freeze;
            _freeze = null;
            try { form?.BeginInvoke(new Action(form.Close)); } catch { }
        }

        private static Bitmap CaptureMonitor(IntPtr fg)
        {
            var r = MonitorRect(fg);
            var bmp = new Bitmap(r.Width, r.Height);
            using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(r.Left, r.Top, 0, 0, bmp.Size);
            return bmp;
        }

        /// <summary>Zawartość okna (także przykrytego) – PrintWindow z pełnym renderowaniem (DirectX).</summary>
        private static Bitmap CaptureWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || IsIconic(hwnd) || !GetWindowRect(hwnd, out var r)) return null;
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            if (w < 8 || h < 8) return null;
            var bmp = new Bitmap(w, h);
            using (var g = Graphics.FromImage(bmp))
            {
                IntPtr dc = g.GetHdc();
                try { PrintWindow(hwnd, dc, 2 /* PW_RENDERFULLCONTENT */); }
                finally { g.ReleaseHdc(dc); }
            }
            return bmp;
        }

        private static Rectangle MonitorRect(IntPtr hwnd)
        {
            var mon = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
            var info = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (mon == IntPtr.Zero || !GetMonitorInfo(mon, ref info)) return Screen.PrimaryScreen.Bounds;
            return Rectangle.FromLTRB(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom);
        }

        /// <summary>Nieruchomy obraz na wierzchu – nie przejmuje klawiatury (prezentacja pod spodem dalej działa).</summary>
        private sealed class FreezeForm : Form
        {
            private readonly Bitmap _shot;

            public FreezeForm(Rectangle bounds, Bitmap shot)
            {
                _shot = shot;
                AutoScaleMode = AutoScaleMode.None;
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                ShowInTaskbar = false;
                TopMost = true;
                Bounds = bounds;
                BackColor = Color.Black;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            }

            protected override bool ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= 0x08000000 /* WS_EX_NOACTIVATE */ | 0x00000080 /* WS_EX_TOOLWINDOW */ | 0x00000008 /* WS_EX_TOPMOST */;
                    return cp;
                }
            }

            protected override void OnPaint(PaintEventArgs e) => e.Graphics.DrawImageUnscaled(_shot, 0, 0);

            protected override void WndProc(ref Message m)
            {
                const int WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3;
                if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
                base.WndProc(ref m);
            }

            protected override void OnFormClosed(FormClosedEventArgs e)
            {
                _shot.Dispose();
                base.OnFormClosed(e);
                Application.ExitThread();
            }
        }

        // ---------- WinAPI ----------

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO info);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    }
}
