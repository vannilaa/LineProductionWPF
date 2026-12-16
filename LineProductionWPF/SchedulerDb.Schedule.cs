using Microsoft.Data.SqlClient;

namespace LineProductionWPF
{
    public static partial class SchedulerDb
    {
        public static List<KanbanLine> LoadLines()
        {
            var list = new List<KanbanLine>();
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT map_code, name, old_name FROM line_production ORDER BY name";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new KanbanLine { MapCode = r.GetString(0), Name = r.GetString(1), OldName = r.IsDBNull(2) ? "" : r.GetString(2).Trim() });
            return list;
        }

        /// <summary>Only the lines that have a saved schedule on this date (what the line picker offers).</summary>
        public static List<KanbanLine> LoadScheduledLines(DateTime tanggal)
        {
            var list = new List<KanbanLine>();
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText =
                "SELECT DISTINCT lp.map_code, lp.name, lp.old_name FROM schedule s " +
                "JOIN line_production lp ON lp.map_code = s.map_code " +
                "WHERE s.tanggal = @tanggal ORDER BY lp.name";
            cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new KanbanLine { MapCode = r.GetString(0), Name = r.GetString(1), OldName = r.IsDBNull(2) ? "" : r.GetString(2).Trim() });
            return list;
        }

        /// <summary>Lines whose schedule of this date has Sub Assy items only (item codes of product_sub_assy): the Container picker.</summary>
        public static List<KanbanLine> LoadScheduledSubAssyLines(DateTime tanggal)
        {
            var list = new List<KanbanLine>();
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText =
                "SELECT DISTINCT lp.map_code, lp.name, lp.old_name FROM schedule s " +
                "JOIN line_production lp ON lp.map_code = s.map_code " +
                "JOIN schedule_item i ON i.schedule_id = s.id " +
                "WHERE s.tanggal = @tanggal " +
                "  AND EXISTS (SELECT 1 FROM dbo.product_sub_assy x WHERE x.item_code = i.barcode) " +
                "  AND NOT EXISTS (SELECT 1 FROM dbo.product p WHERE p.barcode = i.barcode) " +
                "ORDER BY lp.name";
            cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new KanbanLine { MapCode = r.GetString(0), Name = r.GetString(1), OldName = r.IsDBNull(2) ? "" : r.GetString(2).Trim() });
            return list;
        }

        /// <summary>The jobs of this date + line in schedule order, each with its scanned count. Empty = no schedule saved.</summary>
        public static List<KanbanJob> LoadJobs(DateTime tanggal, string lineCode)
        {
            var list = new List<KanbanJob>();
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var cmd = con.CreateCommand();
            // SAME BARCODE IN MORE THAN ONE ROW of the schedule: the stickers of a barcode are ONE pool numbered in schedule
            // order (row 1 = 1..J1, row 2 = J1+1..J1+J2, ... as DailyScheduler prints them). Each row counts only the scans
            // of its own range; the LAST row of a barcode also takes everything above, so a barcode used once counts all
            // its stickers, as before. Boxes stay per barcode (ASSUMPTION, see RecordStickerScan).
            cmd.CommandText =
                "WITH items AS ( " +
                "  SELECT i.urutan, i.barcode, i.jumlah, s.tanggal, s.map_code, s.created_at, s.version, i.added_at, i.start_time, i.cetak_box, i.is_spare_part, " +
                "         SUM(i.jumlah) OVER (PARTITION BY i.barcode ORDER BY i.urutan ROWS UNBOUNDED PRECEDING) - i.jumlah AS first_off, " +
                "         CAST(ROW_NUMBER() OVER (PARTITION BY i.barcode ORDER BY i.urutan) AS INT) AS occurrence, " +
                "         COUNT(*) OVER (PARTITION BY i.barcode) AS same_rows, " +
                "         SUM(i.jumlah) OVER (PARTITION BY i.barcode) AS barcode_total " +
                "  FROM schedule s " +
                "  JOIN schedule_item i ON i.schedule_id = s.id " +
                "  WHERE s.tanggal = @tanggal AND s.map_code = @lp) " +
                "SELECT it.urutan, it.barcode, it.jumlah, " +
                "       COALESCE(p.part_number_code, p.part_number, sa.item_code), p.job_no, COALESCE(p.position, sa.position), COALESCE(p.target_per_jam, sa.target_per_jam), " +
                "       ISNULL(sc.cnt, 0) + ISNULL(bx.qty, 0), COALESCE(p.qty_per_box, sa.qty_per_box, 0), COALESCE(p.part, sa.part), " +
                "       CASE WHEN it.jumlah > 0 THEN ((it.jumlah - 1) / CASE WHEN COALESCE(p.qty_per_box, sa.qty_per_box) > 0 THEN COALESCE(p.qty_per_box, sa.qty_per_box) ELSE 1 END) + 1 ELSE 0 END, " +
                "       (SELECT COUNT(*) FROM dbo.box b WHERE b.tanggal = it.tanggal AND b.map_code = it.map_code " +
                "          AND b.barcode = it.barcode AND b.closed_at IS NOT NULL) " +
                "       + (SELECT COUNT(*) FROM dbo.box_sub_assy b WHERE b.tanggal = it.tanggal AND b.map_code = it.map_code " +
                "          AND b.barcode = it.barcode), " +
                "       (SELECT COUNT(*) FROM sticker_scan c JOIN dbo.box b ON b.id = c.box_id WHERE b.tanggal = it.tanggal " +
                "          AND b.map_code = it.map_code AND b.barcode = it.barcode AND b.closed_at IS NULL), " +
                "       p.customer, " +
                "       it.first_off, it.occurrence, it.same_rows, it.barcode_total, it.created_at, COALESCE(sc.last_at, bx.last_at), " +
                "       (SELECT TOP (1) b.serial FROM dbo.box b WHERE b.tanggal = it.tanggal AND b.map_code = it.map_code " +
                "          AND b.barcode = it.barcode AND b.closed_at IS NULL ORDER BY b.box_no DESC), " +
                "       it.version, COALESCE(p.model, sa.model), it.added_at, it.start_time, COALESCE(p.product_name, sa.item_name), ISNULL(p.qr_model_part_number, 0), it.cetak_box, it.is_spare_part, " +
                "       CAST(CASE WHEN sa.item_code IS NULL THEN 0 ELSE 1 END AS BIT), sa.note, ISNULL(wo.cnt, 0) " +
                "FROM items it " +
                "LEFT JOIN product p ON p.barcode = it.barcode " +
                SubAssyApply("it.barcode") +
                SubAssyRowBoxes +
                "OUTER APPLY (SELECT COUNT(c.id) AS cnt, MAX(c.scanned_at) AS last_at " +
                "             FROM print_sticker ps JOIN sticker_scan c ON c.print_sticker_id = ps.id " +
                "             WHERE ps.tanggal = it.tanggal AND ps.map_code = it.map_code AND ps.barcode = it.barcode " +
                "               AND ps.sticker_no > it.first_off " +
                "               AND (ps.sticker_no <= it.first_off + it.jumlah OR it.occurrence = it.same_rows)) sc " +
                "OUTER APPLY (SELECT COUNT(w.print_sticker_id) AS cnt " +
                "             FROM print_sticker ps JOIN sticker_writeoff w ON w.print_sticker_id = ps.id " +
                "             WHERE ps.tanggal = it.tanggal AND ps.map_code = it.map_code AND ps.barcode = it.barcode " +
                "               AND ps.sticker_no > it.first_off " +
                "               AND (ps.sticker_no <= it.first_off + it.jumlah OR it.occurrence = it.same_rows)) wo " +
                "ORDER BY it.urutan";
            cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
            cmd.Parameters.AddWithValue("@lp", lineCode);
            cmd.CommandTimeout = 30;

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                int firstOffset = r.GetInt32(14);
                int occurrence = r.GetInt32(15);
                int sameRows = r.GetInt32(16);
                list.Add(new KanbanJob
                {
                    Urutan = r.GetInt32(0),
                    Barcode = r.GetString(1),
                    Jumlah = r.GetInt32(2),
                    PartNumber = r.IsDBNull(3) ? "-" : r.GetString(3),
                    JobNo = r.IsDBNull(4) ? "-" : r.GetString(4),
                    Posisi = r.IsDBNull(5) ? "-" : r.GetString(5),
                    Target = r.IsDBNull(6) ? 0 : r.GetInt32(6),
                    Discan = r.GetInt32(7),
                    QtyPerBox = r.GetInt32(8),
                    Part = r.IsDBNull(9) ? "" : r.GetString(9),
                    BoxesRequired = r.GetInt32(10),
                    CompletedBoxes = r.GetInt32(11),
                    OpenBoxScans = r.GetInt32(12),
                    Customer = r.IsDBNull(13) ? "" : r.GetString(13).Trim(),
                    FirstNo = firstOffset + 1,
                    LastNo = occurrence == sameRows ? int.MaxValue : firstOffset + r.GetInt32(2),
                    Occurrence = occurrence,
                    SameBarcodeRows = sameRows,
                    BarcodeTotalJumlah = r.GetInt32(17),
                    ScheduleCreatedAt = r.IsDBNull(18) ? null : r.GetDateTime(18),
                    LastScanAt = r.IsDBNull(19) ? null : r.GetDateTime(19),
                    OpenBoxSerial = r.IsDBNull(20) ? "" : r.GetString(20),
                    ScheduleVersion = r.GetInt32(21),
                    Model = r.IsDBNull(22) ? "" : r.GetString(22).Trim(),
                    AddedAt = r.IsDBNull(23) ? null : r.GetDateTime(23),
                    StartTime = r.IsDBNull(24) ? null : r.GetTimeSpan(24),
                    ProductName = r.IsDBNull(25) ? "" : r.GetString(25).Trim(),
                    QrModelPartNumber = Convert.ToBoolean(r.GetValue(26)),
                    CetakBox = Convert.ToBoolean(r.GetValue(27)),
                    IsSparePart = Convert.ToBoolean(r.GetValue(28)),
                    IsSubAssy = r.GetBoolean(29),
                    Note = r.IsDBNull(30) ? "" : r.GetString(30).Trim(),
                    Dihapus = r.GetInt32(31)
                });
            }
            return list;
        }

        /// <summary>
        /// Scans of the day per schedule row per clock hour (key: barcode, urutan, hour 0-23 of scanned_at): the "Actual" of the
        /// per-hour table. A scan belongs to the row whose sticker numbers it falls in (same ranges as LoadJobs); urutan 0 =
        /// no row of the schedule has that sticker number any more (row deleted).
        /// </summary>
        /// <param name="products">Part number / model / posisi of every scanned barcode from dbo.product, for scans of a part
        /// that is no longer in the schedule (row deleted), so the per-hour tab shows its name and not just the barcode.</param>
        public static Dictionary<(string Barcode, int Urutan, int Hour), int> LoadHourlyScans(DateTime tanggal, string lineCode,
                                                                                 out Dictionary<string, KanbanJob> products)
        {
            var result = new Dictionary<(string, int, int), int>();
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText =
                "WITH items AS ( " +
                "  SELECT i.urutan, i.barcode, i.jumlah, " +
                "         SUM(i.jumlah) OVER (PARTITION BY i.barcode ORDER BY i.urutan ROWS UNBOUNDED PRECEDING) - i.jumlah AS first_off, " +
                "         ROW_NUMBER() OVER (PARTITION BY i.barcode ORDER BY i.urutan) AS occurrence, " +
                "         COUNT(*) OVER (PARTITION BY i.barcode) AS same_rows " +
                "  FROM schedule s JOIN schedule_item i ON i.schedule_id = s.id " +
                "  WHERE s.tanggal = @tanggal AND s.map_code = @lp) " +
                "SELECT ps.barcode, ISNULL(it.urutan, 0), DATEPART(HOUR, c.scanned_at), COUNT(*), " +
                "       MAX(COALESCE(p.part_number_code, p.part_number, sa.item_code)), MAX(COALESCE(p.model, sa.model)), MAX(COALESCE(p.position, sa.position)), MAX(COALESCE(p.part, sa.part)) " +
                "FROM print_sticker ps JOIN sticker_scan c ON c.print_sticker_id = ps.id " +
                "LEFT JOIN product p ON p.barcode = ps.barcode " +
                SubAssyApply("ps.barcode") +
                "OUTER APPLY (SELECT TOP (1) x.urutan FROM items x WHERE x.barcode = ps.barcode AND ps.sticker_no > x.first_off " +
                "             AND (ps.sticker_no <= x.first_off + x.jumlah OR x.occurrence = x.same_rows) ORDER BY x.urutan) it " +
                "WHERE ps.tanggal = @tanggal AND ps.map_code = @lp " +
                "GROUP BY ps.barcode, ISNULL(it.urutan, 0), DATEPART(HOUR, c.scanned_at) " +
                // Sub Assy: only boxes are recorded; their pieces count in the hour the box was scanned.
                "UNION ALL " +
                "SELECT b.barcode, ISNULL(it.urutan, 0), DATEPART(HOUR, b.closed_at), SUM(b.qty_per_box), " +
                "       MAX(sa.item_code), MAX(sa.model), MAX(sa.position), MAX(sa.part) " +
                "FROM (SELECT b.barcode, b.qty_per_box, b.closed_at, " +
                "             SUM(b.qty_per_box) OVER (PARTITION BY b.barcode ORDER BY b.box_no ROWS UNBOUNDED PRECEDING) - b.qty_per_box AS start_no " +
                "      FROM dbo.box_sub_assy b WHERE b.tanggal = @tanggal AND b.map_code = @lp) b " +
                "LEFT JOIN product p ON p.barcode = b.barcode " +
                SubAssyApply("b.barcode") +
                "OUTER APPLY (SELECT TOP (1) x.urutan FROM items x WHERE x.barcode = b.barcode AND b.start_no >= x.first_off " +
                "             AND (b.start_no < x.first_off + x.jumlah OR x.occurrence = x.same_rows) ORDER BY x.urutan) it " +
                "GROUP BY b.barcode, ISNULL(it.urutan, 0), DATEPART(HOUR, b.closed_at)";
            cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
            cmd.Parameters.AddWithValue("@lp", lineCode);
            cmd.CommandTimeout = 30;
            using var r = cmd.ExecuteReader();
            products = new Dictionary<string, KanbanJob>(StringComparer.OrdinalIgnoreCase);
            while (r.Read())
            {
                string barcode = r.GetString(0);
                result[(barcode, r.GetInt32(1), r.GetInt32(2))] = r.GetInt32(3);
                if (!products.ContainsKey(barcode))
                    products[barcode] = new KanbanJob
                    {
                        Barcode = barcode,
                        PartNumber = r.IsDBNull(4) ? barcode : r.GetString(4),
                        Model = r.IsDBNull(5) ? "" : r.GetString(5).Trim(),
                        Posisi = r.IsDBNull(6) ? "-" : r.GetString(6),
                        Part = r.IsDBNull(7) ? "" : r.GetString(7)
                    };
            }
            return result;
        }

        /// <summary>The current schedule version and, when available, details of its latest edit.</summary>
        public sealed record ScheduleRevision(int VersionNo, DateTime? EditedAt, string Reason, string Editor, string Machine, IReadOnlyList<string> Changes);

        private sealed record ScheduleEditItem(int Urutan, string Barcode, string Name, int Jumlah, bool CetakBox, string Printer, TimeSpan? StartTime);

        /// <summary>The current schedule version and latest edit details of this date + line, or null if no schedule exists.</summary>
        public static ScheduleRevision? LoadLatestRevision(DateTime tanggal, string lineCode)
        {
            using var con = new SqlConnection(ConnectionString);
            con.Open();

            int versionNo;
            int? editId;
            DateTime? editedAt;
            string reason;
            string editor;
            string machine;
            using (var cmd = con.CreateCommand())
            {
                cmd.CommandText =
                    "SELECT s.version, e.id, e.edited_at, e.reason, e.windows_user, e.machine_name " +
                    "FROM schedule s " +
                    "OUTER APPLY (SELECT TOP (1) id, edited_at, reason, windows_user, machine_name " +
                    "            FROM schedule_edit WHERE schedule_id = s.id ORDER BY version_no DESC) e " +
                    "WHERE s.tanggal = @tanggal AND s.map_code = @lp";
                cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
                cmd.Parameters.AddWithValue("@lp", lineCode);
                cmd.CommandTimeout = 10;
                using var r = cmd.ExecuteReader();
                if (!r.Read()) return null;
                versionNo = r.GetInt32(0);
                editId = r.IsDBNull(1) ? null : r.GetInt32(1);
                editedAt = r.IsDBNull(2) ? null : r.GetDateTime(2);
                reason = r.IsDBNull(3) ? "" : r.GetString(3).Trim();
                editor = r.IsDBNull(4) ? "" : r.GetString(4).Trim();
                machine = r.IsDBNull(5) ? "" : r.GetString(5).Trim();
            }

            var before = new List<ScheduleEditItem>();
            var after = new List<ScheduleEditItem>();
            if (editId.HasValue)
            {
                using var itemsCmd = con.CreateCommand();
                itemsCmd.CommandText =
                    "SELECT i.side, i.urutan, i.barcode, i.jumlah, i.cetak_box, i.printer, i.start_time, " +
                    "       COALESCE(COALESCE(p.part_number_code, p.part_number) + COALESCE(' - ' + p.part, ''), sa.item_code + COALESCE(' - ' + sa.item_name, ''), i.barcode) " +
                    "FROM schedule_edit_item i " +
                    "LEFT JOIN product p ON p.barcode = i.barcode " +
                    SubAssyApply("i.barcode") +
                    "WHERE i.schedule_edit_id = @edit " +
                    "ORDER BY CASE i.side WHEN 'B' THEN 0 ELSE 1 END, i.urutan";
                itemsCmd.Parameters.Add("@edit", System.Data.SqlDbType.Int).Value = editId.Value;
                itemsCmd.CommandTimeout = 10;
                using var r = itemsCmd.ExecuteReader();
                while (r.Read())
                {
                    string barcode = r.GetString(2);
                    var item = new ScheduleEditItem(
                        r.GetInt32(1), barcode, r.IsDBNull(7) ? barcode : r.GetString(7),
                        r.GetInt32(3), r.GetBoolean(4), r.IsDBNull(5) ? "" : r.GetString(5),
                        r.IsDBNull(6) ? null : r.GetTimeSpan(6));
                    if (r.GetString(0) == "B") before.Add(item);
                    else after.Add(item);
                }
            }

            return new ScheduleRevision(versionNo, editedAt, reason, editor, machine, DescribeScheduleChanges(before, after));
        }

        private static List<string> DescribeScheduleChanges(IList<ScheduleEditItem> before, IList<ScheduleEditItem> after)
        {
            var changed = new List<string>();
            var added = new List<string>();
            var removed = new List<string>();
            List<string> beforeKeys = ScheduleItemKeys(before);
            List<string> afterKeys = ScheduleItemKeys(after);
            var beforeIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < beforeKeys.Count; i++) beforeIndex[beforeKeys[i]] = i;
            var afterSet = new HashSet<string>(afterKeys, StringComparer.Ordinal);
            var beforeOrder = new List<string>();
            var afterOrder = new List<string>();

            for (int i = 0; i < after.Count; i++)
            {
                ScheduleEditItem current = after[i];
                if (!beforeIndex.TryGetValue(afterKeys[i], out int beforePosition))
                {
                    string start = current.StartTime.HasValue ? ", Mulai " + FormatStartTime(current.StartTime) : "";
                    added.Add("Ditambah: Urutan " + (i + 1) + "  " + current.Name + ", Jumlah " + FormatQuantity(current.Jumlah) + start);
                    continue;
                }

                afterOrder.Add(afterKeys[i]);
                ScheduleEditItem previous = before[beforePosition];
                var parts = new List<string>();
                if (previous.Jumlah != current.Jumlah)
                    parts.Add("Jumlah " + FormatQuantity(previous.Jumlah) + " → " + FormatQuantity(current.Jumlah));
                if (previous.CetakBox != current.CetakBox)
                    parts.Add("Cetak Box " + FormatYesNo(previous.CetakBox) + " → " + FormatYesNo(current.CetakBox));
                if (!string.Equals(previous.Printer, current.Printer, StringComparison.Ordinal))
                    parts.Add("Printer " + FormatPrinter(previous.Printer) + " → " + FormatPrinter(current.Printer));
                if (previous.StartTime != current.StartTime)
                    parts.Add("Mulai " + FormatStartTime(previous.StartTime) + " → " + FormatStartTime(current.StartTime));
                if (parts.Count > 0)
                    changed.Add("Urutan " + (i + 1) + "  " + current.Name + ": " + string.Join(";  ", parts));
            }

            for (int i = 0; i < before.Count; i++)
            {
                if (afterSet.Contains(beforeKeys[i])) beforeOrder.Add(beforeKeys[i]);
                else removed.Add("Dihapus: Urutan " + (i + 1) + "  " + before[i].Name + ", Jumlah " + FormatQuantity(before[i].Jumlah));
            }

            changed.AddRange(added);
            changed.AddRange(removed);
            if (!beforeOrder.SequenceEqual(afterOrder))
                changed.Add("Urutan produksi diubah (lihat tab Sebelum / Sesudah).");
            return changed;
        }

        private static List<string> ScheduleItemKeys(IList<ScheduleEditItem> items)
        {
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            var keys = new List<string>(items.Count);
            foreach (ScheduleEditItem item in items)
            {
                seen.TryGetValue(item.Barcode, out int occurrence);
                seen[item.Barcode] = occurrence + 1;
                keys.Add(item.Barcode + "#" + occurrence);
            }
            return keys;
        }

        private static string FormatQuantity(int value) => value.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
        private static string FormatStartTime(TimeSpan? value) => value.HasValue ? value.Value.ToString(@"hh\:mm", System.Globalization.CultureInfo.InvariantCulture) : "auto";
        private static string FormatYesNo(bool value) => value ? "Ya" : "Tidak";
        private static string FormatPrinter(string value) => string.IsNullOrEmpty(value) ? "-" : value;
    }
}
