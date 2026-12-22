using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace StraznikPracowni
{
    /// <summary>
    /// Dopełnienie stylu AppWindowStyle: obsługa przycisków paska tytułu, zaokrąglone rogi
    /// i ciemna ramka (Windows 11) oraz poprawka marginesu po maksymalizacji.
    /// </summary>
    internal static class WindowStyler
    {
        public static void Apply(Window window)
        {
            window.CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand,
                (s, e) => SystemCommands.CloseWindow(window)));
            window.CommandBindings.Add(new CommandBinding(SystemCommands.MinimizeWindowCommand,
                (s, e) => SystemCommands.MinimizeWindow(window)));
            window.CommandBindings.Add(new CommandBinding(SystemCommands.MaximizeWindowCommand,
                (s, e) => SystemCommands.MaximizeWindow(window)));
            window.CommandBindings.Add(new CommandBinding(SystemCommands.RestoreWindowCommand,
                (s, e) => SystemCommands.RestoreWindow(window)));

            window.SourceInitialized += (s, e) =>
            {
                ApplyDwm(window);
                // Okno dialogowe (ma właściciela) → okno pod spodem rozmywa się i lekko przyciemnia.
                if (window.Owner != null) SetDimmed(window.Owner, true);
            };
            window.Closed += (s, e) =>
            {
                var owner = window.Owner;
                if (owner != null && !owner.OwnedWindows.Cast<Window>().Any(w => w != window && w.IsVisible))
                    SetDimmed(owner, false);
            };

            // Zmaksymalizowane okno z własną ramką „wychodzi” poza ekran o grubość ramki – kompensujemy to.
            window.StateChanged += (s, e) =>
            {
                var t = SystemParameters.WindowResizeBorderThickness;
                window.BorderThickness = window.WindowState == WindowState.Maximized
                    ? new Thickness(t.Left + 4, t.Top + 4, t.Right + 4, t.Bottom + 4)
                    : new Thickness(0);
            };
        }

        // ---------- Rozmycie okna pod oknem dialogowym ----------

        private const double DimBlurRadius = 14;
        private const double DimOpacity = 0.55;
        private static readonly Duration DimDuration = new Duration(TimeSpan.FromMilliseconds(220));

        /// <summary>
        /// Rozmywa i przyciemnia zawartość okna (tło „bokeh” zostaje ostre – jest w szablonie okna).
        /// Efekt jest zdejmowany całkiem po zamknięciu dialogu, żeby nie obciążał karty graficznej.
        /// </summary>
        private static void SetDimmed(Window window, bool dimmed)
        {
            if (!(window.Content is UIElement content)) return;
            bool animate = SystemParameters.ClientAreaAnimation;

            if (dimmed)
            {
                var blur = new BlurEffect { Radius = animate ? 0 : DimBlurRadius, KernelType = KernelType.Gaussian };
                content.Effect = blur;
                if (animate)
                {
                    blur.BeginAnimation(BlurEffect.RadiusProperty, new DoubleAnimation(DimBlurRadius, DimDuration));
                    content.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(DimOpacity, DimDuration));
                }
                else content.Opacity = DimOpacity;
                return;
            }

            if (!animate || !(content.Effect is BlurEffect current))
            {
                content.BeginAnimation(UIElement.OpacityProperty, null);
                content.Opacity = 1;
                content.Effect = null;
                return;
            }

            var unblur = new DoubleAnimation(0, DimDuration);
            unblur.Completed += (s, e) =>
            {
                if (content.Effect == current) content.Effect = null; // nie zdejmujemy, jeśli otwarto kolejny dialog
            };
            current.BeginAnimation(BlurEffect.RadiusProperty, unblur);
            content.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, DimDuration));
        }

        // ---------- Windows 11: zaokrąglone rogi + ciemny tryb ramki ----------

        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        private static void ApplyDwm(Window window)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            int dark = 1, round = DWMWCP_ROUND;
            try
            {
                // Na Windows 10 te atrybuty nie istnieją – wywołanie po prostu zwróci błąd.
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            }
            catch (DllNotFoundException) { }
        }
    }
}
