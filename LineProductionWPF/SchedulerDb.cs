using Microsoft.Data.SqlClient;
using Sungwoo.Connection;

namespace LineProductionWPF
{
    /// <summary>
    /// Access to the DailyScheduler database: reads schedules and records production sticker scans.
    /// Uses the same connection settings as DailyScheduler (Connection.Shared in that repository).
    /// Split by topic into partial files:
    /// SchedulerDb.cs (connection, settings, shared helpers), SchedulerDb.Schedule.cs (lines, jobs, revisions),
    /// SchedulerDb.Scans.cs (sticker + manual scans), SchedulerDb.Boxes.cs (boxes, labels, reprints).
    /// </summary>
    public static partial class SchedulerDb
    {
        private static string ConnectionString => DbConnectionStore.ConnectionString("LineProductionWPF");

        /// <summary>Address of the production website (page without the filter). AppSettings.WebUrl overrides it.</summary>
        private const string DefaultWebUrl = "http://192.168.1.194:8080/swi/pages/bpbj/production-all-lines.php";

        /// <summary>
        /// Website address showing this line, e.g. old name "RC0 # 2" gives ...production-all-lines.php?filter_line=RC0+%23+2
        /// The website knows the line by its OLD name; a line without old_name falls back to its current name.
        /// </summary>
        public static string BuildWebUrl(KanbanLine line)
        {
            string baseUrl = AppSettings.Current.WebUrl is { Length: > 0 } url ? url : DefaultWebUrl;
            string filter = string.IsNullOrWhiteSpace(line.OldName) ? line.Name : line.OldName;
            return baseUrl + "?filter_line=" + System.Net.WebUtility.UrlEncode(filter);
        }

        /// <summary>
        /// Company name printed in the footer of the box label, set in Pengaturan.
        /// Missing: the footer stays empty (so a forgotten name is easy to notice on the first label).
        /// </summary>
        public static string CompanyName => AppSettings.Current.CompanyName;

        /// <summary>
        /// Loads the work calendar saved in DailyScheduler (gear button, table dbo.app_setting key 'work_calendar', sql/012
        /// in the DailyScheduler repo) into the shared WorkCalendar, so both apps calculate the same times.
        /// Nothing saved / no table yet / offline: the calendar in use stays as it is (at first the local copy of the last one).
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
                if (v is string json && ProductionTime.Shared.WorkCalendarSettings.FromJson(json) is { } loaded)
                    ProductionTime.Shared.WorkCalendar.Settings = loaded;
            }
            catch (Exception ex)
            {
                AppLog.Error("LoadWorkCalendar", ex);   // keep the calendar already in use; the next refresh tries again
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
            catch (Exception ex)
            {
                AppLog.Error("GetCustomerLogo", ex);   // table not yet migrated or DB unreachable: returns null
            }
            return null;
        }
    }
}
