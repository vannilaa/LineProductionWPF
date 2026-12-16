using Microsoft.Data.SqlClient;

namespace LineProductionWPF
{
    public static partial class SchedulerDb
    {
        /// <summary>True when the scanned text is a manual entry "[model];[partnumber];[barcode]" (exactly 3 parts, none empty).</summary>
        public static bool TryParseManualEntry(string? code, out string model, out string partNumber, out string barcode)
        {
            model = partNumber = barcode = "";
            string[] parts = (code ?? "").Split(';');
            if (parts.Length != 3) return false;
            model = parts[0].Trim();
            partNumber = parts[1].Trim();
            barcode = parts[2].Trim();
            return model.Length > 0 && partNumber.Length > 0 && barcode.Length > 0;
        }

        /// <summary>
        /// MANUAL ENTRY - for jobs whose stickers were NOT printed by DailyScheduler. The operator types / scans
        /// "[model];[partnumber];[barcode]"; one entry = product.persap pieces (DailyScheduler sql/006). Each piece gets a
        /// generated print_sticker row (serial "MAN." + the normal sticker serial yyMMdd.mapcode.barcode.0001, under a print_job with printer = 'MANUAL') and
        /// a normal sticker_scan in the open box, so counts, boxes, labels and reports work exactly as with printed stickers.
        /// Rules: model / part number / barcode must match the product of the active job; refused when real stickers were
        /// already printed for this job (then the stickers must be scanned); refused when the remaining quantity of the row
        /// is smaller than persap: only what is left is saved (the last pack of the job is short) and the message says so. Everything runs in one transaction under the same job lock.
        /// <see cref="ScanResult.ClosedBoxSerials"/> lists every box that closed during this entry (one entry can fill a
        /// box and start the next one).
        /// </summary>
        public static ScanResult RecordManualScan(DateTime tanggal, string lineCode, string jobBarcode,
            string model, string partNumber, string enteredBarcode,
            int qtyPerBox, int plannedQuantity, int rowFirstNo, int rowLastNo, int rowQuantity, string? checkerName = null, bool isSparePart = false)
        {
            jobBarcode = (jobBarcode ?? "").Trim();
            if (!string.Equals(jobBarcode, (enteredBarcode ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                return Reject(ScanOutcome.WrongJob, "PERINGATAN: Barcode " + enteredBarcode + " bukan barcode job yang sedang aktif (" + jobBarcode + ").");
            if (ValidateQuantities(qtyPerBox, plannedQuantity, rowQuantity) is { } invalid)
                return invalid;

            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var tx = con.BeginTransaction();
            try
            {
                // 1. One scan at a time per job (date + line + product).
                if (!TryLockJob(con, tx, tanggal, lineCode, jobBarcode))
                    return Reject(ScanOutcome.Busy, "Sistem sedang sibuk. Scan ulang item ini.");

                // 2. Product check (model + part number) and persap.
                int persap;
                string productPartNumber;
                using (var cmd = Command(con, tx,
                    "SELECT TOP (1) ISNULL(persap, 0), COALESCE(part_number_code, part_number, N'') FROM dbo.product " +
                    "WHERE barcode = @barcode " +
                    "  AND UPPER(LTRIM(RTRIM(ISNULL(model, N'')))) = UPPER(@model) " +
                    "  AND (UPPER(LTRIM(RTRIM(ISNULL(part_number, N'')))) = UPPER(@pn) " +
                    "       OR UPPER(LTRIM(RTRIM(ISNULL(part_number_code, N'')))) = UPPER(@pn))"))
                {
                    cmd.Parameters.AddWithValue("@barcode", jobBarcode);
                    cmd.Parameters.AddWithValue("@model", (model ?? "").Trim());
                    cmd.Parameters.AddWithValue("@pn", (partNumber ?? "").Trim());
                    using var reader = cmd.ExecuteReader();
                    if (!reader.Read())
                        return Reject(ScanOutcome.WrongJob, "PERINGATAN: Model / part number tidak cocok dengan produk job yang sedang aktif.");
                    persap = Convert.ToInt32(reader.GetValue(0));
                    productPartNumber = reader.GetString(1);
                }
                if (persap <= 0)
                    return Reject(ScanOutcome.InvalidInput, "Per SAP (product.persap) produk ini belum diatur. Scan tidak disimpan.");

                // 3. Only for jobs without printed stickers (written-off stickers don't count: printed by mistake, then voided).
                using (var cmd = Command(con, tx,
                    "SELECT TOP (1) 1 FROM print_sticker s LEFT JOIN print_job j ON j.id = s.first_job_id " +
                    "WHERE s.tanggal = @tanggal AND s.map_code = @lp AND s.barcode = @barcode " +
                    "  AND ISNULL(j.printer, N'') <> N'MANUAL' " +
                    "  AND NOT EXISTS (SELECT 1 FROM sticker_writeoff w WHERE w.print_sticker_id = s.id)"))
                {
                    AddJobParameters(cmd, tanggal, lineCode, jobBarcode);
                    object? v = cmd.ExecuteScalar();
                    if (v != null && v != DBNull.Value)
                        return Reject(ScanOutcome.InvalidInput, "Stiker job ini sudah dicetak oleh admin. Scan stikernya, bukan input manual.");
                }

                // 4. Room left in the row and in the whole barcode.
                var (totalBefore, rowBefore) = CountScansBefore(con, tx, tanggal, lineCode, jobBarcode, rowFirstNo, rowLastNo);
                int room = Math.Min(plannedQuantity - totalBefore, rowQuantity - rowBefore);
                if (room <= 0)
                    return Reject(ScanOutcome.JobFull, "Jumlah scan untuk job ini sudah mencapai jumlah rencana.");
                // Last pack of the job is short: save only what is left (closes the job and its leftover box).
                int count = Math.Min(persap, room);

                // 5. Free sticker numbers inside this row's range.
                var used = new HashSet<int>();
                using (var cmd = Command(con, tx,
                    "SELECT sticker_no FROM print_sticker WHERE tanggal = @tanggal AND map_code = @lp AND barcode = @barcode " +
                    "AND sticker_no >= @firstNo AND sticker_no <= @lastNo"))
                {
                    AddJobParameters(cmd, tanggal, lineCode, jobBarcode);
                    cmd.Parameters.AddWithValue("@firstNo", rowFirstNo);
                    cmd.Parameters.AddWithValue("@lastNo", rowLastNo);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read()) used.Add(Convert.ToInt32(reader.GetValue(0)));
                }
                var numbers = new List<int>(count);
                for (long n = rowFirstNo; numbers.Count < count && n <= rowLastNo; n++)
                    if (!used.Contains((int)n)) numbers.Add((int)n);
                if (numbers.Count < count)
                    return Reject(ScanOutcome.JobFull, "Nomor stiker untuk baris job ini sudah habis. Scan tidak disimpan.");

                // 6. One print_job (printer 'MANUAL') for this entry, so the generated stickers can be told apart.
                int jobId;
                using (var cmd = Command(con, tx,
                    "INSERT INTO print_job (tanggal, map_code, line_name, barcode, part_number, model, printer, " +
                    "                       sticker_size, sticker_count, is_reprint, reprint_count, reprint_reason, reprint_note, windows_user, machine_name) " +
                    "OUTPUT INSERTED.id " +
                    "SELECT @tanggal, @lp, ISNULL(lp.name, N''), @barcode, @pn, @model, N'MANUAL', " +
                    "       N'MANUAL', @count, 0, 0, NULL, N'Input manual LineProductionWPF', @user, @machine " +
                    "FROM (SELECT 1 AS x) d LEFT JOIN dbo.line_production lp ON lp.map_code = @lp"))
                {
                    AddJobParameters(cmd, tanggal, lineCode, jobBarcode);
                    cmd.Parameters.AddWithValue("@pn", productPartNumber);
                    cmd.Parameters.AddWithValue("@model", (model ?? "").Trim());
                    cmd.Parameters.AddWithValue("@count", count);
                    cmd.Parameters.AddWithValue("@user", Environment.UserName);
                    cmd.Parameters.AddWithValue("@machine", Environment.MachineName);
                    jobId = Convert.ToInt32(cmd.ExecuteScalar());
                }

                // Same serial as a DailyScheduler sticker (yyMMdd.linecode.barcode.0001, linecode = SerialCode, e.g. E1), with "MAN." in front.
                string serialCode = GetSerialCode(con, tx, lineCode);

                var closedSerials = new List<string>();
                int scansInBox = 0, boxId = 0;
                bool closeBox = false;
                string boxSerial = "";
                for (int i = 0; i < numbers.Count; i++)
                {
                    int no = numbers[i];

                    // 7a. Generated sticker.
                    long stickerId;
                    using (var cmd = Command(con, tx,
                        "INSERT INTO print_sticker (tanggal, map_code, barcode, sticker_no, serial, print_count, " +
                        "                           first_printed_at, last_printed_at, first_job_id, last_job_id) " +
                        "OUTPUT INSERTED.id " +
                        "VALUES (@tanggal, @lp, @barcode, @no, @serial, 1, SYSDATETIME(), SYSDATETIME(), @job, @job); " +
                        "INSERT INTO print_job_sticker (print_job_id, print_sticker_id) VALUES (@job, SCOPE_IDENTITY());"))
                    {
                        AddJobParameters(cmd, tanggal, lineCode, jobBarcode);
                        cmd.Parameters.AddWithValue("@no", no);
                        cmd.Parameters.AddWithValue("@serial",
                            "MAN." + tanggal.ToString("yyMMdd", System.Globalization.CultureInfo.InvariantCulture) + "." + serialCode + "." + jobBarcode + "." +
                            no.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
                        cmd.Parameters.AddWithValue("@job", jobId);
                        stickerId = Convert.ToInt64(cmd.ExecuteScalar());
                    }

                    // 7b. Open box, or a new one.
                    boxId = GetOrOpenBox(con, tx, tanggal, lineCode, jobBarcode, qtyPerBox);

                    // 7c. The scan.
                    scansInBox = SaveScanInBox(con, tx, stickerId, boxId, checkerName);

                    // 7d. Close the box when full / end of job / end of row (same rule as RecordStickerScan).
                    closeBox = ShouldCloseBox(scansInBox, qtyPerBox, totalBefore + i + 1, plannedQuantity,
                        rowBefore + i + 1, rowQuantity, isSparePart, out bool sparePart);
                    boxSerial = GetBoxSerial(con, tx, boxId);

                    if (closeBox)
                    {
                        CloseBox(con, tx, boxId, sparePart, scansInBox, checkerName);
                        closedSerials.Add(boxSerial);
                    }
                }

                int completedBoxes = CountCompletedBoxes(con, tx, tanggal, lineCode, jobBarcode);

                tx.Commit();

                int boxNumber = closeBox ? completedBoxes : completedBoxes + 1;
                return new ScanResult
                {
                    Outcome = ScanOutcome.Saved,
                    Message = (count < persap
                                  ? "Input manual: hanya " + count + " pcs disimpan (sisa job), bukan " + persap + "."
                                  : "Input manual tersimpan: " + persap + " pcs (per SAP).") +
                              " Box " + boxNumber + ": " + scansInBox + "/" + qtyPerBox + ".",
                    CompletedBoxes = completedBoxes,
                    ScansInOpenBox = closeBox ? 0 : scansInBox,
                    ScansInBox = scansInBox,
                    BoxSerial = boxSerial,
                    ItemsSaved = count,
                    ClosedBoxSerials = closedSerials
                };
            }
            catch (SqlException ex) when (ex.Number == 2601 || ex.Number == 2627)
            {
                return Reject(ScanOutcome.Busy, "Nomor stiker bentrok dengan stasiun lain. Input ulang.");
            }
            catch (SqlException ex) when (ex.Number == 1205)
            {
                return Reject(ScanOutcome.Busy, "Sistem sedang sibuk. Scan ulang item ini.");
            }
        }

        /// <summary>sticker_scan.windows_user = the Checker on duty (Settings); the Windows user when no Checker is set (column is NOT NULL).</summary>
        private static string ScanUser(string? checkerName)
        {
            string name = string.IsNullOrWhiteSpace(checkerName) ? Environment.UserName : checkerName.Trim();
            return name.Length > 100 ? name.Substring(0, 100) : name;
        }

        private static ScanResult Reject(ScanOutcome outcome, string message) =>
            new ScanResult { Outcome = outcome, Message = message };

        /// <summary>
        /// Records a scan only when the exact serial belongs to a sticker printed for this date,
        /// production line and scheduled product. A sticker can be scanned only once.
        /// The scan is assigned to the open box of the job (a new box is opened when needed); a box is closed
        /// when it holds qtyPerBox scans, or when the job reaches its planned quantity (then it is marked spare part).
        /// All scans of one job are serialised with an application lock, so several scan stations can work on the
        /// same job without deadlocks or two stations opening the same box number.
        ///
        /// SAME BARCODE IN MORE THAN ONE ROW of the schedule: <paramref name="plannedQuantity"/> is the planned quantity of
        /// ALL rows with this barcode, and the sticker must be inside this row's number range (rowFirstNo..rowLastNo,
        /// rowQuantity = this row's Jumlah). ASSUMPTION - REVISIT LATER: boxes belong to the barcode, not to the row, so
        /// a spare-part box at the end of a row is NOT closed; the next row's scans keep filling it. Only the last
        /// piece of the whole barcode closes a spare-part box. (Same assumption as DailyScheduler, MainWindow.StickerNumberOffset.)
        /// </summary>
        public static ScanResult RecordStickerScan(DateTime tanggal, string lineCode, string barcode, string serial,
            int qtyPerBox, int plannedQuantity, int rowFirstNo, int rowLastNo, int rowQuantity, string? checkerName = null, bool isSparePart = false)
        {
            serial = (serial ?? "").Trim();
            barcode = (barcode ?? "").Trim();
            if (serial.Length == 0)
                return Reject(ScanOutcome.InvalidInput, "Kode scan kosong.");
            if (ValidateQuantities(qtyPerBox, plannedQuantity, rowQuantity) is { } invalid)
                return invalid;

            using var con = new SqlConnection(ConnectionString);
            con.Open();
            // No explicit Rollback needed on early returns: disposing an uncommitted transaction rolls it back.
            using var tx = con.BeginTransaction();
            try
            {
                // 1. One scan at a time per job (date + line + product).
                if (!TryLockJob(con, tx, tanggal, lineCode, barcode))
                    return Reject(ScanOutcome.Busy, "Sistem sedang sibuk. Scan ulang item ini.");

                // 2. The serial must belong to a sticker printed for this exact job.
                long printStickerId;
                int stickerNo = 0;
                using (var cmd = Command(con, tx,
                    "SELECT id, sticker_no FROM print_sticker " +
                    "WHERE tanggal = @tanggal AND map_code = @lp AND barcode = @barcode AND serial = @serial"))
                {
                    AddJobParameters(cmd, tanggal, lineCode, barcode);
                    cmd.Parameters.AddWithValue("@serial", serial);
                    object? value = null;
                    using (var reader = cmd.ExecuteReader())
                    {
                        if (reader.Read())
                        {
                            value = Convert.ToInt64(reader.GetValue(0));
                            stickerNo = Convert.ToInt32(reader.GetValue(1));
                        }
                    }
                    if (value == null || value == DBNull.Value)
                    {
                        // Same serial on another product of this line/date: the operator picked the wrong job.
                        cmd.Parameters.Clear();
                        cmd.CommandText =
                            "SELECT TOP (1) 1 FROM print_sticker " +
                            "WHERE tanggal = @tanggal AND map_code = @lp AND serial = @serial";
                        cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
                        cmd.Parameters.AddWithValue("@lp", lineCode);
                        cmd.Parameters.AddWithValue("@serial", serial);
                        object? other = cmd.ExecuteScalar();
                        return other != null && other != DBNull.Value
                            ? Reject(ScanOutcome.WrongJob, "PERINGATAN: Item ini bukan bagian dari job yang sedang aktif.")
                            : Reject(ScanOutcome.NotFound, "PERINGATAN: Serial tidak ditemukan untuk line/tanggal ini. Periksa barcode atau cetak stikernya terlebih dahulu.");
                    }
                    printStickerId = Convert.ToInt64(value);
                }

                // 3. Not scanned before, and not written off.
                using (var cmd = Command(con, tx,
                    "SELECT CASE " +
                    "WHEN EXISTS (SELECT 1 FROM sticker_scan WHERE print_sticker_id = @id) THEN 1 " +
                    "WHEN EXISTS (SELECT 1 FROM sticker_writeoff WHERE print_sticker_id = @id) THEN 2 ELSE 0 END"))
                {
                    cmd.Parameters.AddWithValue("@id", printStickerId);
                    int state = Convert.ToInt32(cmd.ExecuteScalar());
                    if (state == 1) return Reject(ScanOutcome.AlreadyScanned, "Stiker ini sudah pernah discan.");
                    if (state == 2) return Reject(ScanOutcome.WrittenOff, "Stiker ini sudah ditandai hilang/rusak dan tidak dapat discan.");
                }

                // 4. The sticker must belong to this row, and neither the row nor the whole barcode may already be full.
                if (stickerNo < rowFirstNo || stickerNo > rowLastNo)
                    return Reject(ScanOutcome.WrongJob,
                        "PERINGATAN: Stiker no. " + stickerNo + " bukan milik baris job yang sedang aktif (nomor " + rowFirstNo +
                        " - " + (rowLastNo == int.MaxValue ? "akhir" : rowLastNo.ToString()) + ").");

                var (totalBefore, rowBefore) = CountScansBefore(con, tx, tanggal, lineCode, barcode, rowFirstNo, rowLastNo);
                if (totalBefore >= plannedQuantity || rowBefore >= rowQuantity)
                    return Reject(ScanOutcome.JobFull, "Jumlah scan untuk job ini sudah mencapai jumlah rencana.");

                // 5. The open box of this job, or a new one.
                int boxId = GetOrOpenBox(con, tx, tanggal, lineCode, barcode, qtyPerBox);

                // 6. Save the scan; 7. close the box when it is full, or when this was the last piece of the job (spare-part box).
                int scansInBox = SaveScanInBox(con, tx, printStickerId, boxId, checkerName);

                // Spare-box carry-over DISABLED for now: a spare-part box is also closed at the end of this ROW, so the
                // next row of the same barcode starts a fresh box (see ShouldCloseBox).
                // Written-off stickers will never be scanned, so they count as done for "the row / job is complete".
                var (writtenOffTotal, writtenOffRow) = CountWrittenOff(con, tx, tanggal, lineCode, barcode, rowFirstNo, rowLastNo);
                bool closeBox = ShouldCloseBox(scansInBox, qtyPerBox, totalBefore + 1 + writtenOffTotal, plannedQuantity,
                    rowBefore + 1 + writtenOffRow, rowQuantity, isSparePart, out bool sparePart);
                if (closeBox)
                    CloseBox(con, tx, boxId, sparePart, scansInBox, checkerName);

                int completedBoxes = CountCompletedBoxes(con, tx, tanggal, lineCode, barcode);

                string boxSerial = GetBoxSerial(con, tx, boxId);

                tx.Commit();

                int scansInOpenBox = closeBox ? 0 : scansInBox;
                int boxNumber = closeBox ? completedBoxes : completedBoxes + 1;
                return new ScanResult
                {
                    Outcome = ScanOutcome.Saved,
                    Message = "Scan tersimpan. Box " + boxNumber + ": " + scansInBox + "/" + qtyPerBox + ".",
                    CompletedBoxes = completedBoxes,
                    ScansInOpenBox = scansInOpenBox,
                    ScansInBox = scansInBox,
                    BoxSerial = boxSerial
                };
            }
            catch (SqlException ex) when (ex.Number == 2601 || ex.Number == 2627)
            {
                // unique index on sticker_scan(print_sticker_id): another station scanned it first
                return Reject(ScanOutcome.AlreadyScanned, "Stiker ini sudah pernah discan.");
            }
            catch (SqlException ex) when (ex.Number == 1205)
            {
                return Reject(ScanOutcome.Busy, "Sistem sedang sibuk. Scan ulang item ini.");
            }
        }

        // ---- Steps shared by RecordStickerScan and RecordManualScan (same rules for both) ----

        private static ScanResult? ValidateQuantities(int qtyPerBox, int plannedQuantity, int rowQuantity)
        {
            if (qtyPerBox <= 0)
                return Reject(ScanOutcome.InvalidInput, "Qty per box produk ini belum diatur. Scan tidak disimpan.");
            if (plannedQuantity <= 0 || rowQuantity <= 0)
                return Reject(ScanOutcome.InvalidInput, "Jumlah job belum valid. Scan tidak disimpan.");
            return null;
        }

        /// <summary>One scan at a time per job (date + line + barcode): app lock held until the transaction ends. False = busy.</summary>
        private static bool TryLockJob(SqlConnection con, SqlTransaction tx, DateTime tanggal, string lineCode, string barcode)
        {
            using var cmd = Command(con, tx,
                "DECLARE @r INT; " +
                "EXEC @r = sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000; " +
                "SELECT @r;");
            cmd.Parameters.AddWithValue("@res", "scan:" + tanggal.ToString("yyyyMMdd") + ":" + lineCode + ":" + barcode);
            return Convert.ToInt32(cmd.ExecuteScalar()) >= 0;
        }

        /// <summary>Scans already saved for the whole barcode (Total) and inside this row's sticker range (Row).</summary>
        private static (int Total, int Row) CountScansBefore(SqlConnection con, SqlTransaction tx, DateTime tanggal,
            string lineCode, string barcode, int rowFirstNo, int rowLastNo)
        {
            using var cmd = Command(con, tx,
                "SELECT COUNT(*), COUNT(CASE WHEN s.sticker_no >= @firstNo AND s.sticker_no <= @lastNo THEN 1 END) " +
                "FROM sticker_scan c JOIN print_sticker s ON s.id = c.print_sticker_id " +
                "WHERE s.tanggal = @tanggal AND s.map_code = @lp AND s.barcode = @barcode");
            AddJobParameters(cmd, tanggal, lineCode, barcode);
            cmd.Parameters.AddWithValue("@firstNo", rowFirstNo);
            cmd.Parameters.AddWithValue("@lastNo", rowLastNo);
            using var reader = cmd.ExecuteReader();
            reader.Read();
            return (reader.GetInt32(0), reader.GetInt32(1));
        }

        /// <summary>Written-off stickers of the whole barcode (Total) and inside this row's sticker range (Row).</summary>
        private static (int Total, int Row) CountWrittenOff(SqlConnection con, SqlTransaction tx, DateTime tanggal,
            string lineCode, string barcode, int rowFirstNo, int rowLastNo)
        {
            using var cmd = Command(con, tx,
                "SELECT COUNT(*), COUNT(CASE WHEN s.sticker_no >= @firstNo AND s.sticker_no <= @lastNo THEN 1 END) " +
                "FROM sticker_writeoff w JOIN print_sticker s ON s.id = w.print_sticker_id " +
                "WHERE s.tanggal = @tanggal AND s.map_code = @lp AND s.barcode = @barcode");
            AddJobParameters(cmd, tanggal, lineCode, barcode);
            cmd.Parameters.AddWithValue("@firstNo", rowFirstNo);
            cmd.Parameters.AddWithValue("@lastNo", rowLastNo);
            using var reader = cmd.ExecuteReader();
            reader.Read();
            return (reader.GetInt32(0), reader.GetInt32(1));
        }

        /// <summary>
        /// Closes the open box of a job by hand ("Tutup Box"): used when the job ended and no more scans will come
        /// (for example the last stickers were written off). Under the same job lock as a scan. A box with fewer scans
        /// than qty per box becomes a spare-part box, like the last box of a job. Returns the closed box, or null with
        /// <paramref name="error"/> set (no open box / busy).
        /// </summary>
        public static ScanResult? CloseOpenBox(DateTime tanggal, string lineCode, string barcode, string? checkerName, out string? error)
        {
            error = null;
            try
            {
                using var con = new SqlConnection(ConnectionString);
                con.Open();
                using var tx = con.BeginTransaction();
                if (!TryLockJob(con, tx, tanggal, lineCode, barcode))
                {
                    error = "Sistem sedang sibuk. Coba lagi.";
                    return null;
                }

                int boxId, qtyPerBox, scansInBox;
                using (var cmd = Command(con, tx,
                    "SELECT TOP (1) b.id, b.qty_per_box, (SELECT COUNT(*) FROM sticker_scan c WHERE c.box_id = b.id) " +
                    "FROM dbo.box b WHERE b.tanggal = @tanggal AND b.map_code = @lp AND b.barcode = @barcode AND b.closed_at IS NULL " +
                    "ORDER BY b.box_no DESC"))
                {
                    AddJobParameters(cmd, tanggal, lineCode, barcode);
                    using var r = cmd.ExecuteReader();
                    if (!r.Read())
                    {
                        error = "Tidak ada box yang terbuka.";
                        return null;
                    }
                    boxId = r.GetInt32(0);
                    qtyPerBox = r.GetInt32(1);
                    scansInBox = r.GetInt32(2);
                }
                if (scansInBox == 0)
                {
                    error = "Box yang terbuka masih kosong.";
                    return null;
                }

                CloseBox(con, tx, boxId, scansInBox < qtyPerBox, scansInBox, checkerName);
                int completedBoxes = CountCompletedBoxes(con, tx, tanggal, lineCode, barcode);
                string boxSerial = GetBoxSerial(con, tx, boxId);
                tx.Commit();
                return new ScanResult
                {
                    Outcome = ScanOutcome.Saved,
                    Message = "Box ditutup: " + scansInBox + "/" + qtyPerBox + ".",
                    CompletedBoxes = completedBoxes,
                    ScansInOpenBox = 0,
                    ScansInBox = scansInBox,
                    BoxSerial = boxSerial
                };
            }
            catch (SqlException ex)
            {
                AppLog.Error("Tutup box", ex);
                error = "Gagal menutup box: " + ex.Message;
                return null;
            }
        }

        /// <summary>
        /// The open box of this job, or a new one. Box name (stored in box.serial, the content of the box label QR):
        ///   B + yyMMdd + "." + line code + "." + barcode + "." + box number with 3 digits
        ///   e.g. B261119.E4.9CE.001  (a box number above 999 simply gets more digits).
        /// The line code is the same one DailyScheduler puts in the sticker serials (SerialCode: prefix + hex line number,
        /// the map code for a line without a prefix). When the line has no map code the name stays empty (NULL) instead of getting a wrong name. box_no is unique per job and the whole
        /// insert runs inside the job's application lock, so the name is unique too (UX_box_serial).
        /// </summary>
        private static int GetOrOpenBox(SqlConnection con, SqlTransaction tx, DateTime tanggal, string lineCode,
            string barcode, int qtyPerBox)
        {
            using var cmd = Command(con, tx,
                "SELECT TOP (1) id FROM dbo.box " +
                "WHERE tanggal = @tanggal AND map_code = @lp AND barcode = @barcode AND closed_at IS NULL " +
                "ORDER BY box_no DESC");
            AddJobParameters(cmd, tanggal, lineCode, barcode);
            object? value = cmd.ExecuteScalar();
            if (value != null && value != DBNull.Value)
                return Convert.ToInt32(value);

            string serialCode = GetSerialCode(con, tx, lineCode);
            cmd.Parameters.Clear();
            cmd.CommandText =
                "INSERT INTO dbo.box (tanggal, map_code, barcode, box_no, serial, qty_per_box, windows_user, machine_name) " +
                "OUTPUT INSERTED.id " +
                "SELECT @tanggal, @lp, @barcode, n.box_no, " +
                "       CASE WHEN m.map_code IS NULL THEN NULL " +
                "            ELSE N'B' + CONVERT(NVARCHAR(6), @tanggal, 12) + N'.' + @serialcode + N'.' + @barcode + N'.' + " +
                "                 CASE WHEN n.box_no < 1000 THEN RIGHT(N'00' + CAST(n.box_no AS NVARCHAR(10)), 3) " +
                "                      ELSE CAST(n.box_no AS NVARCHAR(10)) END " +
                "       END, " +
                "       @qty, @user, @machine " +
                "FROM (SELECT ISNULL(MAX(box_no), 0) + 1 AS box_no FROM dbo.box " +
                "      WHERE tanggal = @tanggal AND map_code = @lp AND barcode = @barcode) n " +
                "OUTER APPLY (SELECT NULLIF(LTRIM(RTRIM(map_code)), N'') AS map_code " +
                "            FROM dbo.line_production WHERE map_code = @lp) m";
            AddJobParameters(cmd, tanggal, lineCode, barcode);
            cmd.Parameters.AddWithValue("@serialcode", serialCode);
            cmd.Parameters.AddWithValue("@qty", qtyPerBox);
            cmd.Parameters.AddWithValue("@user", Environment.UserName);
            cmd.Parameters.AddWithValue("@machine", Environment.MachineName);
            return Convert.ToInt32(cmd.ExecuteScalar());
        }

        /// <summary>Saves the scan of one sticker into the box and returns how many scans the box now holds.</summary>
        private static int SaveScanInBox(SqlConnection con, SqlTransaction tx, long printStickerId, int boxId, string? checkerName)
        {
            using var cmd = Command(con, tx,
                "INSERT INTO sticker_scan (print_sticker_id, box_id, windows_user, machine_name) VALUES (@id, @box, @user, @machine); " +
                "SELECT COUNT(*) FROM sticker_scan WHERE box_id = @box;");
            cmd.Parameters.AddWithValue("@id", printStickerId);
            cmd.Parameters.AddWithValue("@box", boxId);
            cmd.Parameters.AddWithValue("@user", ScanUser(checkerName));
            cmd.Parameters.AddWithValue("@machine", Environment.MachineName);
            return Convert.ToInt32(cmd.ExecuteScalar());
        }

        /// <summary>
        /// A box closes when it is full, at the end of the job, or at the end of this schedule row.
        /// Spare-box carry-over is DISABLED for now: to bring it back (a short box keeps filling with the next row
        /// of the same barcode), drop "|| rowComplete" from the close rule.
        /// <paramref name="sparePart"/>: the box is short, or the row is marked SP in the schedule.
        /// </summary>
        private static bool ShouldCloseBox(int scansInBox, int qtyPerBox, int totalAfter, int plannedQuantity,
            int rowAfter, int rowQuantity, bool isSparePartRow, out bool sparePart)
        {
            bool jobComplete = totalAfter >= plannedQuantity;
            bool rowComplete = rowAfter >= rowQuantity;
            sparePart = scansInBox < qtyPerBox || (rowComplete && isSparePartRow);
            return scansInBox >= qtyPerBox || jobComplete || rowComplete;
        }

        /// <summary>
        /// Closes the box. A leftover (spare part) box keeps its real piece count, so box.qty_per_box = qty on the label.
        /// checker_name = the Checker on duty when the box closed, so Terima Box shows who is responsible even when the
        /// label never printed. A print later overwrites it with the Checker on the label.
        /// </summary>
        private static void CloseBox(SqlConnection con, SqlTransaction tx, int boxId, bool sparePart, int scansInBox, string? checkerName)
        {
            using var cmd = Command(con, tx,
                "UPDATE dbo.box SET closed_at = SYSDATETIME(), spare_part = @sparePart, " +
                "qty_per_box = CASE WHEN @sparePart = 1 AND @scans < qty_per_box THEN @scans ELSE qty_per_box END, " +
                "checker_name = COALESCE(checker_name, @checker) WHERE id = @box");
            cmd.Parameters.AddWithValue("@sparePart", sparePart);
            cmd.Parameters.AddWithValue("@scans", scansInBox);
            cmd.Parameters.AddWithValue("@checker",
                string.IsNullOrWhiteSpace(checkerName) ? DBNull.Value : checkerName.Trim());
            cmd.Parameters.AddWithValue("@box", boxId);
            cmd.ExecuteNonQuery();
        }

        private static int CountCompletedBoxes(SqlConnection con, SqlTransaction tx, DateTime tanggal, string lineCode, string barcode)
        {
            using var cmd = Command(con, tx,
                "SELECT COUNT(*) FROM dbo.box WHERE tanggal = @tanggal AND map_code = @lp " +
                "AND barcode = @barcode AND closed_at IS NOT NULL");
            AddJobParameters(cmd, tanggal, lineCode, barcode);
            return Convert.ToInt32(cmd.ExecuteScalar());
        }

        private static string GetBoxSerial(SqlConnection con, SqlTransaction tx, int boxId)
        {
            using var cmd = Command(con, tx, "SELECT serial FROM dbo.box WHERE id = @box");
            cmd.Parameters.AddWithValue("@box", boxId);
            object? v = cmd.ExecuteScalar();
            return v != null && v != DBNull.Value ? Convert.ToString(v) ?? "" : "";
        }
    }
}
