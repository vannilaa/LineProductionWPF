using System.Globalization;

namespace LineProductionWPF
{
    // Saving one queued scan: record it in the database, print the labels of the boxes it closed, then update the panel.
    public partial class LinePanel
    {
        /// <summary>One box closed by a scan: what goes on its label and in the Terima Box grid.</summary>
        private sealed record ClosedBox(string Serial, int Qty, bool IsSparePart);

        /// <summary>What happened to the labels of the boxes closed by one scan.</summary>
        private sealed class LabelPrintReport
        {
            public Dictionary<string, string> StatusBySerial { get; } = new Dictionary<string, string>();
            public string? LastStatus { get; set; }
            public bool LabelMissing { get; set; }
            public string? PrintLogError { get; set; }
        }

        // The jobs list is replaced by every database read, so the job is matched by value, not by reference.
        private bool IsActive(PendingScan p) =>
            ReferenceEquals(p.Line, _line) && p.Date == _date && _current != null &&
            _current.Urutan == p.Job.Urutan && _current.Barcode == p.Job.Barcode;

        private async Task SaveScan(PendingScan p)
        {
            // Manual entry "[model];[partnumber];[barcode]" (no stickers printed): the same text is entered for every SAP pack.
            bool manual = SchedulerDb.TryParseManualEntry(p.Code, out string model, out string part, out string barcode);
            // A Sub Assy job is scanned with its item code, once per pack. A pack code (manual or Sub Assy) may repeat.
            bool pack = manual || p.Job.IsSubAssy;
            if (!pack && IsActive(p) && _allScanned.Contains(p.Code))
            {
                RejectRepeatedScan(p);
                return;
            }

            try
            {
                txtStatus.Text = "Menyimpan scan...";
                string checkerOnDuty = AppSettings.Current.CheckerFor(p.Line.MapCode);
                ScanResult result = await Task.Run(() => RecordScan(p, manual, model, part, barcode, checkerOnDuty));
                if (!result.Saved)
                {
                    ShowRejectedScan(p, result);
                    return;
                }

                _scanVersion++;
                LogSavedScan(p, result, manual, checkerOnDuty);
                _lastRead = DateTime.MinValue;   // refresh the actual production count right away

                // Print right away, even if the operator switched job meanwhile (otherwise a closed box would have no label).
                List<ClosedBox> closedBoxes = ClosedBoxesOf(p.Job, result);
                LabelPrintReport labels = await PrintClosedBoxLabels(p, closedBoxes);

                // The job may have changed during the database call: the scan is saved, but this panel is another job's.
                if (!IsActive(p)) return;

                AddToScanList(p.Code, pack, result.ItemsSaved);
                ShowBoxProgress(result, closedBoxes.Count > 0);
                AddTerimaBoxRows(p.Job, closedBoxes, labels, checkerOnDuty);
                ShowSavedStatus(p, result, labels);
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

        // SAME BARCODE IN MORE THAN ONE ROW: the scan is checked against this row's sticker range, while the box
        // (and the planned total that closes the last spare-part box) belongs to the whole barcode.
        private static ScanResult RecordScan(PendingScan p, bool manual, string model, string part, string barcode, string checker)
        {
            KanbanJob job = p.Job;
            if (job.IsSubAssy)
                return SchedulerDb.RecordSubAssyScan(p.Date, p.Line.MapCode, job.Barcode, p.Code, job.QtyPerBox,
                    job.BarcodeTotalJumlah, job.FirstNo, job.LastNo, job.Jumlah, checker, job.IsSparePart);
            if (manual)
                return SchedulerDb.RecordManualScan(p.Date, p.Line.MapCode, job.Barcode, model, part, barcode, job.QtyPerBox,
                    job.BarcodeTotalJumlah, job.FirstNo, job.LastNo, job.Jumlah, checker, job.IsSparePart);
            return SchedulerDb.RecordStickerScan(p.Date, p.Line.MapCode, job.Barcode, p.Code, job.QtyPerBox,
                job.BarcodeTotalJumlah, job.FirstNo, job.LastNo, job.Jumlah, checker, job.IsSparePart);
        }

        private void RejectRepeatedScan(PendingScan p)
        {
            const string warning = "Item ini sudah discan pada sesi ini.";
            txtStatus.Text = "PERINGATAN: " + warning;
            ActivityLog.Add("Peringatan", warning + " " + p.Code + By(p.Line.MapCode));
            ShowScanPopup(warning, p.Code, ScanOutcome.AlreadyScanned);
            System.Media.SystemSounds.Beep.Play();
        }

        private void ShowRejectedScan(PendingScan p, ScanResult result)
        {
            ActivityLog.Add("Ditolak", p.Code + ": " + result.Message + By(p.Line.MapCode));
            txtStatus.Text = result.Message;
            ShowScanPopup(result.Message, p.Code, result.Outcome);
            System.Media.SystemSounds.Beep.Play();
        }

        private void LogSavedScan(PendingScan p, ScanResult result, bool manual, string checker)
        {
            string scanned = manual || p.Job.IsSubAssy
                ? (manual ? "Manual " : "Sub Assy ") + p.Code + " x" + result.ItemsSaved
                : p.Code;
            string by = checker.Length > 0 ? checker : "(" + AppSettings.RoleName(_subAssyView) + " belum diisi)";
            ActivityLog.Add("Scan", scanned + " -> " + p.Job.PartNumber + " box " + result.BoxSerial + " oleh " + by + LineTag());
        }

        private static List<ClosedBox> ClosedBoxesOf(KanbanJob job, ScanResult result)
        {
            IReadOnlyList<string> serials = result.ClosedBoxSerials
                ?? (result.ScansInOpenBox == 0 && result.CompletedBoxes > 0 ? new[] { result.BoxSerial } : Array.Empty<string>());

            return serials.Select(serial =>
            {
                // Only the box this scan went into can be a leftover or Spare Part box; boxes closed before it are full.
                bool isLast = serial == result.BoxSerial;
                bool hasCount = isLast && result.ScansInBox > 0;
                int qty = hasCount ? result.ScansInBox : job.QtyPerBox;
                bool sparePart = isLast && (job.IsSparePart || (hasCount && qty < job.QtyPerBox));
                return new ClosedBox(serial, qty, sparePart);
            }).ToList();
        }

        // No part number on the product: the barcode, same as Cetak Ulang (LoadBoxForReprint), so both labels match.
        private static string LabelPartNumber(KanbanJob job) =>
            string.IsNullOrWhiteSpace(job.PartNumber) || job.PartNumber == "-" ? job.Barcode : job.PartNumber;

        // Auto-print never shows a popup; a skipped/failed print is shown in the Label column so it can be printed from Cetak Ulang.
        private async Task<LabelPrintReport> PrintClosedBoxLabels(PendingScan p, List<ClosedBox> closedBoxes)
        {
            var report = new LabelPrintReport();
            foreach (ClosedBox box in closedBoxes)
            {
                if (string.IsNullOrEmpty(box.Serial) || !p.Job.CetakBox) continue;

                string checker = AppSettings.Current.CheckerFor(p.Line.MapCode);
                // Built and spooled on a worker thread: the UI (and scanning) stays responsive while the label prints.
                ClosedBox closed = box;
                var (printResult, printerUsed) = await BoxLabelPrinter.PrintOnWorkerThread(() => BoxLabelPrinter.Print(
                    customer: p.Job.Customer,
                    model: p.Job.Model,
                    jobNo: p.Job.JobNo,
                    partNumber: LabelPartNumber(p.Job),
                    productName: p.Job.ProductName,
                    qtyPerBox: closed.Qty,
                    boxSerial: closed.Serial,
                    lineName: p.Line.Name,
                    prodDate: p.Date,   // schedule date = box.tanggal, same date a reprint uses (not _date: it changes at midnight)
                    checkerName: checker,
                    qrModelPartNumber: p.Job.QrModelPartNumber,
                    subAssy: p.Job.IsSubAssy,
                    posisiPart: p.Job.PosisiPart,
                    note: p.Job.Note,
                    sparePart: closed.IsSparePart));

                string status = BoxLabelPrinter.Describe(printResult);
                bool missing = printResult != BoxLabelPrinter.PrintResult.Printed;
                report.LastStatus = status;
                report.LabelMissing |= missing;
                report.StatusBySerial[box.Serial] = status;
                _labelStatus[box.Serial] = status;
                ActivityLog.Add(missing ? "Peringatan" : "Box", "Box " + box.Serial + " ditutup, label: " + status + By(p.Line.MapCode));

                if (missing) System.Media.SystemSounds.Exclamation.Play();
                else await SaveFirstPrint(box.Serial, p.Line.MapCode, checker, printerUsed, report);
            }
            return report;
        }

        // Printed: save it (first print -> box_print_job with reprint_reason NULL). A skipped print saves nothing.
        private async Task SaveFirstPrint(string serial, string lineCode, string checker, string? printerUsed, LabelPrintReport report)
        {
            string printer = printerUsed ?? "";
            try
            {
                await Task.Run(() => SchedulerDb.RecordBoxPrint(serial, lineCode, checker, printer, null, null));
                ActivityLog.Add("Cetak", "Cetak pertama label box " + serial + " (otomatis) di " + (printer.Length > 0 ? printer : "printer") + By(lineCode));
            }
            catch (Exception ex)
            {
                report.PrintLogError = ex.Message;
                AppLog.Error("RecordBoxPrint " + serial, ex);
                ActivityLog.Add("Error", "Label box " + serial + " tercetak, tapi riwayat cetak gagal disimpan: " + ex.Message);
            }
        }

        private void AddToScanList(string code, bool pack, int itemsSaved)
        {
            if (!pack) _allScanned.Add(code);
            _scanHistory.Add(code);
            _scanHistoryPosition = _scanHistory.Count;
            _scanHistoryDraft = "";

            // The previous box's list is still on screen (held for a moment): the next scan starts the new list now.
            if (_clearListTimer.IsEnabled)
            {
                _clearListTimer.Stop();
                _scans.Clear();
            }
            string listText = pack ? code + "  (x" + itemsSaved + ")" : code;
            _scans.Add(listText);
            lstScans.ScrollIntoView(listText);
        }

        // The database is authoritative: a box holds qty_per_box individual sticker scans.
        private void ShowBoxProgress(ScanResult result, bool boxClosed)
        {
            _scansInBox = result.ScansInOpenBox;
            _boxName = result.BoxSerial;                                        // the box this scan went into
            _boxFull = result.ScansInOpenBox == 0 && result.CompletedBoxes > 0; // that box is now complete
            _boxCount = result.CompletedBoxes;

            // A box was just completed: the list on screen is emptied after a short hold (so the last scan stays visible
            // for a moment). Only the visible list is cleared; _allScanned ("already scanned this session") is kept.
            if (boxClosed)
            {
                _clearListTimer.Stop();
                _clearListTimer.Start();
            }
        }

        // Status of a new row defaults to "Belum scan WHS"; JamTerima is left blank.
        private void AddTerimaBoxRows(KanbanJob job, List<ClosedBox> closedBoxes, LabelPrintReport labels, string checker)
        {
            foreach (ClosedBox box in closedBoxes)
            {
                _terimaBoxRows.Insert(0, new ScannedBoxRow
                {
                    BoxSerial = box.Serial,
                    PartNumber = job.PartNumber,
                    Model = job.Model,
                    PosisiPart = job.PosisiPart,
                    Qty = box.Qty,                // same qty as printed on the label
                    IsSparePart = box.IsSparePart,
                    JamTutupBox = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture),
                    LabelStatus = labels.StatusBySerial.TryGetValue(box.Serial, out string? status) ? status : "",
                    CheckerName = checker,
                });
            }
        }

        private void ShowSavedStatus(PendingScan p, ScanResult result, LabelPrintReport labels)
        {
            string status = result.Message;
            if (labels.LabelMissing)
                status += "  —  Label box " + result.BoxSerial + " TIDAK tercetak (" + labels.LastStatus + "). Cetak lewat Cetak Ulang.";
            else if (labels.PrintLogError != null)
                status += "  —  Label tercetak, tapi riwayat cetak gagal disimpan: " + labels.PrintLogError;
            txtStatus.Text = status;

            UpdateScanCounters();
            ReportScan(!labels.LabelMissing,
                LabelPartNumber(p.Job) + " · box " + result.BoxSerial + (labels.LabelMissing ? " · LABEL BELUM TERCETAK" : ""));
        }
    }
}
