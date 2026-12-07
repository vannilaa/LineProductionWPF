using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace LineProductionWPF
{
    // Sub Assy view: the same window with a minimal layout while a Sub Assy schedule is on screen. No KPI row, scan list
    // or footer; the scan panel shows two box cards with the scan box under them. The tabs are the same.
    public partial class LinePanel
    {
        private bool _subAssyView;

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
            foreach (UIElement element in new UIElement[] { gridKpi, bdFooter, bdScanCount, lstScans, bdBoxCount, bdTrialLegend, txtTrialLegend })
                element.Visibility = normal;
            foreach (UIElement element in new UIElement[] { gridSubCards, txtStatusSub, txtOperator, btnSettingsSub, btnKeluarSub, btnContainer })
                element.Visibility = minimal;

            if (IsSecondary) btnKeluarSub.Visibility = btnContainer.Visibility = Visibility.Collapsed;   // only the main panel closes the app / sets the layout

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

        private void btnContainer_Click(object sender, RoutedEventArgs e) => ContainerRequested?.Invoke();

        // Sub Assy has two more header items (Pengaturan, KELUAR, checker), so the line name is smaller and wraps sooner.
        private void ApplySubAssyHeader(bool subAssy)
        {
            NomorLine.FontSize = subAssy ? 24 : 36;
            NomorLine.MaxWidth = subAssy ? 180 : 340;
            bdNomorLine.Padding = subAssy ? new Thickness(12, 6, 12, 6) : new Thickness(16, 8, 16, 8);
            // Sub Assy: the six buttons form two rows side by side, the date and clock go to the far right.
            Grid.SetColumn(pnlExit, subAssy ? 6 : 7);
            Grid.SetColumn(pnlClock, subAssy ? 7 : 6);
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
            colPosisi.Width = !hasJob ? new GridLength(0)
                : _subAssyView ? new GridLength(0.8, GridUnitType.Star) : new GridLength(150);
            colCustomer.MinWidth = !hasJob || _subAssyView ? 0 : 170;
        }

        /// <summary>
        /// The two Sub Assy cards, in boxes: the current job (schedule row) and the whole day. A row's actual boxes come from
        /// the pieces counted for that row, so rows with the same item code are not counted twice; a part-filled last box is one.
        /// </summary>
        private void UpdateSubAssyCards()
        {
            static int DoneBoxes(KanbanJob job) => job.QtyPerBox > 0 ? (job.Discan + job.QtyPerBox - 1) / job.QtyPerBox : 0;

            txtSubTargetJob.Text = (_current?.BoxesRequired ?? 0).ToString(CultureInfo.InvariantCulture);
            txtSubTargetDay.Text = _jobs.Sum(j => j.BoxesRequired).ToString(CultureInfo.InvariantCulture);
            txtSubActualJob.Text = (_current == null ? 0 : DoneBoxes(_current)).ToString(CultureInfo.InvariantCulture);
            txtSubActualDay.Text = _jobs.Sum(DoneBoxes).ToString(CultureInfo.InvariantCulture);
        }
    }
}
