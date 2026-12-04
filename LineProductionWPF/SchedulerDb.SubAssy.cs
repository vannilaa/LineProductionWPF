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
            "OUTER APPLY (SELECT TOP (1) x.item_code, x.model, x.position, x.part, x.item_name, x.qty_per_box, x.target_per_jam " +
            "             FROM dbo.product_sub_assy x WHERE p.barcode IS NULL AND x.item_code = " + barcodeColumn + ") sa ";

        /// <summary>
        /// SUB ASSY SCAN - the operator scans the item code. Like the manual entry of a normal product, the same code is
        /// scanned for every pack, but one scan = product_sub_assy.qty_per_box pieces (there is no persap). The pieces get
        /// generated stickers (print_job.printer = 'MANUAL'), so counts, boxes, labels and reports work as usual.
        /// The last pack of a job only saves what is left.
        /// </summary>
        public static ScanResult RecordSubAssyScan(DateTime tanggal, string lineCode, string jobBarcode, string enteredCode,
            int qtyPerBox, int plannedQuantity, int rowFirstNo, int rowLastNo, int rowQuantity, string? checkerName = null, bool isSparePart = false)
        {
            jobBarcode = (jobBarcode ?? "").Trim();
            if (!string.Equals(jobBarcode, (enteredCode ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                return Reject(ScanOutcome.WrongJob, "PERINGATAN: " + enteredCode + " bukan item code job yang sedang aktif (" + jobBarcode + ").");

            return RecordPackScan(tanggal, lineCode, jobBarcode, (con, tx) =>
            {
                using var cmd = Command(con, tx,
                    "SELECT TOP (1) ISNULL(qty_per_box, 0), ISNULL(model, N'') FROM dbo.product_sub_assy WHERE item_code = @barcode");
                cmd.Parameters.AddWithValue("@barcode", jobBarcode);
                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                    return (null, Reject(ScanOutcome.WrongJob, "PERINGATAN: Item code tidak ada di daftar Sub Assy."));
                int packSize = reader.GetInt32(0);
                if (packSize <= 0)
                    return (null, Reject(ScanOutcome.InvalidInput, "Qty per box item Sub Assy ini belum diatur. Scan tidak disimpan."));
                return (new Pack(packSize, jobBarcode, reader.GetString(1).Trim(), "Scan Sub Assy", "qty per box", "Scan Sub Assy LineProductionWPF"), null);
            }, qtyPerBox, plannedQuantity, rowFirstNo, rowLastNo, rowQuantity, checkerName, isSparePart);
        }
    }
}
