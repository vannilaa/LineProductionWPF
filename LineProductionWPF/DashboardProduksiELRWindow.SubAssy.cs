using System.Windows;

namespace LineProductionWPF
{
    // Sub Assy view: the same window, with its own headings while a Sub Assy schedule is on screen.
    public partial class DashboardProduksiELRWindow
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
            colScheduleItemName.Visibility = subAssy ? Visibility.Visible : Visibility.Collapsed;
            txtScanTitle.Text = subAssy ? "SCAN ITEM CODE" : "SCAN BARCODE/QR";
        }
    }
}
