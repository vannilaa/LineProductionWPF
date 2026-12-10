using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace LineProductionWPF
{
    // Sub Assy jobs: schedule_item.barcode holds product_sub_assy.item_code (DailyScheduler sql/023 and 024).
    public static partial class SchedulerDb
    {
        /// <summary>
        /// "OUTER APPLY ... sa": the sub-assy product of a barcode column, only when dbo.product (alias p, joined before it)
        /// does not know that barcode.
        /// </summary>
        private static string SubAssyApply(string barcodeColumn) =>
            "OUTER APPLY (SELECT TOP (1) x.item_code, x.model, x.position, x.part, x.item_name, x.qty_per_box, x.target_per_jam, x.note " +
            "             FROM dbo.product_sub_assy x WHERE p.barcode IS NULL AND x.item_code = " + barcodeColumn + ") sa ";

        /// <summary>
        /// "OUTER APPLY (...) bx": pieces (qty) and last box time (last_at) of the sub-assy boxes that fall in one schedule row.
        /// Needs the "items" columns tanggal, map_code, barcode, jumlah, first_off, occurrence, same_rows under the alias it.
        /// Same row rules as the sticker ranges. DailyScheduler (Database.Stickers.cs) counts the same way.
        /// </summary>
        private static readonly string SubAssyRowBoxes =
            "OUTER APPLY (SELECT SUM(x.qty_per_box) AS qty, MAX(x.closed_at) AS last_at " +
            "             FROM (SELECT b.qty_per_box, b.closed_at, " +
            "                          SUM(b.qty_per_box) OVER (ORDER BY b.box_no ROWS UNBOUNDED PRECEDING) - b.qty_per_box AS start_no " +
            "                   FROM dbo.box_sub_assy b WHERE b.tanggal = it.tanggal AND b.map_code = it.map_code AND b.barcode = it.barcode) x " +
            "             WHERE x.start_no >= it.first_off AND (x.start_no < it.first_off + it.jumlah OR it.occurrence = it.same_rows)) bx ";

        /// <summary>
        /// Sub Assy scan with its line: "[map_code];[item_code]" (exactly 2 non-empty parts; the full-width semicolon of some
        /// scanner layouts counts too). Two lines can run the same item code, so the line says where the box goes. A plain item
        /// code (no separator) stays valid in the single-line window. Manual entries have 3 parts and never match here.
        /// </summary>
        public static bool TryParseLineScan(string? code, out string mapCode, out string itemCode)
        {
            mapCode = itemCode = "";
            string[] parts = (code ?? "").Replace('\uFF1B', ';').Split(';');
            if (parts.Length != 2) return false;
            mapCode = parts[0].Trim();
            itemCode = parts[1].Trim();
            return mapCode.Length > 0 && itemCode.Length > 0;
        }

        /// <summary>The 5 digits after the 3 letters of an item code (SWA23001-00 = 23001); a code of another shape is used whole.</summary>
        private static string BoxCode(string itemCode)
        {
            var match = Regex.Match(itemCode, @"^[A-Za-z]{3}(\d{5})");
            return match.Success ? match.Groups[1].Value : itemCode;
        }

        /// <summary>
        /// SUB ASSY SCAN - the operator scans the item code, once per box. Only the box is recorded (no stickers, no
        /// sticker_scan), in dbo.box_sub_assy (sql/026 in DailyScheduler): it is saved already closed with
        /// product_sub_assy.qty_per_box pieces; the last box of a row holds what is left. Box name: yyMMdd.linecode.code.0001 (linecode = SerialCode, e.g. HS1), code = see <see cref="BoxCode"/>. Item codes that share
        /// the 5 digits (SWA23003-00 / SWA23003-10) share one box numbering per date + line, so names stay unique.
        /// </summary>
        public static ScanResult RecordSubAssyScan(DateTime tanggal, string lineCode, string jobBarcode, string enteredCode,
            int qtyPerBox, int plannedQuantity, int rowFirstNo, int rowLastNo, int rowQuantity, string? checkerName = null, bool isSparePart = false)
        {
            jobBarcode = (jobBarcode ?? "").Trim();
            if (!string.Equals(jobBarcode, (enteredCode ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                return Reject(ScanOutcome.WrongJob, "PERINGATAN: " + enteredCode + " bukan item code job yang sedang aktif (" + jobBarcode + ").");
            if (ValidateQuantities(qtyPerBox, plannedQuantity, rowQuantity) is { } invalid)
                return invalid;

            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var tx = con.BeginTransaction();
            try
            {
                // 1. One scan at a time per box numbering (date + line + code).
                string code = BoxCode(jobBarcode);
                if (!TryLockJob(con, tx, tanggal, lineCode, code))
                    return Reject(ScanOutcome.Busy, "Sistem sedang sibuk. Scan ulang item ini.");

                // 2. Pieces already boxed: the whole item code, and inside this row.
                int totalBefore, rowBefore;
                using (var cmd = Command(con, tx,
                    "SELECT ISNULL(SUM(x.qty_per_box), 0), " +
                    "       ISNULL(SUM(CASE WHEN x.start_no >= @firstNo - 1 AND x.start_no <= @lastNo - 1 THEN x.qty_per_box END), 0) " +
                    "FROM (SELECT b.qty_per_box, SUM(b.qty_per_box) OVER (ORDER BY b.box_no ROWS UNBOUNDED PRECEDING) - b.qty_per_box AS start_no " +
                    "      FROM dbo.box_sub_assy b WHERE b.tanggal = @tanggal AND b.map_code = @lp AND b.barcode = @barcode) x"))
                {
                    AddJobParameters(cmd, tanggal, lineCode, jobBarcode);
                    cmd.Parameters.AddWithValue("@firstNo", rowFirstNo);
                    cmd.Parameters.AddWithValue("@lastNo", rowLastNo);
                    using var reader = cmd.ExecuteReader();
                    reader.Read();
                    totalBefore = reader.GetInt32(0);
                    rowBefore = reader.GetInt32(1);
                }
                int room = Math.Min(plannedQuantity - totalBefore, rowQuantity - rowBefore);
                if (room <= 0)
                    return Reject(ScanOutcome.JobFull, "Jumlah box untuk job ini sudah mencapai jumlah rencana.");

                int count = Math.Min(qtyPerBox, room);
                bool sparePart = count < qtyPerBox || (isSparePart && rowBefore + count >= rowQuantity);

                // 3. The box, saved closed.
                string prefix = tanggal.ToString("yyMMdd", System.Globalization.CultureInfo.InvariantCulture) + "." + GetSerialCode(con, tx, lineCode) + "." + code + ".";
                string boxSerial;
                using (var cmd = Command(con, tx,
                    "INSERT INTO dbo.box_sub_assy (tanggal, map_code, barcode, box_no, serial, qty_per_box, closed_at, spare_part, checker_name, windows_user, machine_name) " +
                    "OUTPUT INSERTED.serial " +
                    "SELECT @tanggal, @lp, @barcode, n.box_no, " +
                    "       @prefix + CASE WHEN n.box_no < 10000 THEN RIGHT(N'000' + CAST(n.box_no AS NVARCHAR(10)), 4) ELSE CAST(n.box_no AS NVARCHAR(10)) END, " +
                    "       @qty, SYSDATETIME(), @sparePart, @checker, @user, @machine " +
                    "FROM (SELECT ISNULL(MAX(box_no), 0) + 1 AS box_no FROM dbo.box_sub_assy WITH (UPDLOCK, HOLDLOCK) " +
                    "      WHERE tanggal = @tanggal AND map_code = @lp AND (barcode = @barcode OR LEFT(serial, LEN(@prefix)) = @prefix)) n"))
                {
                    AddJobParameters(cmd, tanggal, lineCode, jobBarcode);
                    cmd.Parameters.AddWithValue("@prefix", prefix);
                    cmd.Parameters.AddWithValue("@qty", count);
                    cmd.Parameters.AddWithValue("@sparePart", sparePart);
                    cmd.Parameters.AddWithValue("@checker", string.IsNullOrWhiteSpace(checkerName) ? DBNull.Value : checkerName.Trim());
                    cmd.Parameters.AddWithValue("@user", Environment.UserName);
                    cmd.Parameters.AddWithValue("@machine", Environment.MachineName);
                    boxSerial = Convert.ToString(cmd.ExecuteScalar()) ?? "";
                }

                int completedBoxes;
                using (var cmd = Command(con, tx,
                    "SELECT COUNT(*) FROM dbo.box_sub_assy WHERE tanggal = @tanggal AND map_code = @lp AND barcode = @barcode"))
                {
                    AddJobParameters(cmd, tanggal, lineCode, jobBarcode);
                    completedBoxes = Convert.ToInt32(cmd.ExecuteScalar());
                }
                tx.Commit();

                return new ScanResult
                {
                    Outcome = ScanOutcome.Saved,
                    Message = "Box " + boxSerial + " tersimpan: " + count + " pcs.",
                    CompletedBoxes = completedBoxes,
                    ScansInOpenBox = 0,
                    ScansInBox = count,
                    BoxSerial = boxSerial,
                    ItemsSaved = count
                };
            }
            catch (SqlException ex) when (ex.Number == 2601 || ex.Number == 2627)
            {
                return Reject(ScanOutcome.Busy, "Nomor box bentrok dengan stasiun lain. Scan ulang.");
            }
            catch (SqlException ex) when (ex.Number == 1205)
            {
                return Reject(ScanOutcome.Busy, "Sistem sedang sibuk. Scan ulang item ini.");
            }
        }
    }
}
