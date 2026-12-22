using System.Windows.Controls;
using System.Windows.Media;

namespace StraznikPracowni
{
    /// <summary>Drobne pomocnicze funkcje wyglądu współdzielone przez zakładki.</summary>
    internal static class UiHelpers
    {
        private static readonly Brush LockedBg = Frozen(Color.FromArgb(0x38, 0xFF, 0x1F, 0x7A));
        private static readonly Brush LockedFg = Frozen(Color.FromRgb(0xFF, 0x7A, 0xAE));
        private static readonly Brush UnlockedBg = Frozen(Color.FromArgb(0x2E, 0x2E, 0xE6, 0xA6));
        private static readonly Brush UnlockedFg = Frozen(Color.FromRgb(0x2E, 0xE6, 0xA6));

        /// <summary>Kolorowa „pigułka” stanu: różowa = zablokowane, zielona = odblokowane.</summary>
        public static void SetPill(Border pill, TextBlock text, bool locked, string lockedText, string unlockedText)
        {
            pill.Background = locked ? LockedBg : UnlockedBg;
            text.Foreground = locked ? LockedFg : UnlockedFg;
            text.Text = "●  " + (locked ? lockedText : unlockedText);
        }

        /// <summary>Polska odmiana: 1 konto, 2 konta, 5 kont, 22 konta, 12 kont.</summary>
        public static string Plural(int n, string one, string few, string many)
        {
            if (n == 1) return one;
            int lastDigit = n % 10, lastTwo = n % 100;
            return lastDigit >= 2 && lastDigit <= 4 && (lastTwo < 12 || lastTwo > 14) ? few : many;
        }

        private static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }
}
