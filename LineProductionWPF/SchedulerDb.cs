using System.IO;
using System.Text;
using Microsoft.Data.SqlClient;

namespace LineProductionWPF
{
    /// <summary>One line production (table line_production of the DailyScheduler database).</summary>
    public class KanbanLine
    {
        public int Id { get; set; }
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
        public string PosisiPart => string.Join(" - ", new[] { Posisi, Part }.Where(x => !string.IsNullOrWhiteSpace(x) && x != "-"));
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

        public bool IsComplete => Jumlah > 0 && Discan >= Jumlah;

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
        public int ItemsSaved { get; init; } = 1;  // pieces saved by this scan (manual entry = product.persap)
        /// <summary>Boxes closed by this scan (manual entry can close more than one). Null = use BoxSerial when ScansInOpenBox == 0.</summary>
        public IReadOnlyList<string>? ClosedBoxSerials { get; init; }
        public bool Saved => Outcome == ScanOutcome.Saved;
    }

    /// <summary>
    /// Access to the DailyScheduler database: reads schedules and records production sticker scans.
    /// Uses the same db.ini as DailyScheduler (put it next to the .exe).
    /// </summary>
    public static class SchedulerDb
    {
        private static string? _connectionString;

        public static string SettingsPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "db.ini");

        private static string ConnectionString
        {
            get
            {
                if (_connectionString != null) return _connectionString;

                string path = SettingsPath;
                if (!File.Exists(path))
                    throw new InvalidOperationException("File db.ini tidak ditemukan di:\n" + path +
                        "\n\nSalin db.ini dari DailyScheduler (atau db.ini.example) ke folder aplikasi ini.");

                var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }

                values.TryGetValue("Server", out string? server);
                values.TryGetValue("Database", out string? database);
                values.TryGetValue("User", out string? user);
                values.TryGetValue("Password", out string? password);

                if (string.IsNullOrEmpty(server))
                    throw new InvalidOperationException("Isi \"Server=\" di db.ini:\n" + path);

                var builder = new SqlConnectionStringBuilder
                {
                    DataSource = server,
                    InitialCatalog = string.IsNullOrEmpty(database) ? "DailyScheduler" : database,
                    ConnectTimeout = 8,
                    TrustServerCertificate = true,
                    Encrypt = false,
                    ApplicationName = "LineProductionWPF"
                };
                if (string.IsNullOrEmpty(user))
                {
                    builder.IntegratedSecurity = true;
                }
                else
                {
                    builder.UserID = user;
                    builder.Password = password ?? "";
                }

                _connectionString = builder.ConnectionString;
                return _connectionString;
            }
        }

        /// <summary>Address of the production website (page without the filter). Optional "WebUrl=" in db.ini overrides it.</summary>
        private const string DefaultWebUrl = "http://192.168.1.194:8080/swi/pages/bpbj/production-all-lines.php";

        /// <summary>
        /// Website address showing this line, e.g. old name "RC0 # 2" gives ...production-all-lines.php?filter_line=RC0+%23+2
        /// The website knows the line by its OLD name; a line without old_name falls back to its current name.
        /// </summary>
        public static string BuildWebUrl(KanbanLine line)
        {
            string baseUrl = DefaultWebUrl;
            try
            {
                if (File.Exists(SettingsPath))
                    foreach (string raw in File.ReadAllLines(SettingsPath))
                    {
                        string t = raw.Trim();
                        int eq = t.IndexOf('=');
                        if (eq > 0 && t.Substring(0, eq).Trim().Equals("WebUrl", StringComparison.OrdinalIgnoreCase) && t.Length > eq + 1)
                            baseUrl = t.Substring(eq + 1).Trim();
                    }
            }
            catch (IOException) { /* keep the default address */ }

            string filter = string.IsNullOrWhiteSpace(line.OldName) ? line.Name : line.OldName;
            return baseUrl + "?filter_line=" + System.Net.WebUtility.UrlEncode(filter);
        }

        /// <summary>
        /// Loads the work calendar saved in DailyScheduler (gear button, table dbo.app_setting key 'work_calendar', sql/012
        /// in the DailyScheduler repo) into the shared WorkCalendar, so both apps calculate the same times.
        /// Nothing saved / no table yet / offline: the calendar in use stays as it is (the old default hours at first).
        /// </summary>
        public static void LoadWorkCalendar()
        {
            try
            {
                using var con = new SqlConnection(ConnectionString);
                con.Open();
                using var cmd = con.CreateCommand();
                cmd.CommandText = "IF OBJECT_ID(N'dbo.app_setting', N'U') IS NOT NULL " +
                                  "SELECT value FROM dbo.app_setting WHERE [key] = N'work_calendar'";
                object? v = cmd.ExecuteScalar();
                if (v is string json && json.Length > 0)
                    ProductionTime.Shared.WorkCalendar.Settings = ProductionTime.Shared.WorkCalendarSettings.FromJson(json);
            }
            catch
            {
                // keep the calendar already in use; the next refresh tries again
            }
        }

        public static string GetLineMapCode(int lineProductionId)
        {
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT ISNULL(LTRIM(RTRIM(map_code)), N'') FROM dbo.line_production WHERE id = @lp";
            cmd.Parameters.AddWithValue("@lp", lineProductionId);
            object? v = cmd.ExecuteScalar();
            return v == null || v == DBNull.Value ? "" : (Convert.ToString(v) ?? "").Trim();
        }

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
            bool SparePart);

        public static BoxLabelData? LoadBoxForReprint(string boxSerial, int lineProductionId)
        {
            boxSerial = (boxSerial ?? "").Trim();
            if (boxSerial.Length == 0) return null;

            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText =
                "SELECT TOP (1) " +
                "  ISNULL(p.customer, N''), ISNULL(p.model, N''), ISNULL(p.job_no, N''), " +
                "  COALESCE(p.part_number_code, p.part_number, b.barcode), ISNULL(p.product_name, N''), " +
                "  COALESCE(NULLIF((SELECT COUNT(*) FROM dbo.sticker_scan ss WHERE ss.box_id = b.id), 0), b.qty_per_box, p.qty_per_box, 0), b.serial, ISNULL(lp.name, N''), b.tanggal, " +
                "  ISNULL(p.qr_model_part_number, 0), b.spare_part " +
                "FROM dbo.box b " +
                "LEFT JOIN dbo.product p ON p.barcode = b.barcode " +
                "LEFT JOIN dbo.line_production lp ON lp.id = b.line_production_id " +
                "WHERE b.serial = @serial AND b.line_production_id = @lp";
            cmd.Parameters.AddWithValue("@serial", boxSerial);
            cmd.Parameters.AddWithValue("@lp", lineProductionId);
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
                SparePart: Convert.ToBoolean(r.GetValue(10)));
        }

        public static List<ScannedBoxRow> LoadCompletedBoxes(DateTime tanggal, int lineProductionId)
        {
            var list = new List<ScannedBoxRow>();
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText =
                "SELECT b.serial, " +
                "       COALESCE(p.part_number_code, p.part_number, b.barcode), " +
                "       ISNULL(p.model, N''), " +
                "       ISNULL(p.position, N''), " +
                "       ISNULL(p.part, N''), " +
                "       b.closed_at, " +
                "       b.print_count, " +
                "       ISNULL(bp.reprint_count, 0), " +
                "       ISNULL(bp.reprint_reason, N''), " +
                "       ISNULL(b.checker_name, N''), " +
                // Qty on the label: the pieces really scanned into the box (a leftover box holds fewer), same as Cetak Ulang.
                "       COALESCE(NULLIF((SELECT COUNT(*) FROM dbo.sticker_scan ss WHERE ss.box_id = b.id), 0), b.qty_per_box, 0), " +
                "       b.spare_part " +      // Checker of the last print, or the Checker on duty when the box closed (label not printed yet)
                "FROM dbo.box b " +
                "LEFT JOIN dbo.product p ON p.barcode = b.barcode " +
                "OUTER APPLY (SELECT TOP (1) reprint_count, reprint_reason " +
                "             FROM dbo.box_print_job WHERE box_id = b.id ORDER BY id DESC) bp " +
                "WHERE b.tanggal = @tanggal AND b.line_production_id = @lp AND b.closed_at IS NOT NULL " +
                "ORDER BY b.closed_at DESC, b.id DESC";
            cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
            cmd.Parameters.AddWithValue("@lp", lineProductionId);
            cmd.CommandTimeout = 30;

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string posisi = r.GetString(3).Trim();
                string part = r.GetString(4).Trim();
                string posisiPart = string.Join(" - ", new[] { posisi, part }.Where(x => !string.IsNullOrWhiteSpace(x) && x != "-"));
                DateTime closedAt = r.GetDateTime(5);
                int printCount = Convert.ToInt32(r.GetValue(6));

                list.Add(new ScannedBoxRow
                {
                    BoxSerial = r.GetString(0).Trim(),
                    PartNumber = r.GetString(1).Trim(),
                    Model = r.GetString(2).Trim(),
                    PosisiPart = posisiPart,
                    JamTutupBox = closedAt.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                    PrintedInDb = printCount > 0,
                    ReprintCount = Convert.ToInt32(r.GetValue(7)),
                    ReprintReason = r.GetString(8).Trim(),
                    CheckerName = r.GetString(9).Trim(),
                    Qty = Convert.ToInt32(r.GetValue(10)),
                    IsSparePart = Convert.ToBoolean(r.GetValue(11))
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
        public static bool RecordBoxPrint(string boxSerial, int lineProductionId, string checkerName, string? printer,
                                          string? reason, string? note)
        {
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var tx = con.BeginTransaction();

            int boxId, printCount;
            using (var cmd = Command(con, tx,
                "SELECT id, print_count FROM dbo.box WITH (UPDLOCK, HOLDLOCK) WHERE serial = @serial AND line_production_id = @lp"))
            {
                cmd.Parameters.AddWithValue("@serial", boxSerial);
                cmd.Parameters.AddWithValue("@lp", lineProductionId);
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
        public static int? GetBoxPrintCount(string boxSerial, int lineProductionId)
        {
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT print_count FROM dbo.box WHERE serial = @serial AND line_production_id = @lp";
            cmd.Parameters.AddWithValue("@serial", boxSerial);
            cmd.Parameters.AddWithValue("@lp", lineProductionId);
            object? v = cmd.ExecuteScalar();
            return v == null || v is DBNull ? null : Convert.ToInt32(v);
        }

        private static string? Trunc(string? value, int max) =>
            value == null ? null : (value.Length <= max ? value : value.Substring(0, max));

        public static List<KanbanLine> LoadLines()
        {
            var list = new List<KanbanLine>();
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT id, name, old_name FROM line_production ORDER BY name";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new KanbanLine { Id = r.GetInt32(0), Name = r.GetString(1), OldName = r.IsDBNull(2) ? "" : r.GetString(2).Trim() });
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
                "SELECT DISTINCT lp.id, lp.name, lp.old_name FROM schedule s " +
                "JOIN line_production lp ON lp.id = s.line_production_id " +
                "WHERE s.tanggal = @tanggal ORDER BY lp.name";
            cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new KanbanLine { Id = r.GetInt32(0), Name = r.GetString(1), OldName = r.IsDBNull(2) ? "" : r.GetString(2).Trim() });
            return list;
        }

        /// <summary>The jobs of this date + line in schedule order, each with its scanned count. Empty = no schedule saved.</summary>
        public static List<KanbanJob> LoadJobs(DateTime tanggal, int lineProductionId)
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
                "  SELECT i.urutan, i.barcode, i.jumlah, s.tanggal, s.line_production_id, s.created_at, s.version, i.added_at, i.start_time, i.cetak_box, i.is_spare_part, " +
                "         SUM(i.jumlah) OVER (PARTITION BY i.barcode ORDER BY i.urutan ROWS UNBOUNDED PRECEDING) - i.jumlah AS first_off, " +
                "         CAST(ROW_NUMBER() OVER (PARTITION BY i.barcode ORDER BY i.urutan) AS INT) AS occurrence, " +
                "         COUNT(*) OVER (PARTITION BY i.barcode) AS same_rows, " +
                "         SUM(i.jumlah) OVER (PARTITION BY i.barcode) AS barcode_total " +
                "  FROM schedule s " +
                "  JOIN schedule_item i ON i.schedule_id = s.id " +
                "  WHERE s.tanggal = @tanggal AND s.line_production_id = @lp) " +
                "SELECT it.urutan, it.barcode, it.jumlah, " +
                "       COALESCE(p.part_number_code, p.part_number), p.job_no, p.position, p.target_per_jam, " +
                "       ISNULL(sc.cnt, 0), ISNULL(p.qty_per_box, 0), p.part, " +
                "       CASE WHEN it.jumlah > 0 THEN ((it.jumlah - 1) / CASE WHEN p.qty_per_box > 0 THEN p.qty_per_box ELSE 1 END) + 1 ELSE 0 END, " +
                "       (SELECT COUNT(*) FROM dbo.box b WHERE b.tanggal = it.tanggal AND b.line_production_id = it.line_production_id " +
                "          AND b.barcode = it.barcode AND b.closed_at IS NOT NULL), " +
                "       (SELECT COUNT(*) FROM sticker_scan c JOIN dbo.box b ON b.id = c.box_id WHERE b.tanggal = it.tanggal " +
                "          AND b.line_production_id = it.line_production_id AND b.barcode = it.barcode AND b.closed_at IS NULL), " +
                "       p.customer, " +
                "       it.first_off, it.occurrence, it.same_rows, it.barcode_total, it.created_at, sc.last_at, " +
                "       (SELECT TOP (1) b.serial FROM dbo.box b WHERE b.tanggal = it.tanggal AND b.line_production_id = it.line_production_id " +
                "          AND b.barcode = it.barcode AND b.closed_at IS NULL ORDER BY b.box_no DESC), " +
                "       it.version, p.model, it.added_at, it.start_time, p.product_name, ISNULL(p.qr_model_part_number, 0), it.cetak_box, it.is_spare_part " +
                "FROM items it " +
                "LEFT JOIN product p ON p.barcode = it.barcode " +
                "OUTER APPLY (SELECT COUNT(c.id) AS cnt, MAX(c.scanned_at) AS last_at " +
                "             FROM print_sticker ps JOIN sticker_scan c ON c.print_sticker_id = ps.id " +
                "             WHERE ps.tanggal = it.tanggal AND ps.line_production_id = it.line_production_id AND ps.barcode = it.barcode " +
                "               AND ps.sticker_no > it.first_off " +
                "               AND (ps.sticker_no <= it.first_off + it.jumlah OR it.occurrence = it.same_rows)) sc " +
                "ORDER BY it.urutan";
            cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
            cmd.Parameters.AddWithValue("@lp", lineProductionId);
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
                    IsSparePart = Convert.ToBoolean(r.GetValue(28))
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
        public static Dictionary<(string Barcode, int Urutan, int Hour), int> LoadHourlyScans(DateTime tanggal, int lineProductionId,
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
                "  WHERE s.tanggal = @tanggal AND s.line_production_id = @lp) " +
                "SELECT ps.barcode, ISNULL(it.urutan, 0), DATEPART(HOUR, c.scanned_at), COUNT(*), " +
                "       MAX(COALESCE(p.part_number_code, p.part_number)), MAX(p.model), MAX(p.position), MAX(p.part) " +
                "FROM print_sticker ps JOIN sticker_scan c ON c.print_sticker_id = ps.id " +
                "LEFT JOIN product p ON p.barcode = ps.barcode " +
                "OUTER APPLY (SELECT TOP (1) x.urutan FROM items x WHERE x.barcode = ps.barcode AND ps.sticker_no > x.first_off " +
                "             AND (ps.sticker_no <= x.first_off + x.jumlah OR x.occurrence = x.same_rows) ORDER BY x.urutan) it " +
                "WHERE ps.tanggal = @tanggal AND ps.line_production_id = @lp " +
                "GROUP BY ps.barcode, ISNULL(it.urutan, 0), DATEPART(HOUR, c.scanned_at)";
            cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
            cmd.Parameters.AddWithValue("@lp", lineProductionId);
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
        public static ScheduleRevision? LoadLatestRevision(DateTime tanggal, int lineProductionId)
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
                    "WHERE s.tanggal = @tanggal AND s.line_production_id = @lp";
                cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
                cmd.Parameters.AddWithValue("@lp", lineProductionId);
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
                    "       COALESCE(COALESCE(p.part_number_code, p.part_number) + COALESCE(' - ' + p.part, ''), i.barcode) " +
                    "FROM schedule_edit_item i " +
                    "LEFT JOIN product p ON p.barcode = i.barcode " +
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

        private static SqlCommand Command(SqlConnection con, SqlTransaction tx, string sql)
        {
            var cmd = con.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            return cmd;
        }

        private static void AddJobParameters(SqlCommand cmd, DateTime tanggal, int lineProductionId, string barcode)
        {
            cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
            cmd.Parameters.AddWithValue("@lp", lineProductionId);
            cmd.Parameters.AddWithValue("@barcode", barcode);
        }

        /// <summary>
        /// Looks up the logo bytes for any of the candidate customer keys in dbo.Customer.
        /// Returns null if the table doesn't exist, no row matches, or Logo is NULL.
        /// </summary>
        public static byte[]? GetCustomerLogo(IEnumerable<string> customerKeys)
        {
            try
            {
                using var con = new SqlConnection(ConnectionString);
                con.Open();
                using var cmd = con.CreateCommand();
                cmd.CommandText = "SELECT logo FROM dbo.customer_logo WHERE customer_key = @key;";
                var param = cmd.Parameters.Add("@key", System.Data.SqlDbType.NVarChar, 200);
                foreach (string key in customerKeys)
                {
                    param.Value = key;
                    object? result = cmd.ExecuteScalar();
                    if (result is byte[] bytes && bytes.Length > 0)
                        return bytes;
                }
            }
            catch
            {
                // Table not yet migrated or DB unreachable: returns null.
            }
            return null;
        }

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
        public static ScanResult RecordManualScan(DateTime tanggal, int lineProductionId, string jobBarcode,
            string model, string partNumber, string enteredBarcode,
            int qtyPerBox, int plannedQuantity, int rowFirstNo, int rowLastNo, int rowQuantity, string? checkerName = null, bool isSparePart = false)
        {
            jobBarcode = (jobBarcode ?? "").Trim();
            if (!string.Equals(jobBarcode, (enteredBarcode ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                return Reject(ScanOutcome.WrongJob, "PERINGATAN: Barcode " + enteredBarcode + " bukan barcode job yang sedang aktif (" + jobBarcode + ").");
            if (qtyPerBox <= 0)
                return Reject(ScanOutcome.InvalidInput, "Qty per box produk ini belum diatur. Scan tidak disimpan.");
            if (plannedQuantity <= 0 || rowQuantity <= 0)
                return Reject(ScanOutcome.InvalidInput, "Jumlah job belum valid. Scan tidak disimpan.");

            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var tx = con.BeginTransaction();
            try
            {
                // 1. Same lock as RecordStickerScan: one scan at a time per job.
                using (var cmd = Command(con, tx,
                    "DECLARE @r INT; " +
                    "EXEC @r = sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000; " +
                    "SELECT @r;"))
                {
                    cmd.Parameters.AddWithValue("@res", "scan:" + tanggal.ToString("yyyyMMdd") + ":" + lineProductionId + ":" + jobBarcode);
                    if (Convert.ToInt32(cmd.ExecuteScalar()) < 0)
                        return Reject(ScanOutcome.Busy, "Sistem sedang sibuk. Scan ulang item ini.");
                }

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
                    "WHERE s.tanggal = @tanggal AND s.line_production_id = @lp AND s.barcode = @barcode " +
                    "  AND ISNULL(j.printer, N'') <> N'MANUAL' " +
                    "  AND NOT EXISTS (SELECT 1 FROM sticker_writeoff w WHERE w.print_sticker_id = s.id)"))
                {
                    AddJobParameters(cmd, tanggal, lineProductionId, jobBarcode);
                    object? v = cmd.ExecuteScalar();
                    if (v != null && v != DBNull.Value)
                        return Reject(ScanOutcome.InvalidInput, "Stiker job ini sudah dicetak oleh admin. Scan stikernya, bukan input manual.");
                }

                // 4. Room left in the row and in the whole barcode.
                int totalBefore, rowBefore;
                using (var cmd = Command(con, tx,
                    "SELECT COUNT(*), COUNT(CASE WHEN s.sticker_no >= @firstNo AND s.sticker_no <= @lastNo THEN 1 END) " +
                    "FROM sticker_scan c JOIN print_sticker s ON s.id = c.print_sticker_id " +
                    "WHERE s.tanggal = @tanggal AND s.line_production_id = @lp AND s.barcode = @barcode"))
                {
                    AddJobParameters(cmd, tanggal, lineProductionId, jobBarcode);
                    cmd.Parameters.AddWithValue("@firstNo", rowFirstNo);
                    cmd.Parameters.AddWithValue("@lastNo", rowLastNo);
                    using var reader = cmd.ExecuteReader();
                    reader.Read();
                    totalBefore = reader.GetInt32(0);
                    rowBefore = reader.GetInt32(1);
                }
                int room = Math.Min(plannedQuantity - totalBefore, rowQuantity - rowBefore);
                if (room <= 0)
                    return Reject(ScanOutcome.JobFull, "Jumlah scan untuk job ini sudah mencapai jumlah rencana.");
                // Last pack of the job is short: save only what is left (closes the job and its leftover box).
                int count = Math.Min(persap, room);

                // 5. Free sticker numbers inside this row's range.
                var used = new HashSet<int>();
                using (var cmd = Command(con, tx,
                    "SELECT sticker_no FROM print_sticker WHERE tanggal = @tanggal AND line_production_id = @lp AND barcode = @barcode " +
                    "AND sticker_no >= @firstNo AND sticker_no <= @lastNo"))
                {
                    AddJobParameters(cmd, tanggal, lineProductionId, jobBarcode);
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
                    "INSERT INTO print_job (tanggal, line_production_id, line_name, map_code, barcode, part_number, model, printer, " +
                    "                       sticker_size, sticker_count, is_reprint, reprint_count, reprint_reason, reprint_note, windows_user, machine_name) " +
                    "OUTPUT INSERTED.id " +
                    "SELECT @tanggal, @lp, ISNULL(lp.name, N''), ISNULL(lp.map_code, N''), @barcode, @pn, @model, N'MANUAL', " +
                    "       N'MANUAL', @count, 0, 0, NULL, N'Input manual LineProductionWPF', @user, @machine " +
                    "FROM (SELECT 1 AS x) d LEFT JOIN dbo.line_production lp ON lp.id = @lp"))
                {
                    AddJobParameters(cmd, tanggal, lineProductionId, jobBarcode);
                    cmd.Parameters.AddWithValue("@pn", productPartNumber);
                    cmd.Parameters.AddWithValue("@model", (model ?? "").Trim());
                    cmd.Parameters.AddWithValue("@count", count);
                    cmd.Parameters.AddWithValue("@user", Environment.UserName);
                    cmd.Parameters.AddWithValue("@machine", Environment.MachineName);
                    jobId = Convert.ToInt32(cmd.ExecuteScalar());
                }

                // Same serial as a DailyScheduler sticker (yyMMdd.mapcode.barcode.0001), with "MAN." in front.
                string mapCode;
                using (var cmd = Command(con, tx, "SELECT ISNULL(LTRIM(RTRIM(map_code)), N'') FROM dbo.line_production WHERE id = @lp"))
                {
                    cmd.Parameters.AddWithValue("@lp", lineProductionId);
                    mapCode = Convert.ToString(cmd.ExecuteScalar()) ?? "";
                }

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
                        "INSERT INTO print_sticker (tanggal, line_production_id, barcode, sticker_no, serial, print_count, " +
                        "                           first_printed_at, last_printed_at, first_job_id, last_job_id) " +
                        "OUTPUT INSERTED.id " +
                        "VALUES (@tanggal, @lp, @barcode, @no, @serial, 1, SYSDATETIME(), SYSDATETIME(), @job, @job); " +
                        "INSERT INTO print_job_sticker (print_job_id, print_sticker_id) VALUES (@job, SCOPE_IDENTITY());"))
                    {
                        AddJobParameters(cmd, tanggal, lineProductionId, jobBarcode);
                        cmd.Parameters.AddWithValue("@no", no);
                        cmd.Parameters.AddWithValue("@serial",
                            "MAN." + tanggal.ToString("yyMMdd", System.Globalization.CultureInfo.InvariantCulture) + "." + mapCode + "." + jobBarcode + "." +
                            no.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
                        cmd.Parameters.AddWithValue("@job", jobId);
                        stickerId = Convert.ToInt64(cmd.ExecuteScalar());
                    }

                    // 7b. Open box, or a new one (same naming as RecordStickerScan).
                    using (var cmd = Command(con, tx,
                        "SELECT TOP (1) id FROM dbo.box " +
                        "WHERE tanggal = @tanggal AND line_production_id = @lp AND barcode = @barcode AND closed_at IS NULL " +
                        "ORDER BY box_no DESC"))
                    {
                        AddJobParameters(cmd, tanggal, lineProductionId, jobBarcode);
                        object? value = cmd.ExecuteScalar();
                        if (value == null || value == DBNull.Value)
                        {
                            cmd.Parameters.Clear();
                            cmd.CommandText =
                                "INSERT INTO dbo.box (tanggal, line_production_id, barcode, box_no, serial, qty_per_box, windows_user, machine_name) " +
                                "OUTPUT INSERTED.id " +
                                "SELECT @tanggal, @lp, @barcode, n.box_no, " +
                                "       CASE WHEN m.map_code IS NULL THEN NULL " +
                                "            ELSE N'B' + CONVERT(NVARCHAR(6), @tanggal, 12) + N'.' + m.map_code + N'.' + @barcode + N'.' + " +
                                "                 CASE WHEN n.box_no < 1000 THEN RIGHT(N'00' + CAST(n.box_no AS NVARCHAR(10)), 3) " +
                                "                      ELSE CAST(n.box_no AS NVARCHAR(10)) END " +
                                "       END, " +
                                "       @qty, @user, @machine " +
                                "FROM (SELECT ISNULL(MAX(box_no), 0) + 1 AS box_no FROM dbo.box " +
                                "      WHERE tanggal = @tanggal AND line_production_id = @lp AND barcode = @barcode) n " +
                                "OUTER APPLY (SELECT NULLIF(LTRIM(RTRIM(map_code)), N'') AS map_code " +
                                "            FROM dbo.line_production WHERE id = @lp) m";
                            AddJobParameters(cmd, tanggal, lineProductionId, jobBarcode);
                            cmd.Parameters.AddWithValue("@qty", qtyPerBox);
                            cmd.Parameters.AddWithValue("@user", Environment.UserName);
                            cmd.Parameters.AddWithValue("@machine", Environment.MachineName);
                            boxId = Convert.ToInt32(cmd.ExecuteScalar());
                        }
                        else boxId = Convert.ToInt32(value);
                    }

                    // 7c. The scan.
                    using (var cmd = Command(con, tx,
                        "INSERT INTO sticker_scan (print_sticker_id, box_id, windows_user, machine_name) VALUES (@id, @box, @user, @machine); " +
                        "SELECT COUNT(*) FROM sticker_scan WHERE box_id = @box;"))
                    {
                        cmd.Parameters.AddWithValue("@id", stickerId);
                        cmd.Parameters.AddWithValue("@box", boxId);
                        cmd.Parameters.AddWithValue("@user", ScanUser(checkerName));
                        cmd.Parameters.AddWithValue("@machine", Environment.MachineName);
                        scansInBox = Convert.ToInt32(cmd.ExecuteScalar());
                    }

                    // 7d. Close the box when full / end of job / end of row (same rule as RecordStickerScan).
                    bool jobComplete = totalBefore + i + 1 >= plannedQuantity;
                    bool rowComplete = rowBefore + i + 1 >= rowQuantity;
                    closeBox = scansInBox >= qtyPerBox || jobComplete || rowComplete;
                    bool sparePart = scansInBox < qtyPerBox || (rowComplete && isSparePart);

                    using (var cmd = Command(con, tx, "SELECT serial FROM dbo.box WHERE id = @box"))
                    {
                        cmd.Parameters.AddWithValue("@box", boxId);
                        object? v = cmd.ExecuteScalar();
                        boxSerial = v != null && v != DBNull.Value ? Convert.ToString(v) ?? "" : "";
                    }

                    if (closeBox)
                    {
                        using var cmd = Command(con, tx,
                            "UPDATE dbo.box SET closed_at = SYSDATETIME(), spare_part = @sparePart, " +
                        // a leftover (spare part) box keeps its real piece count, so box.qty_per_box = qty on the label
                        "qty_per_box = CASE WHEN @sparePart = 1 AND @scans < qty_per_box THEN @scans ELSE qty_per_box END, " +
                            "checker_name = COALESCE(checker_name, @checker) WHERE id = @box");
                        cmd.Parameters.AddWithValue("@sparePart", sparePart);
                        cmd.Parameters.AddWithValue("@scans", scansInBox);
                        cmd.Parameters.AddWithValue("@checker",
                            string.IsNullOrWhiteSpace(checkerName) ? DBNull.Value : checkerName.Trim());
                        cmd.Parameters.AddWithValue("@box", boxId);
                        cmd.ExecuteNonQuery();
                        closedSerials.Add(boxSerial);
                    }
                }

                int completedBoxes;
                using (var cmd = Command(con, tx,
                    "SELECT COUNT(*) FROM dbo.box WHERE tanggal = @tanggal AND line_production_id = @lp " +
                    "AND barcode = @barcode AND closed_at IS NOT NULL"))
                {
                    AddJobParameters(cmd, tanggal, lineProductionId, jobBarcode);
                    completedBoxes = Convert.ToInt32(cmd.ExecuteScalar());
                }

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
        public static ScanResult RecordStickerScan(DateTime tanggal, int lineProductionId, string barcode, string serial,
            int qtyPerBox, int plannedQuantity, int rowFirstNo, int rowLastNo, int rowQuantity, string? checkerName = null, bool isSparePart = false)
        {
            serial = (serial ?? "").Trim();
            barcode = (barcode ?? "").Trim();
            if (serial.Length == 0)
                return Reject(ScanOutcome.InvalidInput, "Kode scan kosong.");
            if (qtyPerBox <= 0)
                return Reject(ScanOutcome.InvalidInput, "Qty per box produk ini belum diatur. Scan tidak disimpan.");
            if (plannedQuantity <= 0 || rowQuantity <= 0)
                return Reject(ScanOutcome.InvalidInput, "Jumlah job belum valid. Scan tidak disimpan.");

            using var con = new SqlConnection(ConnectionString);
            con.Open();
            // No explicit Rollback needed on early returns: disposing an uncommitted transaction rolls it back.
            using var tx = con.BeginTransaction();
            try
            {
                // 1. One scan at a time per job (date + line + product).
                using (var cmd = Command(con, tx,
                    "DECLARE @r INT; " +
                    "EXEC @r = sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000; " +
                    "SELECT @r;"))
                {
                    cmd.Parameters.AddWithValue("@res", "scan:" + tanggal.ToString("yyyyMMdd") + ":" + lineProductionId + ":" + barcode);
                    if (Convert.ToInt32(cmd.ExecuteScalar()) < 0)
                        return Reject(ScanOutcome.Busy, "Sistem sedang sibuk. Scan ulang item ini.");
                }

                // 2. The serial must belong to a sticker printed for this exact job.
                long printStickerId;
                int stickerNo = 0;
                using (var cmd = Command(con, tx,
                    "SELECT id, sticker_no FROM print_sticker " +
                    "WHERE tanggal = @tanggal AND line_production_id = @lp AND barcode = @barcode AND serial = @serial"))
                {
                    AddJobParameters(cmd, tanggal, lineProductionId, barcode);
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
                            "WHERE tanggal = @tanggal AND line_production_id = @lp AND serial = @serial";
                        cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
                        cmd.Parameters.AddWithValue("@lp", lineProductionId);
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

                int totalBefore, rowBefore;
                using (var cmd = Command(con, tx,
                    "SELECT COUNT(*), COUNT(CASE WHEN s.sticker_no >= @firstNo AND s.sticker_no <= @lastNo THEN 1 END) " +
                    "FROM sticker_scan c JOIN print_sticker s ON s.id = c.print_sticker_id " +
                    "WHERE s.tanggal = @tanggal AND s.line_production_id = @lp AND s.barcode = @barcode"))
                {
                    AddJobParameters(cmd, tanggal, lineProductionId, barcode);
                    cmd.Parameters.AddWithValue("@firstNo", rowFirstNo);
                    cmd.Parameters.AddWithValue("@lastNo", rowLastNo);
                    using var reader = cmd.ExecuteReader();
                    reader.Read();
                    totalBefore = reader.GetInt32(0);
                    rowBefore = reader.GetInt32(1);
                }
                if (totalBefore >= plannedQuantity || rowBefore >= rowQuantity)
                    return Reject(ScanOutcome.JobFull, "Jumlah scan untuk job ini sudah mencapai jumlah rencana.");

                // 5. The open box of this job, or a new one.
                int boxId;
                using (var cmd = Command(con, tx,
                    "SELECT TOP (1) id FROM dbo.box " +
                    "WHERE tanggal = @tanggal AND line_production_id = @lp AND barcode = @barcode AND closed_at IS NULL " +
                    "ORDER BY box_no DESC"))
                {
                    AddJobParameters(cmd, tanggal, lineProductionId, barcode);
                    object? value = cmd.ExecuteScalar();
                    if (value == null || value == DBNull.Value)
                    {
                        cmd.Parameters.Clear();
                        // Box name (stored in box.serial, the content of the box label QR):
                        //   B + yyMMdd + "." + line map code + "." + barcode + "." + box number with 3 digits
                        //   e.g. B261119.13.9CE.001  (a box number above 999 simply gets more digits).
                        // The map code is the same one DailyScheduler puts in the sticker serials. When the line has no map code
                        // the name stays empty (NULL) instead of getting a wrong name. box_no is unique per job and the whole
                        // insert runs inside the job's application lock, so the name is unique too (UX_box_serial).
                        cmd.CommandText =
                            "INSERT INTO dbo.box (tanggal, line_production_id, barcode, box_no, serial, qty_per_box, windows_user, machine_name) " +
                            "OUTPUT INSERTED.id " +
                            "SELECT @tanggal, @lp, @barcode, n.box_no, " +
                            "       CASE WHEN m.map_code IS NULL THEN NULL " +
                            "            ELSE N'B' + CONVERT(NVARCHAR(6), @tanggal, 12) + N'.' + m.map_code + N'.' + @barcode + N'.' + " +
                            "                 CASE WHEN n.box_no < 1000 THEN RIGHT(N'00' + CAST(n.box_no AS NVARCHAR(10)), 3) " +
                            "                      ELSE CAST(n.box_no AS NVARCHAR(10)) END " +
                            "       END, " +
                            "       @qty, @user, @machine " +
                            "FROM (SELECT ISNULL(MAX(box_no), 0) + 1 AS box_no FROM dbo.box " +
                            "      WHERE tanggal = @tanggal AND line_production_id = @lp AND barcode = @barcode) n " +
                            "OUTER APPLY (SELECT NULLIF(LTRIM(RTRIM(map_code)), N'') AS map_code " +
                            "            FROM dbo.line_production WHERE id = @lp) m";
                        AddJobParameters(cmd, tanggal, lineProductionId, barcode);
                        cmd.Parameters.AddWithValue("@qty", qtyPerBox);
                        cmd.Parameters.AddWithValue("@user", Environment.UserName);
                        cmd.Parameters.AddWithValue("@machine", Environment.MachineName);
                        boxId = Convert.ToInt32(cmd.ExecuteScalar());
                    }
                    else boxId = Convert.ToInt32(value);
                }

                // 6. Save the scan.
                using (var cmd = Command(con, tx,
                    "INSERT INTO sticker_scan (print_sticker_id, box_id, windows_user, machine_name) " +
                    "VALUES (@id, @box, @user, @machine)"))
                {
                    cmd.Parameters.AddWithValue("@id", printStickerId);
                    cmd.Parameters.AddWithValue("@box", boxId);
                    cmd.Parameters.AddWithValue("@user", ScanUser(checkerName));
                    cmd.Parameters.AddWithValue("@machine", Environment.MachineName);
                    cmd.ExecuteNonQuery();
                }

                // 7. Close the box when it is full, or when this was the last piece of the job (spare-part box).
                int scansInBox;
                using (var cmd = Command(con, tx, "SELECT COUNT(*) FROM sticker_scan WHERE box_id = @box"))
                {
                    cmd.Parameters.AddWithValue("@box", boxId);
                    scansInBox = Convert.ToInt32(cmd.ExecuteScalar());
                }

                bool jobComplete = totalBefore + 1 >= plannedQuantity;
                // Spare-box carry-over DISABLED for now: a spare-part box is also closed at the end of this ROW, so the
                // next row of the same barcode starts a fresh box. To bring the carry-over back, drop "|| rowComplete".
                bool rowComplete = rowBefore + 1 >= rowQuantity;
                bool closeBox = scansInBox >= qtyPerBox || jobComplete || rowComplete;
                bool sparePart = scansInBox < qtyPerBox || (rowComplete && isSparePart);
                if (closeBox)
                {
                    using var cmd = Command(con, tx,
                        "UPDATE dbo.box SET closed_at = SYSDATETIME(), spare_part = @sparePart, " +
                        // a leftover (spare part) box keeps its real piece count, so box.qty_per_box = qty on the label
                        "qty_per_box = CASE WHEN @sparePart = 1 AND @scans < qty_per_box THEN @scans ELSE qty_per_box END, " +
                        "checker_name = COALESCE(checker_name, @checker) WHERE id = @box");
                    cmd.Parameters.AddWithValue("@sparePart", sparePart);
                        cmd.Parameters.AddWithValue("@scans", scansInBox);
                    // The Checker on duty when the box closed, so Terima Box shows who is responsible even when the label
                    // never printed. A print later overwrites it with the Checker on the label, as before.
                    cmd.Parameters.AddWithValue("@checker",
                        string.IsNullOrWhiteSpace(checkerName) ? DBNull.Value : checkerName.Trim());
                    cmd.Parameters.AddWithValue("@box", boxId);
                    cmd.ExecuteNonQuery();
                }

                int completedBoxes;
                using (var cmd = Command(con, tx,
                    "SELECT COUNT(*) FROM dbo.box WHERE tanggal = @tanggal AND line_production_id = @lp " +
                    "AND barcode = @barcode AND closed_at IS NOT NULL"))
                {
                    AddJobParameters(cmd, tanggal, lineProductionId, barcode);
                    completedBoxes = Convert.ToInt32(cmd.ExecuteScalar());
                }

                string boxSerial = "";
                using (var cmd = Command(con, tx, "SELECT serial FROM dbo.box WHERE id = @box"))
                {
                    cmd.Parameters.AddWithValue("@box", boxId);
                    object? v = cmd.ExecuteScalar();
                    if (v != null && v != DBNull.Value) boxSerial = Convert.ToString(v) ?? "";
                }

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
        public static List<string> GetBoxScans(int lineProductionId, string boxSerial)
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
                "WHERE b.line_production_id = @lp AND b.serial = @serial " +
                "ORDER BY ss.id", con);
            cmd.Parameters.AddWithValue("@lp", lineProductionId);
            cmd.Parameters.AddWithValue("@serial", boxSerial);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!r.IsDBNull(0)) result.Add(r.GetString(0));
            }
            return result;
        }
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
            PosisiPart == o.PosisiPart && Qty == o.Qty && IsSparePart == o.IsSparePart && JamTutupBox == o.JamTutupBox &&
            Status == o.Status && JamTerima == o.JamTerima && LabelStatus == o.LabelStatus &&
            CheckerName == o.CheckerName;
    }
}
