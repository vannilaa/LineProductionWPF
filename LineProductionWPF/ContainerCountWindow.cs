using System.Windows;
using System.Windows.Controls;

namespace LineProductionWPF
{
    /// <summary>
    /// "Tampilkan berapa line?": the Container asks how many Sub Assy lines go on one screen. Only the numbers whose cells
    /// stay big enough on this screen are offered (see <see cref="DashboardProduksiELRWindow.CellsFor"/>).
    /// </summary>
    public sealed class ContainerCountWindow : Window
    {
        /// <summary>The chosen number of lines; 0 = cancelled.</summary>
        public int Chosen { get; private set; }

        public ContainerCountWindow(IEnumerable<int> offered, int current)
        {
            Title = "Container";
            Width = 460;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            var root = new StackPanel { Margin = new Thickness(18) };
            root.Children.Add(new TextBlock { Text = "Tampilkan berapa line?", FontSize = 20, FontWeight = FontWeights.Bold });
            root.Children.Add(new TextBlock
            {
                Text = "Line pertama tetap line ini. Line lainnya dipilih di kotak masing-masing.",
                Foreground = System.Windows.Media.Brushes.DimGray,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 12)
            });

            var row = new WrapPanel();
            foreach (int count in offered)
            {
                int chosen = count;
                var button = new Button
                {
                    Content = count == 1 ? "1 line" : count + " line",
                    FontSize = 22,
                    FontWeight = count == current ? FontWeights.Bold : FontWeights.Normal,
                    Width = 96,
                    Height = 56,
                    Margin = new Thickness(0, 0, 8, 8)
                };
                button.Click += (s, e) => { Chosen = chosen; DialogResult = true; };
                row.Children.Add(button);
            }
            root.Children.Add(row);

            var cancel = new Button { Content = "Batal", IsCancel = true, Padding = new Thickness(18, 4, 18, 4), HorizontalAlignment = HorizontalAlignment.Right };
            root.Children.Add(cancel);
            Content = root;
        }
    }
}
