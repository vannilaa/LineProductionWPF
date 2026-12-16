namespace LineProductionWPF
{
    /// <summary>One line production (table line_production of the DailyScheduler database).</summary>
    public class KanbanLine
    {
        /// <summary>Key of the line (column map_code).</summary>
        public string MapCode { get; set; } = "";
        public string Name { get; set; } = "";

        /// <summary>Previous name of the line (column old_name); the website still filters on it. Empty = not set.</summary>
        public string OldName { get; set; } = "";
    }

    /// <summary>One job of a day's schedule, with what has been scanned so far.</summary>
    public class KanbanJob
    {
        public int Urutan { get; set; }
        public string Barcode { get; set; } = "";
        public string PartNumber { get; set; } = "";
        public string JobNo { get; set; } = "";
        public string Posisi { get; set; } = "";
        public string Part { get; set; } = "";
        public string Model { get; set; } = "";

        /// <summary>Position + part, e.g. "F - COVER". Whatever is missing is left out.</summary>
        public string PosisiPart => JoinPosisiPart(Posisi, Part);

        public static string JoinPosisiPart(string posisi, string part) =>
            string.Join(" - ", new[] { posisi, part }.Where(x => !string.IsNullOrWhiteSpace(x) && x != "-"));
        public int Jumlah { get; set; }          // planned quantity of this job
        public int Target { get; set; }          // rate: pcs per hour (product.target_per_jam)
        public int Discan { get; set; }          // scanned on the line so far
        public int QtyPerBox { get; set; }       // pieces that make one box (product.qty_per_box), 0 = unknown
        public double ElapsedSeconds { get; set; }   // working seconds since the job started (set by KanbanTracker)
        public int BoxesRequired { get; set; }   // boxes needed for this job's planned quantity
        public int CompletedBoxes { get; set; }  // boxes already closed in the database
        public int OpenBoxScans { get; set; }    // scans in the box that is still open
        public string Customer { get; set; } = "";   // product.customer, e.g. "PT. ASTRA DAIHATSU MOTOR"
        public string ProductName { get; set; } = "";  // product.product_name, e.g. "Belt Assy, RR No.2 Seat, Outer LH"
        public bool QrModelPartNumber { get; set; }    // product.qr_model_part_number
        public string Note { get; set; } = "";         // product_sub_assy.note (Sub Assy only), shown under the item name in the header
        public bool IsSubAssy { get; set; }            // from product_sub_assy: PartNumber = item code, ProductName = item name

        public int Dihapus { get; set; }         // written-off stickers in this row's range: they will never be scanned, so they count as done
        public bool IsComplete => Jumlah > 0 && Discan + Dihapus >= Jumlah;

        // SAME BARCODE IN MORE THAN ONE ROW of the schedule: the sticker numbers of THIS row (see LoadJobs).
        public int FirstNo { get; set; } = 1;
        public int LastNo { get; set; } = int.MaxValue;     // int.MaxValue = the last row of the barcode (takes everything above)
        public int Occurrence { get; set; } = 1;            // 1 = first row of this barcode in the schedule
        public int SameBarcodeRows { get; set; } = 1;       // how many rows of the schedule use this barcode
        public int BarcodeTotalJumlah { get; set; }         // planned quantity of ALL rows with this barcode

        public DateTime? ScheduleCreatedAt { get; set; }    // schedule.created_at (null for schedules made before that column existed)
        public int ScheduleVersion { get; set; }            // schedule.version: 1 when created, +1 with every edit in DailyScheduler (same for every job of a schedule)
        public DateTime? LastScanAt { get; set; }           // scanned_at of the latest scan of this row
        public DateTime? AddedAt { get; set; }              // schedule_item.added_at: when this job was added to the schedule
        public TimeSpan? StartTime { get; set; }            // schedule_item.start_time: the Mulai picked by hand in DailyScheduler (null = Otomatis, after the job before it)
        public string OpenBoxSerial { get; set; } = "";     // name of the box that is being filled now ("" = no open box / no name)
        public bool CetakBox { get; set; }                  // schedule_item.cetak_box: whether to auto-print box label when box closes
        public bool IsSparePart { get; set; }               // schedule_item.is_spare_part: mark this row's final box SP

        // shown in the job table
        public int Count { get; set; }
        public string Status { get; set; } = "";
        public bool IsCurrent { get; set; }

        // Times (set by KanbanTracker.Calculate). Finished jobs show what really happened, the others an estimate.
        public DateTime? Mulai { get; set; }               // start
        public DateTime? Selesai { get; set; }              // end (finished) or expected end
        public DateTime? PlannedStart { get; set; }         // start according to the plan (every job on time, back to back)
        public DateTime? FlowStart { get; set; }            // real start (started / finished job) or expected start (waiting job): the per-hour targets follow it
        public DateTime? PlannedEnd { get; set; }           // end according to the plan (every job on time, back to back)
        public bool IsProjected { get; set; }               // true = estimate (job is running or waiting)
        public string MulaiNote { get; set; } = "";         // e.g. "(setelah istirahat 12-13)"
        public string SelesaiNote { get; set; } = "";       // e.g. "(+istirahat 12-13)" or "(lewat 17:00)"
        public string DiffNote { get; set; } = "";
        public int? DiffMinutes { get; set; }               // Selesai - PlannedEnd in WORKING minutes (no break): negative = ahead of the plan, positive = adds time (late)

        public string MulaiText => Mulai?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) ?? "";
        public string SelesaiText => Selesai?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) ?? "";
        public string RencanaText => PlannedStart.HasValue && PlannedEnd.HasValue
            ? PlannedStart.Value.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) + " - " +
              PlannedEnd.Value.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            : "";
        public string DiffKind => !DiffMinutes.HasValue ? "" : DiffMinutes.Value < 0 ? "Early" : DiffMinutes.Value > 0 ? "Late" : "OnTime";
        public string DiffText
        {
            get
            {
                if (!DiffMinutes.HasValue) return "";
                if (DiffMinutes.Value == 0) return "0 mnt";
                string sign = DiffMinutes.Value > 0 ? "+" : "-";
                int abs = Math.Abs(DiffMinutes.Value);
                return abs < 60 ? sign + abs + " mnt" : sign + (abs / 60) + "j " + (abs % 60).ToString("00") + "m";
            }
        }
    }

    public enum ScanOutcome
    {
        Saved,
        InvalidInput,     // empty code, qty per box or planned quantity missing
        NotFound,         // serial is not a printed sticker for this line/date
        WrongJob,         // serial belongs to another product of this line/date
        AlreadyScanned,
        WrittenOff,
        JobFull,
        Busy,             // lock timeout / deadlock: the operator should scan again
        Error             // unexpected failure (set by the caller)
    }

    /// <summary>Result of <see cref="SchedulerDb.RecordStickerScan"/>.</summary>
    public sealed class ScanResult
    {
        public ScanOutcome Outcome { get; init; }
        public string Message { get; init; } = "";
        public int CompletedBoxes { get; init; }    // closed boxes of the job after this scan
        public int ScansInOpenBox { get; init; }    // scans in the still-open box (0 right after a box closed)
        public int ScansInBox { get; init; }        // total scans in the box this scan went into (also when it just closed)
        public string BoxSerial { get; init; } = "";   // name of the box THIS scan went into (also when it just closed), "" if it has none
        public int ItemsSaved { get; init; } = 1;  // pieces saved by this scan (manual entry = product.persap, Sub Assy = pieces of the box)
        /// <summary>Boxes closed by this scan (manual entry can close more than one). Null = use BoxSerial when ScansInOpenBox == 0.</summary>
        public IReadOnlyList<string>? ClosedBoxSerials { get; init; }
        public bool Saved => Outcome == ScanOutcome.Saved;
    }

    // ---- Terima Box / Pallet tab row ----
    /// <summary>
    /// One completed box that is shown in the "Terima Box / Pallet" grid.
    /// </summary>
    public class ScannedBoxRow : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        /// <summary>Box serial / name, e.g. B261119.13.9CE.001</summary>
        public string BoxSerial { get; set; } = "";

        /// <summary>Part number of the job this box belongs to.</summary>
        public string PartNumber { get; set; } = "";

        /// <summary>Model of the job.</summary>
        public string Model { get; set; } = "";

        /// <summary>Posisi + Part joined (mirrors KanbanJob.PosisiPart).</summary>
        public string PosisiPart { get; set; } = "";

        /// <summary>Pieces in the box = the qty printed on its label (a leftover / spare-part box holds fewer than qty per box).</summary>
        public int Qty { get; set; }

        /// <summary>Box closed before it was full (leftover at the end of the job / row): a spare-part box, shown in its own colour.</summary>
        public bool IsSparePart { get; set; }

        /// <summary>Box marked Trial from Cetak Ulang (dbo.box.trial, sql/018): shown yellow.</summary>
        public bool IsTrial { get; set; }

        /// <summary>Time the box was completed (last scan that closed the box), shown as HH:mm.</summary>
        public string JamTutupBox { get; set; } = "";

        /// <summary>WHS receipt status. Defaults to "Belum scan WHS".</summary>
        public string Status { get; set; } = "Belum scan WHS";

        /// <summary>Time the warehouse received / scanned the box. Left blank until filled in.</summary>
        public string JamTerima { get; set; } = "";

        private string _labelStatus = "";
        /// <summary>True when dbo.box.print_count > 0 (the label was printed at least once, any PC, any session).</summary>
        public bool PrintedInDb { get; set; }
        public int ReprintCount { get; set; }
        public string ReprintReason { get; set; } = "";
        public string CheckerName { get; set; } = "";

        /// <summary>
        /// Label column: "Tercetak", or why it did not print ("Printer tidak siap", ... from this session),
        /// or "Belum tercetak" when the database says it never printed.
        /// </summary>
        public string LabelStatus
        {
            get => _labelStatus;
            set
            {
                if (_labelStatus == value) return;
                _labelStatus = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(LabelStatus)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsLabelMissing)));
            }
        }

        /// <summary>True when the auto-print was skipped or failed and the label still has to be printed.</summary>
        public bool IsLabelMissing => !PrintedInDb && _labelStatus.Length > 0 && _labelStatus != "Tercetak";

        public bool SameAs(ScannedBoxRow o) =>
            BoxSerial == o.BoxSerial && PartNumber == o.PartNumber && Model == o.Model &&
            PosisiPart == o.PosisiPart && Qty == o.Qty && IsSparePart == o.IsSparePart && IsTrial == o.IsTrial && JamTutupBox == o.JamTutupBox &&
            Status == o.Status && JamTerima == o.JamTerima && LabelStatus == o.LabelStatus &&
            CheckerName == o.CheckerName;
    }
}
