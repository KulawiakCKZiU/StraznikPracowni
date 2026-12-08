using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace StraznikPracowni
{
    /// <summary>Co nauczyciel prezentuje: cały monitor albo jedno okno.</summary>
    internal sealed class PresentSource : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        public bool IsWindow;
        public IntPtr Hwnd;              // okno
        public Rect Bounds;              // monitor: piksele fizyczne na pulpicie
        public bool Primary;
        public string Title { get; set; }
        public string Subtitle { get; set; }
        public string Glyph => IsWindow ? "" : "";

        private BitmapSource _preview;
        public BitmapSource Preview
        {
            get => _preview;
            set { _preview = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Preview))); }
        }

        /// <summary>Parametry dla StraznikScreen.exe „capture”.</summary>
        public string CaptureArgs => IsWindow
            ? "capture window " + Hwnd.ToInt64()
            : $"capture monitor {(int)Bounds.X} {(int)Bounds.Y}";

        /// <summary>Krótki opis do okienka „Prezentujesz…”.</summary>
        public string Describe => IsWindow ? "Okno: " + Title : Title;
    }

    /// <summary>
    /// Lista monitorów i okien do prezentacji oraz ich miniatury. Wszystko liczone w pikselach fizycznych
    /// (wątek z obsługą DPI dla każdego monitora), bo tak samo widzi ekrany przechwytywanie.
    /// </summary>
    internal static class PresentSources
    {
        public const int ThumbW = 320, ThumbH = 180;

        /// <summary>Uruchamia akcję na wątku „per-monitor DPI” i czeka na wynik.</summary>
        public static T OnPhysicalThread<T>(Func<T> work)
        {
            T result = default;
            Exception error = null;
            var t = new System.Threading.Thread(() =>
            {
                try
                {
                    try { SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch { /* starszy Windows */ }
                    result = work();
                }
                catch (Exception ex) { error = ex; }
            }) { IsBackground = true };
            t.Start();
            t.Join();
            if (error != null) throw error;
            return result;
        }

        public static List<PresentSource> Monitors() => OnPhysicalThread(() =>
        {
            var list = new List<PresentSource>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr dc, ref RECT r, IntPtr p) =>
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(h, ref mi))
                    list.Add(new PresentSource
                    {
                        Bounds = new Rect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right - mi.rcMonitor.Left, mi.rcMonitor.Bottom - mi.rcMonitor.Top),
                        Primary = (mi.dwFlags & 1) != 0,
                    });
                return true;
            }, IntPtr.Zero);
            list.Sort((a, b) => a.Primary != b.Primary ? (a.Primary ? -1 : 1) : a.Bounds.X.CompareTo(b.Bounds.X));
            for (int i = 0; i < list.Count; i++)
            {
                list[i].Title = $"Monitor {i + 1}" + (list[i].Primary ? " (główny)" : "");
                list[i].Subtitle = $"{(int)list[i].Bounds.Width} × {(int)list[i].Bounds.Height}";
            }
            return list;
        });

        /// <summary>Okna z paska zadań (widoczne, z tytułem, bez okien narzędziowych i bez okien tego programu).</summary>
        public static List<PresentSource> Windows() => OnPhysicalThread(() =>
        {
            var list = new List<PresentSource>();
            int own = Process.GetCurrentProcess().Id;
            EnumWindows((h, p) =>
            {
                if (!IsWindowVisible(h) || GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero) return true;
                long ex = GetWindowLongPtr(h, -20).ToInt64();
                if ((ex & 0x80 /* WS_EX_TOOLWINDOW */) != 0 && (ex & 0x40000 /* WS_EX_APPWINDOW */) == 0) return true;
                if (DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) return true;
                int len = GetWindowTextLength(h);
                if (len == 0) return true;
                GetWindowThreadProcessId(h, out uint pid);
                if (pid == own) return true;
                var sb = new StringBuilder(len + 1);
                GetWindowText(h, sb, sb.Capacity);
                var cls = new StringBuilder(64);
                GetClassName(h, cls, cls.Capacity);
                string c = cls.ToString();
                if (c == "Progman" || c == "Shell_TrayWnd" || c == "WorkerW" || c.StartsWith("StraznikScreen")) return true;
                string app = null;
                try { app = Process.GetProcessById((int)pid).MainModule?.FileVersionInfo.FileDescription; } catch { }
                string sub = app ?? "";
                if (IsIconic(h)) sub = sub.Length > 0 ? sub + " · zminimalizowane" : "zminimalizowane";
                list.Add(new PresentSource { IsWindow = true, Hwnd = h, Title = sb.ToString(), Subtitle = sub });
                return true;
            }, IntPtr.Zero);
            return list;
        });

        /// <summary>Miniatura monitora albo okna (null, gdy się nie da – np. okno zminimalizowane).</summary>
        public static BitmapSource Snapshot(PresentSource s)
        {
            try
            {
                return OnPhysicalThread(() =>
                {
                    if (!s.IsWindow)
                    {
                        int w = (int)s.Bounds.Width, h = (int)s.Bounds.Height;
                        using (var full = new Bitmap(w, h))
                        {
                            using (var g = Graphics.FromImage(full)) g.CopyFromScreen((int)s.Bounds.X, (int)s.Bounds.Y, 0, 0, full.Size);
                            return Thumb(full);
                        }
                    }
                    if (!IsWindow(s.Hwnd) || IsIconic(s.Hwnd) || !GetWindowRect(s.Hwnd, out var r)) return null;
                    int ww = r.Right - r.Left, wh = r.Bottom - r.Top;
                    if (ww < 8 || wh < 8) return null;
                    using (var full = new Bitmap(ww, wh))
                    {
                        using (var g = Graphics.FromImage(full))
                        {
                            IntPtr dc = g.GetHdc();
                            try { PrintWindow(s.Hwnd, dc, 2 /* PW_RENDERFULLCONTENT */); }
                            finally { g.ReleaseHdc(dc); }
                        }
                        return Thumb(full);
                    }
                });
            }
            catch { return null; }
        }

        private static BitmapSource Thumb(Bitmap full)
        {
            double sc = Math.Min((double)ThumbW / full.Width, (double)ThumbH / full.Height);
            int w = Math.Max(1, (int)(full.Width * sc)), h = Math.Max(1, (int)(full.Height * sc));
            using (var small = new Bitmap(w, h))
            {
                using (var g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(full, 0, 0, w, h);
                }
                IntPtr hb = small.GetHbitmap();
                try
                {
                    var src = Imaging.CreateBitmapSourceFromHBitmap(hb, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    return src;
                }
                finally { DeleteObject(hb); }
            }
        }

        /// <summary>Przed prezentacją okna: przywraca je, gdy jest zminimalizowane (zminimalizowane nie daje obrazu).</summary>
        public static void PrepareWindow(PresentSource s)
        {
            if (!s.IsWindow) return;
            if (IsIconic(s.Hwnd)) ShowWindow(s.Hwnd, 9 /* SW_RESTORE */);
            SetForegroundWindow(s.Hwnd);
        }

        public static bool Exists(PresentSource s) => !s.IsWindow || IsWindow(s.Hwnd);

        /// <summary>Czy okno (np. konsola) leży na prezentowanym monitorze.</summary>
        public static bool IsOnMonitor(IntPtr hwnd, PresentSource s) => !s.IsWindow && OnPhysicalThread(() =>
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            return GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref mi) && mi.rcMonitor.Left == (int)s.Bounds.X && mi.rcMonitor.Top == (int)s.Bounds.Y;
        });

        // ---------- WinAPI ----------

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rc, IntPtr data);
        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr data);

        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
        [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO mi);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr data);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtr(IntPtr h, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);
    }
}
