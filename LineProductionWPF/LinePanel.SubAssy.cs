using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace LineProductionWPF
{
    // Sub Assy view: the same window with a minimal layout while a Sub Assy schedule is on screen. No KPI row, scan list
    // or footer; the scan panel shows two box cards with the scan box under them. The tabs are the same.
    public partial class LinePanel
    {
        private bool _subAssyView;
        private bool _hasPosisiPart;   // the current job has a posisi or a part: otherwise that header column is left out

        private DataGridLength[]? _boxColumnWidths;   // the XAML widths of the Terima Box columns

        private void ApplySubAssyView(bool subAssy)
        {
            if (subAssy == _subAssyView) return;
            _subAssyView = subAssy;

            string codeHeader = subAssy ? "Item Code" : "Part Number";
            colHourlyPart.Header = codeHeader;
            colSchedulePart.Header = codeHeader;
            colBoxPart.Header = codeHeader;
            tabTerima.Header = subAssy ? "Terima Rak" : "Terima Box / Pallet";
            colBoxChecker.Header = AppSettings.RoleName(subAssy);
            colScheduleItemName.Visibility = subAssy ? Visibility.Visible : Visibility.Collapsed;
            txtScanTitle.Text = subAssy ? "SCAN ITEM CODE" : "SCAN BARCODE/QR";

            Visibility normal = subAssy ? Visibility.Collapsed : Visibility.Visible;
            Visibility minimal = subAssy ? Visibility.Visible : Visibility.Collapsed;
            foreach (UIElement element in new UIElement[] { gridKpi, bdFooter, bdScanCount, lstScans, bdBoxCount, bdTrialLegend, txtTrialLegend, btnPause })
                element.Visibility = normal;
            foreach (UIElement element in new UIElement[] { gridSubCards, txtStatusSub, bdOperator, btnSettingsSub, btnKeluarSub, btnContainer })
                element.Visibility = minimal;

            if (IsSecondary) btnKeluarSub.Visibility = btnContainer.Visibility = Visibility.Collapsed;   // the container host header has them
            // Terima Rak: the empty Model and Posisi + Part columns would only crowd the table
            colBoxModel.Visibility = colBoxPosisi.Visibility = subAssy ? Visibility.Collapsed : Visibility.Visible;
            // Terima Rak: fixed column widths, so a narrow panel always gets a horizontal scrollbar (star widths did not),
            // and no legend under the table, which leaves the room for that scrollbar
            _boxColumnWidths ??= dgvTerimaBox.Columns.Select(c => c.Width).ToArray();
            for (int i = 0; i < _boxColumnWidths.Length; i++)
            {
                DataGridColumn column = dgvTerimaBox.Columns[i];
                column.Width = subAssy ? new DataGridLength(column.MinWidth) : _boxColumnWidths[i];
            }
            pnlBoxLegend.Visibility = subAssy ? Visibility.Collapsed : Visibility.Visible;
            // Sub Assy has no Tampilan Web tab; leave it first if it is the open one
            if (subAssy && ReferenceEquals(tabMain.SelectedItem, tabWeb)) tabMain.SelectedIndex = 0;
            tabWeb.Visibility = subAssy ? Visibility.Collapsed : Visibility.Visible;
            if (subAssy && _tracker.IsPaused)
            {
                // Sub Assy has no pace counter and no Jeda button: a pause left over from another line must not stop it
                _tracker.Resume(DateTime.Now);
                UpdatePauseButton();
            }

            // Scan box: on top for normal products, at the bottom (under the cards) for Sub Assy.
            Grid.SetRow(txtScanTitle, subAssy ? 8 : 0);
            Grid.SetRow(txtScan, subAssy ? 9 : 1);
            Grid.SetRow(scanBanner, subAssy ? 10 : 2);
            Grid.SetRow(txtScanPerBox, subAssy ? 7 : 5);   // name of the last box
            txtScan.Height = subAssy ? 36 : 24;
            txtScan.FontSize = subAssy ? 18 : SystemFonts.MessageFontSize;
            colScan.Width = new GridLength(subAssy ? 300 : 200);
            ApplySubAssyHeader(subAssy);
        }

        // An empty WPF DataGrid has no horizontal scrollbar: only the rows give it a width to scroll. So the rows area gets
        // the width of the columns as its minimum (needs CanContentScroll="False", set in the XAML).
        private void dgvTerimaBox_LayoutUpdated(object? sender, EventArgs e)
        {
            if (FindDescendant<DataGridRowsPresenter>(dgvTerimaBox) is not { } rows || VisualTreeHelper.GetParent(rows) is not ItemsPresenter area) return;
            double width = _subAssyView ? dgvTerimaBox.Columns.Where(c => c.Visibility == Visibility.Visible).Sum(c => c.ActualWidth) : 0;
            if (Math.Abs(area.MinWidth - width) > 0.5) area.MinWidth = width;
        }

        private static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if ((child as T ?? FindDescendant<T>(child)) is { } found) return found;
            }
            return null;
        }

        private void btnContainer_Click(object sender, RoutedEventArgs e) => ContainerRequested?.Invoke();
        /// <summary>Asks the app to close (the KELUAR of the container host header).</summary>
        public void RequestExit() => btnKeluar_Click(this, new RoutedEventArgs());

        // Sub Assy has two more header items (Pengaturan, KELUAR, checker), so the line name is smaller and wraps sooner.
        private void ApplySubAssyHeader(bool subAssy)
        {
            NomorLine.FontSize = subAssy ? 24 : 36;
            NomorLine.MaxWidth = subAssy ? 180 : 340;
            bdNomorLine.Padding = subAssy ? new Thickness(12, 6, 12, 6) : new Thickness(16, 8, 16, 8);
            // Sub Assy: the six buttons form two rows side by side, the date and clock go to the far right.
            Grid.SetColumn(pnlExit, subAssy ? 6 : 7);
            Grid.SetColumn(pnlClock, subAssy ? 7 : 6);
            // Sub Assy: Cetak Ulang, Catatan/Kendala and Pengaturan as a row of icon buttons, the operator beside them
            Move(btnCatatan, subAssy ? pnlCol4 : pnlCol5, 1);
            Move(btnSettingsSub, subAssy ? pnlCol4 : pnlCol5, 2);
            pnlCol4.Orientation = subAssy ? Orientation.Horizontal : Orientation.Vertical;
            IconButton(btnCetakUlang, subAssy, "\uE749", "Cetak Ulang", "Cetak Ulang");              // printer
            IconButton(btnCatatan, subAssy, "\uE70F", "Catatan/Kendala", "Catatan/Kendala");         // pencil
            IconButton(btnSettingsSub, subAssy, "\uE713", "\u2699 Pengaturan", "Pengaturan");        // gear
            // past hours below target: soft red, so the table does not compete with real warnings
            Resources["ShortBadgeBack"] = new SolidColorBrush(subAssy ? Color.FromRgb(0xFE, 0xE2, 0xE2) : Color.FromRgb(0xDC, 0x26, 0x26));
            Resources["ShortBadgeText"] = new SolidColorBrush(subAssy ? Color.FromRgb(0x99, 0x1B, 0x1B) : Colors.White);
        }

        // Icon only (the name is in the tooltip), or back to the normal text button.
        private static void IconButton(Button button, bool icon, string glyph, string text, string name)
        {
            button.Content = icon ? glyph : text;
            button.ToolTip = icon ? name : null;
            if (icon)
            {
                button.FontFamily = new FontFamily("Segoe MDL2 Assets");
                button.FontSize = 18;
                button.Width = 40;
            }
            else
            {
                button.ClearValue(Control.FontFamilyProperty);
                button.ClearValue(Control.FontSizeProperty);
                button.ClearValue(FrameworkElement.WidthProperty);
            }
        }

        private static void Move(Button button, Panel target, int index)
        {
            if (button.Parent == target) return;
            (button.Parent as Panel)?.Children.Remove(button);
            target.Children.Insert(Math.Min(index, target.Children.Count), button);
        }

        /// <summary>
        /// Widths of the three info columns (item code, posisi / part, customer or item name). In the Sub Assy view they
        /// share only the space the line name, buttons, clock and KELUAR leave, so those are never pushed off screen.
        /// </summary>
        private void SizeHeaderColumns()
        {
            bool hasJob = _current != null;
            // no job: the long "TIDAK ADA JADWAL HARI INI" title needs the room of the posisi / customer columns
            colCode.Width = _subAssyView ? new GridLength(1.4, GridUnitType.Star) : GridLength.Auto;
            colPosisi.Width = !_hasPosisiPart ? new GridLength(0)
                : _subAssyView ? new GridLength(0.8, GridUnitType.Star) : new GridLength(150);
            colCustomer.MinWidth = !hasJob || _subAssyView ? 0 : 170;
        }

        /// <summary>
        /// The Sub Assy box card, in boxes: the current job (schedule row) and the whole day. A row's actual boxes come from
        /// the pieces counted for that row, so rows with the same item code are not counted twice; a part-filled last box is one.
        /// Colour: green = the job is finished (title SELESAI when every job of the day is), red = it runs late (the same
        /// "Selisih" as the table), blue = on its way.
        /// </summary>
        private void UpdateSubAssyCards()
        {
            static int DoneBoxes(KanbanJob job) => job.QtyPerBox > 0 ? (job.Discan + job.QtyPerBox - 1) / job.QtyPerBox : 0;

            int required = _current?.BoxesRequired ?? 0;
            int done = _current == null ? 0 : DoneBoxes(_current);
            txtSubTargetJob.Text = required.ToString(CultureInfo.InvariantCulture);
            txtSubTargetDay.Text = _jobs.Sum(j => j.BoxesRequired).ToString(CultureInfo.InvariantCulture);
            txtSubActualJob.Text = done.ToString(CultureInfo.InvariantCulture);
            txtSubActualDay.Text = _jobs.Sum(DoneBoxes).ToString(CultureInfo.InvariantCulture);
            barSubBox.Value = required > 0 ? Math.Min(1.0, done / (double)required) : 0;

            bool allDone = _jobs.Count > 0 && _jobs.All(j => j.IsComplete);
            bool jobDone = _current != null && (_current.IsComplete || (required > 0 && done >= required));
            bool late = !jobDone && (_current?.DiffMinutes ?? 0) > 0;
            string color = jobDone || allDone ? "#16A34A" : late ? "#DC2626" : "#0800FF";
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            bdSubTitle.Background = brush;
            txtSubActualJob.Foreground = brush;
            barSubBox.Foreground = brush;
            txtSubTitle.Text = allDone ? "SELESAI" : jobDone ? "JOB SELESAI" : late ? "TERLAMBAT" : "BOX  ACTUAL / TARGET";
        }
    }
}
