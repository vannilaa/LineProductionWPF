using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace LineProductionWPF
{
    /// <summary>
    /// A button that shows a time (HH:mm). Clicking it opens <see cref="TimeFieldDialog"/>: two scroll wheels (hour, minute),
    /// like the Mulai picker in the table, so nothing has to be typed.
    /// COPY of DailyScheduler TimeField.cs (Pengaturan Jam Kerja); used here for Jam kejadian in LineNoteEditWindow. Keep both the same.
    /// </summary>
    internal sealed class TimeField : Button
    {
        private TimeSpan _value;

        public event EventHandler? ValueChanged;

        public TimeSpan Value
        {
            get { return _value; }
            set
            {
                _value = new TimeSpan(value.Hours, value.Minutes, 0);
                Content = _value.ToString(@"hh\:mm");
            }
        }

        public TimeField(TimeSpan value)
        {
            Value = value;
            Width = 80;
            Height = 32;
            FontSize = 16;
            FontWeight = FontWeights.SemiBold;
            Cursor = Cursors.Hand;
            ToolTip = "Klik lalu gulir untuk memilih jam";
        }

        protected override void OnClick()
        {
            base.OnClick();
            Point topLeft = PointToScreen(new Point(0, 0));
            Point bottomRight = PointToScreen(new Point(ActualWidth, ActualHeight));
            PresentationSource? source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget != null)
            {
                Matrix m = source.CompositionTarget.TransformFromDevice;
                topLeft = m.Transform(topLeft);
                bottomRight = m.Transform(bottomRight);
            }

            var dialog = new TimeFieldDialog(_value, new Rect(topLeft, bottomRight)) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() == true && dialog.Picked != _value)
            {
                Value = dialog.Picked;
                ValueChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>The small window under a <see cref="TimeField"/>: hour and minute wheels with OK. Closes on a click elsewhere.</summary>
    internal sealed class TimeFieldDialog : Window
    {
        private const int CoarseMinutes = 5;

        private readonly Rect _anchor;
        private readonly TimeWheel _hourWheel = new TimeWheel();
        private readonly TimeWheel _minuteWheel = new TimeWheel();
        private bool _done;

        public TimeSpan Picked { get; private set; }

        public TimeFieldDialog(TimeSpan current, Rect anchor)
        {
            _anchor = anchor;
            Picked = current;

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = anchor.Left;
            Top = anchor.Bottom;
            Opacity = 0;
            Background = Brushes.White;
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x9A, 0xA5, 0xB1));
            BorderThickness = new Thickness(1);

            var panel = new StackPanel { Width = 190, Margin = new Thickness(12) };

            var wheels = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 4) };
            wheels.Children.Add(_hourWheel);
            wheels.Children.Add(new TextBlock { Text = ":", FontSize = 24, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 3) });
            wheels.Children.Add(_minuteWheel);
            panel.Children.Add(wheels);

            panel.Children.Add(new TextBlock
            {
                Text = "Gulir untuk memilih · Shift + gulir = per 1 menit",
                FontSize = 10,
                Foreground = Brushes.Gray,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center
            });

            var ok = new Button { Content = "OK", Height = 32, Margin = new Thickness(0, 10, 0, 0), FontWeight = FontWeights.SemiBold, IsDefault = true };
            ok.Click += delegate
            {
                if (_done) return;
                _done = true;
                Picked = new TimeSpan(_hourWheel.Value, _minuteWheel.Value, 0);
                DialogResult = true;
            };
            panel.Children.Add(ok);
            Content = panel;

            _hourWheel.Step = delegate (int hour, bool forward, bool fine)
            {
                int h = hour + (forward ? 1 : -1);
                return h >= 0 && h < 24 ? h : (int?)null;
            };
            _minuteWheel.Step = delegate (int minute, bool forward, bool fine)
            {
                int m;
                if (fine) m = minute + (forward ? 1 : -1);
                else if (forward) m = (minute / CoarseMinutes + 1) * CoarseMinutes;
                else m = minute % CoarseMinutes == 0 ? minute - CoarseMinutes : minute / CoarseMinutes * CoarseMinutes;
                return m >= 0 && m < 60 ? m : (int?)null;
            };

            _hourWheel.Value = current.Hours;
            _minuteWheel.Value = current.Minutes;

            Loaded += OnLoaded;
            Deactivated += delegate { CloseWithoutChoice(); };
            PreviewKeyDown += delegate (object s, KeyEventArgs e) { if (e.Key == Key.Escape) CloseWithoutChoice(); };
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Rect area = SystemParameters.WorkArea;
            double left = _anchor.Left + (_anchor.Width - ActualWidth) / 2;
            double top = _anchor.Bottom + 2;
            if (top + ActualHeight > area.Bottom) top = _anchor.Top - ActualHeight - 2;
            Left = Math.Max(area.Left, Math.Min(left, area.Right - ActualWidth));
            Top = Math.Max(area.Top, top);
            Opacity = 1;
            Activate();
        }

        private void CloseWithoutChoice()
        {
            if (_done) return;
            _done = true;
            Close();
        }
    }
}
