using Microsoft.Data.SqlClient;

namespace LineProductionWPF
{
    public static partial class SchedulerDb
    {
        public sealed record BoxLabelData(
            string Customer,
            string Model,
            string JobNo,
            string PartNumber,
            string ProductName,
            int QtyPerBox,
            string BoxSerial,
            string LineName,
            DateTime ProdDate,
            bool QrModelPartNumber,
            bool SparePart,
            bool Trial,
            bool SubAssy = false,
            string PosisiPart = "",
            string Note = "");

        public static BoxLabelData? LoadBoxForReprint(string boxSerial, string lineCode)
        {
            boxSerial = (boxSerial ?? "").Trim();
            if (boxSerial.Length == 0) return null;

            using var con = new SqlConnection(ConnectionString);
            con.Open();
            if (LoadSubAssyBoxForReprint(con, boxSerial, lineCode) is { } subAssyBox) return subAssyBox;

            using var cmd = con.CreateCommand();
            cmd.CommandText =
                "SELECT TOP (1) " +
                "  ISNULL(p.customer, N''), COALESCE(p.model, sa.model, N''), ISNULL(p.job_no, N''), " +
                "  COALESCE(p.part_number_code, p.part_number, b.barcode), COALESCE(p.product_name, sa.item_name, N''), " +
                "  COALESCE(NULLIF((SELECT COUNT(*) FROM dbo.sticker_scan ss WHERE ss.box_id = b.id), 0), b.qty_per_box, p.qty_per_box, sa.qty_per_box, 0), b.serial, ISNULL(lp.name, N''), b.tanggal, " +
                "  ISNULL(p.qr_model_part_number, 0), b.spare_part, b.trial " +
                "FROM dbo.box b " +
                "LEFT JOIN dbo.product p ON p.barcode = b.barcode " +
                SubAssyApply("b.barcode") +
                "LEFT JOIN dbo.line_production lp ON lp.map_code = b.map_code " +
                "WHERE b.serial = @serial AND b.map_code = @lp";
            cmd.Parameters.AddWithValue("@serial", boxSerial);
            cmd.Parameters.AddWithValue("@lp", lineCode);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;

            return new BoxLabelData(
                Customer: r.GetString(0).Trim(),
                Model: r.GetString(1).Trim(),
                JobNo: r.GetString(2).Trim(),
                PartNumber: r.GetString(3).Trim(),
                ProductName: r.GetString(4).Trim(),
                QtyPerBox: Convert.ToInt32(r.GetValue(5)),   // works for int / smallint / decimal columns
                BoxSerial: r.GetString(6).Trim(),
                LineName: r.GetString(7).Trim(),
                ProdDate: r.GetDateTime(8),
                QrModelPartNumber: Convert.ToBoolean(r.GetValue(9)),
                SparePart: Convert.ToBoolean(r.GetValue(10)),
                Trial: Convert.ToBoolean(r.GetValue(11)));
        }

        /// <summary>True when this box of the line exists but is not closed yet (dbo.box.closed_at IS NULL).</summary>
        public static bool IsBoxOpen(string boxSerial, string lineCode)
        {
            boxSerial = (boxSerial ?? "").Trim();
            if (boxSerial.Length == 0) return false;
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT TOP (1) 1 FROM dbo.box WHERE serial = @serial AND map_code = @lp AND closed_at IS NULL";
            cmd.Parameters.AddWithValue("@serial", boxSerial);
            cmd.Parameters.AddWithValue("@lp", lineCode);
            return cmd.ExecuteScalar() != null;
        }

