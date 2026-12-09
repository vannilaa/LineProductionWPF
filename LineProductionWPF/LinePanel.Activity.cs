using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace LineProductionWPF
{
    // "Log Activity" tab: newest line at the bottom; the list follows the bottom unless the user scrolled up.
    public partial class LinePanel
    {
        private ScrollViewer? _activityScroll;
        private bool _activityAtBottom = true;

        private void InitActivityLog()
        {
            ActivityLog.LoadToday();
            dgvActivity.ItemsSource = ActivityLog.Entries;
            ActivityLog.Entries.CollectionChanged += ActivityEntries_CollectionChanged;
            dgvActivity.Loaded += (s, e) => HookActivityScroll();
            tabActivity.GotFocus += (s, e) => { if (_activityAtBottom) ScrollActivityToEnd(); };
        }

        private void HookActivityScroll()
        {
            if (_activityScroll != null) return;
            _activityScroll = FindChild<ScrollViewer>(dgvActivity);
            if (_activityScroll == null) return;
            _activityScroll.ScrollChanged += (s, e) =>
            {
                // only a change the user made (not new rows arriving) decides whether we keep following the bottom
                if (e.ExtentHeightChange == 0)
                    _activityAtBottom = _activityScroll.VerticalOffset >= _activityScroll.ScrollableHeight - 1;
            };
            ScrollActivityToEnd();
        }

        private void ActivityEntries_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (_activityAtBottom) ScrollActivityToEnd();
        }

        private void ScrollActivityToEnd()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ActivityLog.Entries.Count == 0) return;
                if (_activityScroll != null) _activityScroll.ScrollToEnd();
                else dgvActivity.ScrollIntoView(ActivityLog.Entries[ActivityLog.Entries.Count - 1]);
            }), DispatcherPriority.Background);
        }

        private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if (child is T found) return found;
                T? deeper = FindChild<T>(child);
                if (deeper != null) return deeper;
            }
            return null;
        }

        // " oleh Fachri" for the Log Activity tab: today's Checker of the line on screen
        private string By() => By(_line?.MapCode);
        private string By(string? lineId)
        {
            string checker = lineId != null ? AppSettings.Current.CheckerFor(lineId) : "";
            return " oleh " + (checker.Length > 0 ? checker : "(" + AppSettings.RoleName(_subAssyView) + " belum diisi)") + LineTag();
        }

        // " [LOCKING CLUTCH #02]": the Log Activity is shared by all panels of a container, so each entry names its line
        private string LineTag() => _containerMode && _line != null ? " [" + _line.Name + "]" : "";

        private static string JobText(KanbanJob job) =>
            job.PartNumber + " " + job.Model + " " + job.PosisiPart + " (baris " + job.Urutan + ")";
    }
}
