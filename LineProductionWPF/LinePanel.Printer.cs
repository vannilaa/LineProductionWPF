using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Controls.Primitives;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LineProductionWPF
{
    // Box labels: picking the label printer, the Terima Box grid and the Cetak Ulang (reprint) button.
    public partial class LinePanel
    {
        /// <summary>
        /// No label printer chosen yet (first start on this PC): if exactly one printer has 90 × 60 mm paper, use and save it,
        /// so the label printer never has to be the Windows default. With none or several, it stays as it is (Pengaturan).
        /// </summary>
        private void AutoPickLabelPrinter()
        {
            if (!string.IsNullOrEmpty(AppSettings.Current.PrinterName)) return;
            var found = BoxLabelPrinter.FindLabelPrinters();
            if (found.Count != 1) return;
            AppSettings.Current.PrinterName = found[0];
            AppSettings.Save();
            txtStatus.Text = "Printer label box otomatis dipilih: " + found[0] + " (ubah di Pengaturan).";
        }

        /// <summary>
        /// Updates the Terima Box / Pallet grid from a database read. Rebuilt whenever any row differs
        /// (new box, or a changed Status / Jam Terima once those come from the warehouse).
        /// </summary>
        private void SyncTerimaBoxRows(List<ScannedBoxRow> fresh)
        {
            // Printed according to the database (survives a restart, also when printed on another PC) -> "Tercetak".
            // Otherwise this session's result (also covers a print whose database save is still running), else "Belum tercetak".
            string printed = BoxLabelPrinter.Describe(BoxLabelPrinter.PrintResult.Printed);
            foreach (var row in fresh)
            {
                if (row.PrintedInDb)
                {
                    if (row.ReprintCount > 0)
                    {
                        string reason = string.IsNullOrWhiteSpace(row.ReprintReason) ? "" : ": " + row.ReprintReason;
                        row.LabelStatus = $"Cetak ulang #{row.ReprintCount}{reason}";
                    }
                    else
                    {
                        row.LabelStatus = printed;
                    }
                }
                else
                {
                    row.LabelStatus = _labelStatus.TryGetValue(row.BoxSerial, out var st) ? st : "Belum tercetak";
                }
            }

            bool same = fresh.Count == _terimaBoxRows.Count;
            for (int i = 0; same && i < fresh.Count; i++)
                same = fresh[i].SameAs(_terimaBoxRows[i]);
            if (same) return;

            _terimaBoxRows.Clear();
            foreach (var row in fresh)
                _terimaBoxRows.Add(row);
        }

        /// <summary>
        /// A job whose rows are all finished (scanned + written off) but whose last box is still open: the box would
        /// normally close on the last scan, which does not come when the last stickers were written off. Not for Sub Assy.
        /// </summary>
        private KanbanJob? FindJobWithOpenBox() =>
            _jobs.FirstOrDefault(j => !j.IsSubAssy && j.OpenBoxScans > 0 &&
                                      _jobs.Where(x => x.Barcode == j.Barcode).All(x => x.IsComplete));

        private void UpdateTutupBoxButton() =>
            btnTutupBox.Visibility = !_subAssyView && FindJobWithOpenBox() != null ? Visibility.Visible : Visibility.Collapsed;

        private async void btnTutupBox_Click(object sender, RoutedEventArgs e)
        {
            var job = FindJobWithOpenBox();
            var line = _line;
            if (job == null || line == null) return;
            if (_scanBusy || _scanQueue.Count > 0)
            {
                txtStatus.Text = "Tunggu scan yang sedang diproses selesai.";
                return;
            }

            _pickerOpen = true;
            try
            {
                if (MessageBox.Show("Tutup box yang masih terbuka untuk " + job.PartNumber + " (" + job.OpenBoxScans + " item) dan cetak labelnya?",
                        "Tutup Box", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;

                var date = _date;
                string checker = AppSettings.Current.CheckerFor(line.MapCode);
                ScanResult? result = await Task.Run(() =>
                    SchedulerDb.CloseOpenBox(date, line.MapCode, job.Barcode, checker, out string? error) ?? new ScanResult
                    {
                        Outcome = ScanOutcome.Error,
                        Message = error ?? "Gagal menutup box."
                    });
                if (!result.Saved)
                {
                    txtStatus.Text = result.Message;
                    System.Media.SystemSounds.Beep.Play();
                    return;
                }

                _scanVersion++;
                ActivityLog.Add("Box", "Box " + result.BoxSerial + " ditutup manual (" + result.ScansInBox + "/" + job.QtyPerBox + ")" + By(line.MapCode));
                var pending = new PendingScan(line, job, date, "");
                var closed = new List<ClosedBox> { new ClosedBox(result.BoxSerial, result.ScansInBox, result.ScansInBox < job.QtyPerBox || job.IsSparePart) };
                LabelPrintReport labels = await PrintClosedBoxLabels(pending, closed);
                AddTerimaBoxRows(job, closed, labels, checker);
                txtStatus.Text = result.Message + (labels.LabelMissing ? "  —  Label TIDAK tercetak (" + labels.LastStatus + "). Cetak lewat Cetak Ulang." : "");
                _lastRead = DateTime.MinValue;
            }
            finally
            {
                _pickerOpen = false;
                FocusScan();
            }
        }

        private void btnCetakUlang_Click(object sender, RoutedEventArgs e)
        {
            if (_line == null)
            {
                txtStatus.Text = "Pilih line terlebih dahulu.";
                return;
            }

            // The serial starts empty; Up / Down in the serial field steps through the boxes, newest first (like the scan box).
            var recentBoxes = _terimaBoxRows.Select(r => r.BoxSerial).Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
            _pickerOpen = true;
            try
            {
                var dlg = new CetakUlangBoxWindow(_line.MapCode, recentBoxes, _subAssyView) { Owner = Window.GetWindow(this) };
                if (dlg.ShowDialog() == true && dlg.PrintedSerial != null)
                {
                    string ok = BoxLabelPrinter.Describe(BoxLabelPrinter.PrintResult.Printed);
                    _labelStatus[dlg.PrintedSerial] = ok;
                    foreach (var row in _terimaBoxRows)
                        if (string.Equals(row.BoxSerial, dlg.PrintedSerial, StringComparison.OrdinalIgnoreCase))
                            row.LabelStatus = ok;
                    txtStatus.Text = dlg.LogError == null
                        ? "Label box " + dlg.PrintedSerial + " berhasil dicetak."
                        : "Label box " + dlg.PrintedSerial + " tercetak, tapi riwayat cetak gagal disimpan: " + dlg.LogError;
                    _lastRead = DateTime.MinValue;   // re-read the grid (print_count changed)
                }
            }
            finally
            {
                _pickerOpen = false;
                FocusScan();
            }
        }
    }
}
