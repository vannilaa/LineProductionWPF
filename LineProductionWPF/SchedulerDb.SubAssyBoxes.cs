using Microsoft.Data.SqlClient;

namespace LineProductionWPF
{
    // Sub Assy boxes live in dbo.box_sub_assy (sql/026 in DailyScheduler), including their print / reprint data.
    // They have no scanned pieces, so there is no per-piece Trial.
    public static partial class SchedulerDb
    {
        /// <summary>Second half of LoadCompletedBoxes: same columns, in the same order.</summary>
        private static readonly string SubAssyCompletedBoxes =
            "SELECT b.serial, b.barcode, ISNULL(sa.model, N''), ISNULL(sa.position, N''), ISNULL(sa.part, N''), " +
            "       b.closed_at, b.print_count, b.reprint_count, ISNULL(b.reprint_reason, N''), ISNULL(b.checker_name, N''), " +
            "       b.qty_per_box, b.spare_part, CAST(0 AS BIT), b.id " +
            "FROM dbo.box_sub_assy b " +
            "OUTER APPLY (SELECT TOP (1) x.model, x.position, x.part FROM dbo.product_sub_assy x WHERE x.item_code = b.barcode) sa " +
            "WHERE b.tanggal = @tanggal AND b.map_code = @lp ";

        private static BoxLabelData? LoadSubAssyBoxForReprint(SqlConnection con, string boxSerial, string lineCode)
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText =
                "SELECT TOP (1) ISNULL(sa.model, N''), b.barcode, ISNULL(sa.item_name, N''), b.qty_per_box, b.serial, " +
                "       ISNULL(lp.name, N''), b.tanggal, b.spare_part, ISNULL(sa.position, N''), ISNULL(sa.part, N''), ISNULL(sa.note, N'') " +
                "FROM dbo.box_sub_assy b " +
                "OUTER APPLY (SELECT TOP (1) x.model, x.item_name, x.position, x.part, x.note FROM dbo.product_sub_assy x WHERE x.item_code = b.barcode) sa " +
                "LEFT JOIN dbo.line_production lp ON lp.map_code = b.map_code " +
                "WHERE b.serial = @serial AND b.map_code = @lp";
            cmd.Parameters.AddWithValue("@serial", boxSerial);
            cmd.Parameters.AddWithValue("@lp", lineCode);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;

            return new BoxLabelData(
                Customer: "",
                Model: r.GetString(0).Trim(),
                JobNo: "",
                PartNumber: r.GetString(1).Trim(),
                ProductName: r.GetString(2).Trim(),
                QtyPerBox: r.GetInt32(3),
                BoxSerial: r.GetString(4).Trim(),
                LineName: r.GetString(5).Trim(),
                ProdDate: r.GetDateTime(6),
                QrModelPartNumber: false,
                SparePart: r.GetBoolean(7),
                Trial: false,
                SubAssy: true,
                PosisiPart: new KanbanJob { Posisi = r.GetString(8).Trim(), Part = r.GetString(9).Trim() }.PosisiPart,
                Note: r.GetString(10).Trim());
        }

        private static BoxSpecialState? LoadSubAssyBoxState(SqlConnection con, string boxSerial, string lineCode)
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT id, print_count, spare_part FROM dbo.box_sub_assy WHERE serial = @serial AND map_code = @lp";
            cmd.Parameters.AddWithValue("@serial", boxSerial);
            cmd.Parameters.AddWithValue("@lp", lineCode);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return new BoxSpecialState(r.GetInt32(0), r.GetInt32(1), r.GetBoolean(2), false, null, new List<BoxPiece>(), IsSubAssy: true);
        }

        /// <summary>
        /// RecordBoxPrint for a Sub Assy box: same first print / reprint rules, all kept on the box row; print_history
        /// gets one line per print. Returns false when the serial is not a Sub Assy box of this line.
        /// </summary>
        private static bool RecordSubAssyBoxPrint(SqlConnection con, SqlTransaction tx, string boxSerial, string lineCode,
            string checkerName, string? printer, string? reason, string? note, BoxSpecialChange? change)
        {
            int boxId, printCount;
            using (var cmd = Command(con, tx,
                "SELECT id, print_count FROM dbo.box_sub_assy WITH (UPDLOCK, HOLDLOCK) WHERE serial = @serial AND map_code = @lp"))
            {
                cmd.Parameters.AddWithValue("@serial", boxSerial);
                cmd.Parameters.AddWithValue("@lp", lineCode);
                using var r = cmd.ExecuteReader();
                if (!r.Read()) return false;
                boxId = r.GetInt32(0);
                printCount = r.GetInt32(1);
            }

            bool isReprint = printCount > 0;
            string? savedReason = isReprint ? Trunc(reason ?? "-", 100) : null;
            string? savedNote = isReprint ? Trunc(note, 500) : null;
            string checker = Trunc(checkerName ?? "", 100) ?? "";
            string history = string.Join(" | ",
                isReprint ? "cetak ulang " + printCount : "cetak pertama",
                savedReason ?? "-", savedNote ?? "-", checker, printer ?? "-", Environment.MachineName);

            using (var cmd = Command(con, tx,
                "UPDATE dbo.box_sub_assy SET print_count = print_count + 1, checker_name = @checker, printer = @printer, " +
                "  first_printed_at = ISNULL(first_printed_at, SYSDATETIME()), last_printed_at = SYSDATETIME(), " +
                "  reprint_count = @count, reprint_reason = @reason, reprint_note = @note, " +
                "  spare_part = ISNULL(@sp, spare_part), " +
                "  print_history = ISNULL(print_history, N'') + CONVERT(NVARCHAR(19), SYSDATETIME(), 120) + N' | ' + @history + NCHAR(13) + NCHAR(10) " +
                "WHERE id = @box"))
            {
                cmd.Parameters.AddWithValue("@checker", checker);
                cmd.Parameters.AddWithValue("@printer", (object?)Trunc(printer, 256) ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@count", printCount);   // 0 = first print, 1 = first reprint, ...
                cmd.Parameters.AddWithValue("@reason", (object?)savedReason ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@note", (object?)savedNote ?? DBNull.Value);
                cmd.Parameters.Add("@sp", System.Data.SqlDbType.Bit).Value = (object?)change?.SparePart ?? DBNull.Value;
                cmd.Parameters.AddWithValue("@history", history);
                cmd.Parameters.AddWithValue("@box", boxId);
                cmd.ExecuteNonQuery();
            }
            return true;
        }
    }
}
