using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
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
    // Scan panel: typing / scanning codes, the save queue, the popup and the box counters. Saving one scan: LinePanel.SaveScan.cs.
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
            if (code.Length == 0 || _line == null) return;
            if (_current == null)
            {
                // No running job (no schedule yet, or every job is finished): say so instead of ignoring the scan.
                const string noJob = "PERINGATAN: Tidak ada job yang berjalan, scan tidak disimpan.";
                txtStatus.Text = noJob;
                ActivityLog.Add("Ditolak", code + ": " + noJob + By(_line.MapCode));
                ShowScanPopup(noJob, code, ScanOutcome.NotFound);
                System.Media.SystemSounds.Beep.Play();
                return;
            }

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