        public static List<ScannedBoxRow> LoadCompletedBoxes(DateTime tanggal, string lineCode)
        {
            var list = new List<ScannedBoxRow>();
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText =
                "SELECT b.serial, " +
                "       COALESCE(p.part_number_code, p.part_number, b.barcode), " +
                "       COALESCE(p.model, sa.model, N''), " +
                "       COALESCE(p.position, sa.position, N''), " +
                "       COALESCE(p.part, sa.part, N''), " +
                "       b.closed_at AS closed_at, " +
                "       b.print_count, " +
                "       ISNULL(bp.reprint_count, 0), " +
                "       ISNULL(bp.reprint_reason, N''), " +
                "       ISNULL(b.checker_name, N''), " +
                // Qty on the label: the pieces really scanned into the box (a leftover box holds fewer), same as Cetak Ulang.
                "       COALESCE(NULLIF((SELECT COUNT(*) FROM dbo.sticker_scan ss WHERE ss.box_id = b.id), 0), b.qty_per_box, 0), " +
                "       b.spare_part, b.trial, b.id " +
                "FROM dbo.box b " +
                "LEFT JOIN dbo.product p ON p.barcode = b.barcode " +
                SubAssyApply("b.barcode") +
                "OUTER APPLY (SELECT TOP (1) reprint_count, reprint_reason " +
                "             FROM dbo.box_print_job WHERE box_id = b.id ORDER BY id DESC) bp " +
                "WHERE b.tanggal = @tanggal AND b.map_code = @lp AND b.closed_at IS NOT NULL " +
                "UNION ALL " +
                SubAssyCompletedBoxes +
                "ORDER BY closed_at DESC, id DESC";
            cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
            cmd.Parameters.AddWithValue("@lp", lineCode);
            cmd.CommandTimeout = 30;

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                DateTime closedAt = r.GetDateTime(5);
                int printCount = Convert.ToInt32(r.GetValue(6));

                list.Add(new ScannedBoxRow
                {
                    BoxSerial = r.GetString(0).Trim(),
                    PartNumber = r.GetString(1).Trim(),
                    Model = r.GetString(2).Trim(),
                    PosisiPart = KanbanJob.JoinPosisiPart(r.GetString(3).Trim(), r.GetString(4).Trim()),
                    JamTutupBox = closedAt.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                    PrintedInDb = printCount > 0,
                    ReprintCount = Convert.ToInt32(r.GetValue(7)),
                    ReprintReason = r.GetString(8).Trim(),
                    CheckerName = r.GetString(9).Trim(),
                    Qty = Convert.ToInt32(r.GetValue(10)),
                    IsSparePart = Convert.ToBoolean(r.GetValue(11)),
                    IsTrial = Convert.ToBoolean(r.GetValue(12))
                });
            }
            return list;
        }

