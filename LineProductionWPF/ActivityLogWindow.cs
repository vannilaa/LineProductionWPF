using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace LineProductionWPF
{
    /// <summary>The shared Log Activity of this PC (all panels of the container), opened from the button under the scan box.</summary>
    public sealed class ActivityLogWindow : Window
    {
        public ActivityLogWindow()
        {
            Title = "Log Activity";
            Width = 1100;
            Height = 660;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            var grid = new DataGrid
            {
                AutoGenerateColumns = false,
                IsReadOnly = true,
                CanUserAddRows = false,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                GridLinesVisibility = DataGridGridLinesVisibility.None,
                FontSize = 16,
                MinRowHeight = 28,
                ItemsSource = ActivityLog.Entries
            };
            grid.Columns.Add(new DataGridTextColumn { Header = "Jam", Binding = new System.Windows.Data.Binding(nameof(ActivityEntry.TimeText)), Width = 90 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Jenis", Binding = new System.Windows.Data.Binding(nameof(ActivityEntry.Kind)), Width = 110 });
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = "Keterangan",
                Binding = new System.Windows.Data.Binding(nameof(ActivityEntry.Message)),
                Width = new DataGridLength(1, DataGridLengthUnitType.Star),
                ElementStyle = new Style(typeof(TextBlock)) { Setters = { new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap) } }
            });
            Content = grid;

            // newest entry at the bottom: open there
            Loaded += (s, e) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ActivityLog.Entries.Count > 0) grid.ScrollIntoView(ActivityLog.Entries[ActivityLog.Entries.Count - 1]);
            }), DispatcherPriority.Background);
        }
    }
}
