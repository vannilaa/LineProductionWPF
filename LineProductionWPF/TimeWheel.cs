using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace LineProductionWPF
{
    /// <summary>
    /// A small scroll wheel for one number (an hour or a minute): five rows, the middle one is the choice, the rows above
    /// and below are its neighbours, fading out. Scroll the mouse wheel (down = later), or click a neighbour.
    /// What a "step" is, and where the list ends, is decided by <see cref="Step"/>, so the wheel never shows a value
    /// that may not be picked (nothing before the time the job was added).
    /// </summary>
    // COPY of DailyScheduler TimeWheel.cs (used by TimeField). Keep both the same.
    internal sealed class TimeWheel : Border
    {
        private const double RowHeight = 30;
        private static readonly double[] RowOpacity = { 0.25, 0.55, 1.0, 0.55, 0.25 };
        private static readonly double[] RowSize = { 14, 16, 24, 16, 14 };

        private static Brush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private static readonly Brush BandBrush = Frozen(0xDC, 0xEB, 0xFA);
        private static readonly Brush CenterInk = Frozen(0x15, 0x4B, 0x70);
        private static readonly Brush SideInk = Frozen(0x1F, 0x29, 0x33);

        private readonly TextBlock[] _labels = new TextBlock[5];
        private readonly int?[] _values = new int?[5];
        private int _value;

        /// <summary>(current value, forward?, fine? [Shift held]) gives the next / previous value, or null at the end.</summary>
        public Func<int, bool, bool, int?>? Step { get; set; }

        /// <summary>Raised when the user moved the wheel (not when Value is set from code).</summary>
        public event EventHandler? ValueChanged;

        public int Value
        {
            get { return _value; }
            set
            {
                _value = value;
                Refresh();
            }
        }

        public TimeWheel()
        {
            Width = 64;
            Height = RowHeight * 5;
            Background = Brushes.Transparent;   // so the whole wheel catches the mouse wheel
            ClipToBounds = true;

            var host = new Grid();
            host.Children.Add(new Border
            {
                Height = RowHeight,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, RowHeight * 2, 0, 0),
                CornerRadius = new CornerRadius(8),
                Background = BandBrush,
                IsHitTestVisible = false
            });

            var rows = new StackPanel();
            for (int i = 0; i < 5; i++)
            {
                int slot = i;
                var label = new TextBlock
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = RowOpacity[i],
                    FontSize = RowSize[i],
                    FontWeight = i == 2 ? FontWeights.Bold : FontWeights.Normal,
                    Foreground = i == 2 ? CenterInk : SideInk
                };
                _labels[i] = label;

                var row = new Border { Height = RowHeight, Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = label };
                row.MouseLeftButtonUp += delegate { Pick(slot); };
                rows.Children.Add(row);
            }
            host.Children.Add(rows);
            Child = host;

            Refresh();
        }

        private int? Neighbour(int? value, bool forward)
        {
            if (!value.HasValue || Step == null) return null;
            return Step(value.Value, forward, false);
        }

        private void Refresh()
        {
            _values[2] = _value;
            for (int i = 3; i < 5; i++) _values[i] = Neighbour(_values[i - 1], true);
            for (int i = 1; i >= 0; i--) _values[i] = Neighbour(_values[i + 1], false);

            for (int i = 0; i < 5; i++)
                _labels[i].Text = _values[i].HasValue ? _values[i].Value.ToString("00", CultureInfo.InvariantCulture) : string.Empty;
        }

        private void Pick(int slot)
        {
            if (slot == 2 || !_values[slot].HasValue) return;

            _value = _values[slot].Value;
            Refresh();
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            e.Handled = true;   // never scroll the grid behind the popup

            bool fine = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            int? next = Step == null ? null : Step(_value, e.Delta < 0, fine);
            if (!next.HasValue) return;

            _value = next.Value;
            Refresh();
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
