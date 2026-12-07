using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace StraznikPracowni
{
    /// <summary>
    /// Wspólne tło okien w stylu „bokeh”: plamy światła płynnie dryfują i lekko „oddychają”
    /// (powiększają się i zmniejszają). Gdy w Windows wyłączono efekty animacji – tło stoi.
    /// </summary>
    public partial class Backdrop : UserControl
    {
        // Ruch każdej plamy: amplituda X/Y (px), czas przejścia X/Y (s), skala „oddechu” i jej czas (s).
        // Różne wartości i okresy → ruch nie wygląda mechanicznie.
        private static readonly (double Dx, double Dy, double Sx, double Sy, double Scale, double Ss)[] Motion =
        {
            (220, 160, 9, 12, 1.18, 7),
            (260, 180, 11, 8, 1.15, 9),
            (300, 140, 13, 10, 1.12, 8),
            (180, 200, 8, 11, 1.20, 6),
            (170, 190, 10, 9, 1.22, 7.5),
        };

        // Położenie plam zapisane w XAML jako wyrównanie + margines (jak w Gridzie).
        private readonly List<(Ellipse Blob, HorizontalAlignment H, VerticalAlignment V, Thickness Margin)> _layout =
            new List<(Ellipse, HorizontalAlignment, VerticalAlignment, Thickness)>();

        private bool _started;

        public Backdrop()
        {
            InitializeComponent();

            // Canvas uwzględnia margines – przenosimy go do własnych obliczeń i zerujemy.
            foreach (var blob in Blobs.Children.OfType<Ellipse>())
            {
                _layout.Add((blob, blob.HorizontalAlignment, blob.VerticalAlignment, blob.Margin));
                blob.Margin = new Thickness(0);
            }

            SizeChanged += (s, e) => PlaceBlobs();
            Loaded += OnLoaded;
        }

        /// <summary>Ustawia plamy na Canvas tak, jak ustawiłby je Grid (bez przycinania).</summary>
        private void PlaceBlobs()
        {
            double w = ActualWidth, h = ActualHeight;
            foreach (var (blob, hAlign, vAlign, m) in _layout)
            {
                double x = hAlign == HorizontalAlignment.Right ? w - blob.Width - m.Right
                    : hAlign == HorizontalAlignment.Center ? (w - blob.Width) / 2 + m.Left - m.Right
                    : m.Left;
                double y = vAlign == VerticalAlignment.Bottom ? h - blob.Height - m.Bottom
                    : vAlign == VerticalAlignment.Center ? (h - blob.Height) / 2 + m.Top - m.Bottom
                    : m.Top;
                Canvas.SetLeft(blob, x);
                Canvas.SetTop(blob, y);
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            PlaceBlobs();
            if (SystemParameters.ClientAreaAnimation) StartAnimations(); // wyłączone efekty animacji w Windows = tło stoi
        }

        private void StartAnimations()
        {
            if (_started) return;
            _started = true;

            var ellipses = Blobs.Children.OfType<Ellipse>().ToList();
            for (int i = 0; i < ellipses.Count; i++)
            {
                var blob = ellipses[i];
                var m = Motion[i % Motion.Length];

                var scale = new ScaleTransform();
                var move = new TranslateTransform();
                blob.RenderTransformOrigin = new Point(0.5, 0.5);
                blob.RenderTransform = new TransformGroup { Children = { scale, move } };

                // Plama jest rysowana raz do pamięci karty graficznej, potem tylko przesuwana – tanio nawet na słabym PC.
                blob.CacheMode = new BitmapCache { RenderAtScale = 0.5 };

                move.BeginAnimation(TranslateTransform.XProperty, Wave(-m.Dx, m.Dx, m.Sx, phase: i * 0.37));
                move.BeginAnimation(TranslateTransform.YProperty, Wave(-m.Dy, m.Dy, m.Sy, phase: i * 0.61));
                var breathe = Wave(1 / m.Scale, m.Scale, m.Ss, phase: i * 0.23);
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, breathe);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, breathe);
            }
        }

        /// <summary>Płynny ruch tam i z powrotem między from a to.</summary>
        private static DoubleAnimation Wave(double from, double to, double seconds, double phase)
        {
            var animation = new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                // Każda plama zaczyna w innym miejscu swojej trasy.
                BeginTime = TimeSpan.FromSeconds(-seconds * phase),
            };
            Timeline.SetDesiredFrameRate(animation, 30); // tło nie potrzebuje 60 klatek
            return animation;
        }
    }
}
