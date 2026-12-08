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
    // Scan panel: typing / scanning codes, the save queue, the popup and the box counters.
    public partial class LinePanel
    {
        // ---------- scanning ----------
        private void txtScan_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Up)
            {
                if (_scanHistory.Count == 0) return;
                if (_scanHistoryPosition == _scanHistory.Count)
                    _scanHistoryDraft = txtScan.Text;
                if (_scanHistoryPosition > 0)
                {
                    _scanHistoryPosition--;
                    ShowScanHistoryItem(_scanHistory[_scanHistoryPosition]);
                }
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Down && _scanHistoryPosition < _scanHistory.Count)
            {
                _scanHistoryPosition++;
                ShowScanHistoryItem(_scanHistoryPosition == _scanHistory.Count
                    ? _scanHistoryDraft
                    : _scanHistory[_scanHistoryPosition]);
                e.Handled = true;
                return;
            }

            if (e.Key != Key.Enter) return;

            string code = txtScan.Text.Trim();
            txtScan.Clear();
            _scanHistoryPosition = _scanHistory.Count;
            _scanHistoryDraft = "";
            if (code.Length > 0) ProcessScan(code);
        }

        // ---------- ESP push button (Sub Assy only) ----------
        private const double ButtonRepeatSeconds = 1.5;   // a second press within this time is ignored
        private int? _lastPressSequence;
        private DateTime _lastPressAt = DateTime.MinValue;

        /// <summary>
        /// The ESP button of this panel's slot was pressed (the host maps BTN_1, BTN_2, ... to the panels). A press = the same as
        /// scanning the item code of the line's first unfinished job (_current): one box is saved and its label prints. A resent
        /// press (same counter) or a press within <see cref="ButtonRepeatSeconds"/> of the last one is ignored, because every
        /// press creates a box.
        /// </summary>
        public void PressButton(int? sequence)
        {
            if (!_subAssyView || _current == null || _line == null) return;   // normal lines never react to the ESP buttons

            DateTime now = DateTime.Now;
            if ((sequence.HasValue && sequence == _lastPressSequence) || (now - _lastPressAt).TotalSeconds < ButtonRepeatSeconds)
            {
                ActivityLog.Add("Info", "Tombol diabaikan (tekan ulang terlalu cepat)" + By());
                ReportScan(false, "Tombol diabaikan (tekan ulang terlalu cepat)");
                return;
            }
            _lastPressSequence = sequence;
            _lastPressAt = now;

            ActivityLog.Add("Info", "Tombol ditekan" + By());
            ProcessScan(_current.Barcode);
        }

        private void ShowScanHistoryItem(string code)
        {
            txtScan.Text = code;
            txtScan.CaretIndex = txtScan.Text.Length;
        }

        // Every scanned QR serial is saved against the job that was active when it was scanned.
        // Scans are queued so they are saved in order and the panel never shows an older result after a newer one.
        private void ProcessScan(string code)
        {
            code = code.Trim();
            if (code.Length == 0 || _current == null || _line == null) return;

            // Sub Assy: "[map_code];[item_code]". The line must be this one; the rest of the scan path sees the item code only.
            if (_current.IsSubAssy && SchedulerDb.TryParseLineScan(code, out string scanLine, out string scanItem))
            {
                if (!string.Equals(scanLine, _line.MapCode, StringComparison.OrdinalIgnoreCase))
                {
                    // operators know line names, not map codes: look the name up (the code itself if it is unknown or the read fails)
                    string otherName = scanLine;
                    try { otherName = SchedulerDb.LoadLines().FirstOrDefault(l => string.Equals(l.MapCode, scanLine, StringComparison.OrdinalIgnoreCase))?.Name ?? scanLine; }
                    catch (Exception ex) { AppLog.Error("Scan: line name", ex); }
                    string message = "PERINGATAN: kode ini untuk line " + otherName + ", bukan line " + _line.Name + ".";
                    txtStatus.Text = message;
                    ActivityLog.Add("Ditolak", code + ": " + message + By(_line.MapCode));
                    ShowScanPopup(message, code, ScanOutcome.WrongJob);
                    System.Media.SystemSounds.Beep.Play();
                    return;
                }
                code = scanItem;
            }

            _scanQueue.Enqueue(new PendingScan(_line, _current, _date, code));
            if (!_scanBusy) _ = DrainScanQueue();
        }

        private async Task DrainScanQueue()
        {
            _scanBusy = true;
            try
            {
                while (_scanQueue.Count > 0)
                    await SaveScan(_scanQueue.Dequeue());
            }
            finally
            {
                _scanBusy = false;
            }
        }

        // The jobs list is replaced by every database read, so the job is matched by value, not by reference.
        private bool IsActive(PendingScan p) =>
            ReferenceEquals(p.Line, _line) && p.Date == _date && _current != null &&
            _current.Urutan == p.Job.Urutan && _current.Barcode == p.Job.Barcode;

        private async Task SaveScan(PendingScan p)
        {
            // Manual entry "[model];[partnumber];[barcode]" (no stickers printed): the same text is entered for every SAP pack.
            bool manual = SchedulerDb.TryParseManualEntry(p.Code, out string mModel, out string mPart, out string mBarcode);
            // A Sub Assy job is scanned with its item code, once per pack. A pack code (manual or Sub Assy) may repeat.
            bool subAssy = p.Job.IsSubAssy;
            bool pack = manual || subAssy;
            if (!pack && IsActive(p) && _allScanned.Contains(p.Code))
            {
                const string warning = "Item ini sudah discan pada sesi ini.";
                txtStatus.Text = "PERINGATAN: " + warning;
                ActivityLog.Add("Peringatan", warning + " " + p.Code + By(p.Line.MapCode));
                ShowScanPopup(warning, p.Code, ScanOutcome.AlreadyScanned);
                System.Media.SystemSounds.Beep.Play();
                return;
            }

            try
            {
                txtStatus.Text = "Menyimpan scan...";
                // SAME BARCODE IN MORE THAN ONE ROW: the scan is checked against this row's sticker range, while the box
                // (and the planned total that closes the last spare-part box) belongs to the whole barcode.
                string checkerOnDuty = AppSettings.Current.CheckerFor(p.Line.MapCode);
                ScanResult result = await Task.Run(() => subAssy
                    ? SchedulerDb.RecordSubAssyScan(p.Date, p.Line.MapCode, p.Job.Barcode, p.Code, p.Job.QtyPerBox,
                        p.Job.BarcodeTotalJumlah, p.Job.FirstNo, p.Job.LastNo, p.Job.Jumlah, checkerOnDuty, p.Job.IsSparePart)
                    : manual
                    ? SchedulerDb.RecordManualScan(p.Date, p.Line.MapCode, p.Job.Barcode, mModel, mPart, mBarcode, p.Job.QtyPerBox,
                        p.Job.BarcodeTotalJumlah, p.Job.FirstNo, p.Job.LastNo, p.Job.Jumlah, checkerOnDuty, p.Job.IsSparePart)
                    : SchedulerDb.RecordStickerScan(p.Date, p.Line.MapCode, p.Job.Barcode, p.Code, p.Job.QtyPerBox,
                        p.Job.BarcodeTotalJumlah, p.Job.FirstNo, p.Job.LastNo, p.Job.Jumlah, checkerOnDuty, p.Job.IsSparePart));

                if (!result.Saved)
                {
                    ActivityLog.Add("Ditolak", p.Code + ": " + result.Message + By(p.Line.MapCode));
                    txtStatus.Text = result.Message;
                    ShowScanPopup(result.Message, p.Code, result.Outcome);
                    System.Media.SystemSounds.Beep.Play();
                    return;
                }

                _scanVersion++;
                ActivityLog.Add("Scan", (pack ? (manual ? "Manual " : "Sub Assy ") + p.Code + " x" + result.ItemsSaved : p.Code) + " -> " + p.Job.PartNumber + " box " + result.BoxSerial + " oleh " + (checkerOnDuty.Length > 0 ? checkerOnDuty : "(" + AppSettings.RoleName(_subAssyView) + " belum diisi)") + LineTag());
                _lastRead = DateTime.MinValue;   // refresh the actual production count right away

                // A box was just closed in the database: print its label now, even if the operator switched job
                // meanwhile (otherwise a closed box would be left without a label). Auto-print never shows a popup;
                // a skipped/failed print is shown in the Label column so it can be printed from Cetak Ulang.
                string? autoPrintStatus = null;
                bool labelMissing = false;
                string? printLogError = null;
                IReadOnlyList<string> closedBoxes = result.ClosedBoxSerials
                    ?? (result.ScansInOpenBox == 0 && result.CompletedBoxes > 0 ? new[] { result.BoxSerial } : Array.Empty<string>());
                var closedLabelStatus = new Dictionary<string, string>();
                foreach (string closedSerial in closedBoxes)
                {
                    if (string.IsNullOrEmpty(closedSerial) || !p.Job.CetakBox) continue;
                    string checker = AppSettings.Current.CheckerFor(p.Line.MapCode);
                    var printResult = BoxLabelPrinter.Print(
                        customer: p.Job.Customer,
                        model: p.Job.Model,
                        jobNo: p.Job.JobNo,
                        // No part number on the product: the barcode, same as Cetak Ulang (LoadBoxForReprint), so both labels match.
                        partNumber: string.IsNullOrWhiteSpace(p.Job.PartNumber) || p.Job.PartNumber == "-" ? p.Job.Barcode : p.Job.PartNumber,
                        productName: p.Job.ProductName,
                        // A box closed before the last one of a manual entry is a full box.
                        qtyPerBox: closedSerial == result.BoxSerial && result.ScansInBox > 0 ? result.ScansInBox : p.Job.QtyPerBox,
                        boxSerial: closedSerial,
                        lineName: p.Line.Name,
                        prodDate: _date,    // schedule date = box.tanggal, same date a reprint uses
                        checkerName: checker,
                        qrModelPartNumber: p.Job.QrModelPartNumber,
                        subAssy: p.Job.IsSubAssy,
                        posisiPart: p.Job.PosisiPart,
                        note: p.Job.Note,
                        sparePart: closedSerial == result.BoxSerial && (p.Job.IsSparePart || (result.ScansInBox > 0 && result.ScansInBox < p.Job.QtyPerBox)));
                    autoPrintStatus = BoxLabelPrinter.Describe(printResult);
                    bool thisMissing = printResult != BoxLabelPrinter.PrintResult.Printed;
                    labelMissing |= thisMissing;
                    _labelStatus[closedSerial] = autoPrintStatus;
                    closedLabelStatus[closedSerial] = autoPrintStatus;
                    ActivityLog.Add(thisMissing ? "Peringatan" : "Box", "Box " + closedSerial + " ditutup, label: " + autoPrintStatus + By(p.Line.MapCode));
                    if (thisMissing) System.Media.SystemSounds.Exclamation.Play();
                    else
                    {
                        // Printed: save it (first print -> box_print_job with reprint_reason NULL). A skipped print saves nothing.
                        string serial = closedSerial, printer = BoxLabelPrinter.LastPrinterName ?? "";
                        string lineId = p.Line.MapCode;
                        try
                        {
                            await Task.Run(() => SchedulerDb.RecordBoxPrint(serial, lineId, checker, printer, null, null));
                            ActivityLog.Add("Cetak", "Cetak pertama label box " + serial + " (otomatis) di " + (printer.Length > 0 ? printer : "printer") + By(lineId));
                        }
                        catch (Exception ex)
                        {
                            printLogError = ex.Message;
                            AppLog.Error("RecordBoxPrint " + serial, ex);
                            ActivityLog.Add("Error", "Label box " + serial + " tercetak, tapi riwayat cetak gagal disimpan: " + ex.Message);
                        }
                    }
                }

                // The job may have changed during the database call: the scan is saved, but this panel is another job's.
                if (!IsActive(p)) return;

                if (!pack) _allScanned.Add(p.Code);
                _scanHistory.Add(p.Code);
                _scanHistoryPosition = _scanHistory.Count;
                _scanHistoryDraft = "";

                // The previous box's list is still on screen (held for a moment): the next scan starts the new list now.
                if (_clearListTimer.IsEnabled)
                {
                    _clearListTimer.Stop();
                    _scans.Clear();
                }
                string listText = pack ? p.Code + "  (x" + result.ItemsSaved + ")" : p.Code;
                _scans.Add(listText);
                lstScans.ScrollIntoView(listText);

                // The database is authoritative: a box holds qty_per_box individual sticker scans.
                _scansInBox = result.ScansInOpenBox;
                _boxName = result.BoxSerial;                                        // the box this scan went into
                _boxFull = result.ScansInOpenBox == 0 && result.CompletedBoxes > 0; // that box is now complete
                _boxCount = result.CompletedBoxes;

                // A box was just completed: the list on screen is emptied after a short hold (so the last scan stays visible
                // for a moment) and the next box starts with a clean list.
                // Only the visible list is cleared; _allScanned (the "already scanned this session" check) is kept.
                if (closedBoxes.Count > 0)
                {
                    _clearListTimer.Stop();
                    _clearListTimer.Start();
                }
                foreach (string closedSerial in closedBoxes)
                {
                    // Add the completed box to the Terima Box / Pallet grid.
                    _terimaBoxRows.Insert(0, new ScannedBoxRow
                    {
                        BoxSerial = closedSerial,
                        PartNumber = p.Job.PartNumber,
                        Model = p.Job.Model,
                        PosisiPart = p.Job.PosisiPart,
                        // same qty as printed on the label: the last box of the scan may be a leftover box
                        Qty = closedSerial == result.BoxSerial && result.ScansInBox > 0 ? result.ScansInBox : p.Job.QtyPerBox,
                        IsSparePart = closedSerial == result.BoxSerial && (p.Job.IsSparePart || (result.ScansInBox > 0 && result.ScansInBox < p.Job.QtyPerBox)),
                        JamTutupBox = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture),
                        LabelStatus = closedLabelStatus.TryGetValue(closedSerial, out string? st) ? st : "",
                        CheckerName = checkerOnDuty,
                        // Status defaults to "Belum scan WHS"; JamTerima left blank.
                    });
                }

                txtStatus.Text = labelMissing
                    ? result.Message + "  —  Label box " + result.BoxSerial + " TIDAK tercetak (" + autoPrintStatus + "). Cetak lewat Cetak Ulang."
                    : printLogError != null
                        ? result.Message + "  —  Label tercetak, tapi riwayat cetak gagal disimpan: " + printLogError
                        : result.Message;
                UpdateScanCounters();
                ReportScan(!labelMissing, (string.IsNullOrWhiteSpace(p.Job.PartNumber) || p.Job.PartNumber == "-" ? p.Job.Barcode : p.Job.PartNumber)
                    + " · box " + result.BoxSerial + (labelMissing ? " · LABEL BELUM TERCETAK" : ""));
            }
            catch (Exception ex)
            {
                // Nothing was saved: tell the operator to scan this item again.
                string message = "Gagal menyimpan scan, scan ulang item ini. (" + ex.Message + ")";
                AppLog.Error("SaveScan " + p.Code, ex);
                txtStatus.Text = message;
                ShowScanPopup(message, p.Code, ScanOutcome.Error);
                System.Media.SystemSounds.Hand.Play();
            }
        }

        // Inline warning banner in the scan panel (no separate window). It is not focusable, so the scanner's
        // next characters keep going to the scan box. A new warning replaces the previous one.
        private void ShowScanPopup(string message, string serial, ScanOutcome outcome)
        {
            ReportScan(false, message);
            bool unknownSerial = outcome == ScanOutcome.NotFound;
            Brush accent = unknownSerial ? Brushes.DarkOrange : Brushes.Firebrick;

            scanBanner.Background = unknownSerial
                ? new SolidColorBrush(Color.FromRgb(0xFF, 0xF7, 0xED))
                : new SolidColorBrush(Color.FromRgb(0xFE, 0xF2, 0xF2));
            scanBanner.BorderBrush = accent;
            txtBannerTitle.Foreground = accent;
            txtBannerTitle.Text = unknownSerial ? "SERIAL TIDAK DIKENAL" : "SCAN DITOLAK";
            txtBannerMessage.Text = message;
            txtBannerSerial.Text = "Serial: " + serial;
            scanBanner.Visibility = Visibility.Visible;

            _popupTimer.Stop();
            _popupTimer.Start();   // restarts the wait
        }

        private void CloseScanPopup()
        {
            _popupTimer.Stop();
            scanBanner.Visibility = Visibility.Collapsed;
        }

        private void UpdateScanCounters()
        {
            // SCAN BOX: items in the open box / items per box (a box that just closed shows full, e.g. 10 / 10)
            int perBox = _current != null && _current.QtyPerBox > 0 ? _current.QtyPerBox : 0;
            txtScanned.Text = (_boxFull ? perBox : _scansInBox).ToString();
            txtPerBox.Text = perBox.ToString();
            txtScanPerBox.Text = "Box: " + (string.IsNullOrEmpty(_boxName) ? "-" : _boxName + (_boxFull ? " (penuh)" : ""));

            // Boxes of the whole day. Boxes belong to the barcode, so a barcode used in several rows is counted once
            // for "done"; the current barcode uses the live count from the last scan.
            int required = 0, done = 0;
            foreach (var group in _jobs.GroupBy(j => j.Barcode))
            {
                required += group.Sum(j => j.BoxesRequired);
                done += _current != null && group.Key == _current.Barcode ? _boxCount : group.First().CompletedBoxes;
            }
            txtBoxesDone.Text = done.ToString();
            txtBoxesDay.Text = required.ToString();

            UpdateSubAssyCards();
        }

        private void ResetScanPanel()
        {
            _clearListTimer.Stop();
            txtScanned.Foreground = new SolidColorBrush(Color.FromRgb(0x2F, 0x6F, 0xE4));
            _scans.Clear();
            _allScanned.Clear();
            _scanHistory.Clear();
            _scanHistoryPosition = 0;
            _scanHistoryDraft = "";
            _scansInBox = _boxCount = 0;
            _boxName = "";
            _boxFull = false;
        }

        private void txtScan_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (_pickerOpen || e.NewFocus is TextBox) return;
            Dispatcher.BeginInvoke(new Action(() => FocusScan()),
                                   DispatcherPriority.Background);
        }

        // Box cell of Terima Box: the text can be selected and copied (Ctrl+C). Typing there (= a scanner) goes to the scan
        // box instead, so no scan is lost while someone was copying a serial.
        private void BoxSerial_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            e.Handled = true;
            FocusScan();
            txtScan.SelectedText = e.Text;
            txtScan.CaretIndex = txtScan.Text.Length;
        }

        private void BoxSerial_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            if (ctrl && (e.Key == Key.C || e.Key == Key.A || e.Key == Key.Insert)) return;   // copy / select all stay here
            if (e.Key is Key.Left or Key.Right or Key.Home or Key.End || e.Key is Key.LeftShift or Key.RightShift
                || e.Key is Key.LeftCtrl or Key.RightCtrl) return;
            // anything else (Enter, Esc, a scanner): back to the scan box
            FocusScan();
            if (e.Key is Key.Escape or Key.Enter) e.Handled = true;
        }
    }
}