        /// <summary>
        /// Saves one box label print (sql/010_box_print_job.sql in DailyScheduler): adds a box_print_job row and
        /// updates the counters on dbo.box. Like print_job: the first print of a box has is_reprint = 0 and
        /// reason/note NULL (even when it was printed from Cetak Ulang because the auto-print was skipped);
        /// every later print is a reprint with reprint_count 1, 2, ... and needs a reason.
        /// Call only AFTER the label really printed. Returns false when the box is not found.
        /// </summary>
        public static bool RecordBoxPrint(string boxSerial, string lineCode, string checkerName, string? printer,
                                          string? reason, string? note, BoxSpecialChange? change = null)
        {
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var tx = con.BeginTransaction();

            // Sub Assy boxes keep their print data in their own table.
            if (RecordSubAssyBoxPrint(con, tx, boxSerial, lineCode, checkerName, printer, reason, note, change))
            {
                tx.Commit();
                return true;
            }

            int boxId, printCount;
            using (var cmd = Command(con, tx,
                "SELECT id, print_count FROM dbo.box WITH (UPDLOCK, HOLDLOCK) WHERE serial = @serial AND map_code = @lp"))
            {
                cmd.Parameters.AddWithValue("@serial", boxSerial);
                cmd.Parameters.AddWithValue("@lp", lineCode);
                using var r = cmd.ExecuteReader();
                if (!r.Read()) return false;
                boxId = r.GetInt32(0);
                printCount = r.GetInt32(1);
            }

            bool isReprint = printCount > 0;
            int jobId;
            using (var cmd = Command(con, tx,
                "INSERT INTO dbo.box_print_job (box_id, printer, is_reprint, reprint_count, reprint_reason, reprint_note, " +
                "                               checker_name, windows_user, machine_name) " +
                "OUTPUT INSERTED.id " +
                "VALUES (@box, @printer, @isReprint, @count, @reason, @note, @checker, @user, @machine)"))
            {
                cmd.Parameters.AddWithValue("@box", boxId);
                cmd.Parameters.AddWithValue("@printer", (object?)Trunc(printer, 256) ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@isReprint", isReprint);
                cmd.Parameters.AddWithValue("@count", printCount);   // 0 = first print, 1 = first reprint, ...
                cmd.Parameters.AddWithValue("@reason", isReprint ? (object?)Trunc(reason ?? "-", 100) ?? DBNull.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@note", isReprint ? (object?)Trunc(note, 500) ?? DBNull.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@checker", Trunc(checkerName ?? "", 100) ?? "");
                cmd.Parameters.AddWithValue("@user", Trunc(Environment.UserName, 100) ?? "");
                cmd.Parameters.AddWithValue("@machine", Trunc(Environment.MachineName, 100) ?? "");
                jobId = Convert.ToInt32(cmd.ExecuteScalar());
            }

            // Spare Part / Trial from Cetak Ulang: saved together with the reprint, so the label and the database never disagree.
            if (change != null) ApplySpecialChange(con, tx, boxId, change, checkerName);

            using (var cmd = Command(con, tx,
                "UPDATE dbo.box SET print_count = print_count + 1, checker_name = @checker, " +
                "  first_printed_at = ISNULL(first_printed_at, SYSDATETIME()), last_printed_at = SYSDATETIME(), " +
                "  first_print_job_id = ISNULL(first_print_job_id, @job), last_print_job_id = @job " +
                "WHERE id = @box"))
            {
                cmd.Parameters.AddWithValue("@checker", Trunc(checkerName ?? "", 100) ?? "");
                cmd.Parameters.AddWithValue("@job", jobId);
                cmd.Parameters.AddWithValue("@box", boxId);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
            return true;
        }

        /// <summary>dbo.box.print_count of a box of this line (0 = label never printed), or null when the box is not found.</summary>
        public static int? GetBoxPrintCount(string boxSerial, string lineCode)
        {
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText =
                "SELECT print_count FROM dbo.box WHERE serial = @serial AND map_code = @lp " +
                "UNION ALL SELECT print_count FROM dbo.box_sub_assy WHERE serial = @serial AND map_code = @lp";
            cmd.Parameters.AddWithValue("@serial", boxSerial);
            cmd.Parameters.AddWithValue("@lp", lineCode);
            object? v = cmd.ExecuteScalar();
            return v == null || v is DBNull ? null : Convert.ToInt32(v);
        }

        /// <summary>One piece (sticker_scan row) of a box, for the Trial list in Cetak Ulang.</summary>
        public sealed record BoxPiece(long ScanId, string Sticker, bool IsTrial);

        /// <summary>Spare Part / Trial state of a box (sql/017, sql/018 in DailyScheduler).</summary>
        public sealed record BoxSpecialState(int BoxId, int PrintCount, bool SparePart, bool Trial, string? TrialNote, List<BoxPiece> Pieces,
                                             bool IsSubAssy = false);

        /// <summary>
        /// What Cetak Ulang changes. SparePart null = leave as is. TrialScanIds null = leave Trial as is;
        /// an empty list removes Trial from the box.
        /// </summary>
        public sealed record BoxSpecialChange(bool? SparePart, IReadOnlyCollection<long>? TrialScanIds, string? TrialNote);

        public static BoxSpecialState? LoadBoxSpecialState(string boxSerial, string lineCode)
        {
            boxSerial = (boxSerial ?? "").Trim();
            if (boxSerial.Length == 0) return null;
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            if (LoadSubAssyBoxState(con, boxSerial, lineCode) is { } subAssyState) return subAssyState;

            int boxId, printCount;
            bool sparePart, trial;
            string? trialNote;
            using (var cmd = con.CreateCommand())
            {
                cmd.CommandText = "SELECT id, print_count, spare_part, trial, trial_note FROM dbo.box WHERE serial = @serial AND map_code = @lp";
                cmd.Parameters.AddWithValue("@serial", boxSerial);
                cmd.Parameters.AddWithValue("@lp", lineCode);
                using var r = cmd.ExecuteReader();
                if (!r.Read()) return null;
                boxId = r.GetInt32(0);
                printCount = Convert.ToInt32(r.GetValue(1));
                sparePart = Convert.ToBoolean(r.GetValue(2));
                trial = Convert.ToBoolean(r.GetValue(3));
                trialNote = r.IsDBNull(4) ? null : r.GetString(4);
            }

            var pieces = new List<BoxPiece>();
            using (var cmd = con.CreateCommand())
            {
                cmd.CommandText =
                    "SELECT ss.id, ISNULL(ps.serial, N''), CASE WHEN t.id IS NULL THEN 0 ELSE 1 END " +
                    "FROM dbo.sticker_scan ss " +
                    "LEFT JOIN dbo.print_sticker ps ON ps.id = ss.print_sticker_id " +
                    "LEFT JOIN dbo.box_trial_item t ON t.sticker_scan_id = ss.id " +
                    "WHERE ss.box_id = @box ORDER BY ss.id";
                cmd.Parameters.AddWithValue("@box", boxId);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    pieces.Add(new BoxPiece(r.GetInt64(0), r.GetString(1).Trim(), Convert.ToInt32(r.GetValue(2)) == 1));
            }
            return new BoxSpecialState(boxId, printCount, sparePart, trial, trialNote, pieces);
        }

        private static void ApplySpecialChange(SqlConnection con, SqlTransaction tx, int boxId, BoxSpecialChange change, string? checkerName)
        {
            if (change.SparePart.HasValue)
            {
                using var cmd = Command(con, tx, "UPDATE dbo.box SET spare_part = @sp WHERE id = @box");
                cmd.Parameters.AddWithValue("@sp", change.SparePart.Value);
                cmd.Parameters.AddWithValue("@box", boxId);
                cmd.ExecuteNonQuery();
            }

            if (change.TrialScanIds == null) return;

            // The Trial pieces are replaced as a whole.
            using (var cmd = Command(con, tx, "DELETE FROM dbo.box_trial_item WHERE box_id = @box"))
            {
                cmd.Parameters.AddWithValue("@box", boxId);
                cmd.ExecuteNonQuery();
            }
            foreach (long scanId in change.TrialScanIds)
            {
                // only pieces that really are in this box
                using var cmd = Command(con, tx,
                    "INSERT INTO dbo.box_trial_item (box_id, sticker_scan_id, checker_name, windows_user, machine_name) " +
                    "SELECT @box, ss.id, @checker, @user, @machine FROM dbo.sticker_scan ss WHERE ss.id = @scan AND ss.box_id = @box");
                cmd.Parameters.AddWithValue("@box", boxId);
                cmd.Parameters.AddWithValue("@scan", scanId);
                cmd.Parameters.AddWithValue("@checker", Trunc(checkerName ?? "", 100) ?? "");
                cmd.Parameters.AddWithValue("@user", Trunc(Environment.UserName, 100) ?? "");
                cmd.Parameters.AddWithValue("@machine", Trunc(Environment.MachineName, 100) ?? "");
                cmd.ExecuteNonQuery();
            }
            bool trial = change.TrialScanIds.Count > 0;
            using (var cmd = Command(con, tx,
                "UPDATE dbo.box SET trial = @trial, trial_note = @note, trial_set_at = SYSDATETIME(), trial_set_by = @checker WHERE id = @box"))
            {
                cmd.Parameters.AddWithValue("@trial", trial);
                cmd.Parameters.AddWithValue("@note", trial && !string.IsNullOrWhiteSpace(change.TrialNote)
                    ? (object)Trunc(change.TrialNote!.Trim(), 500)! : DBNull.Value);
                cmd.Parameters.AddWithValue("@checker", Trunc(checkerName ?? "", 100) ?? "");
                cmd.Parameters.AddWithValue("@box", boxId);
                cmd.ExecuteNonQuery();
            }
        }

        private static string? Trunc(string? value, int max) =>
            value == null ? null : (value.Length <= max ? value : value.Substring(0, max));

        public static List<string> GetBoxScans(string lineCode, string boxSerial)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(boxSerial)) return result;
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var cmd = new SqlCommand(
                "SELECT ps.serial " +
                "FROM dbo.box b " +
                "JOIN dbo.sticker_scan ss ON ss.box_id = b.id " +
                "JOIN dbo.print_sticker ps ON ps.id = ss.print_sticker_id " +
                "WHERE b.map_code = @lp AND b.serial = @serial " +
                "ORDER BY ss.id", con);
            cmd.Parameters.AddWithValue("@lp", lineCode);
            cmd.Parameters.AddWithValue("@serial", boxSerial);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!r.IsDBNull(0)) result.Add(r.GetString(0));
            }
            return result;
        }
    }
}
