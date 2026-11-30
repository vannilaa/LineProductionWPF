using System.IO;
using System.Text;
using Microsoft.Data.SqlClient;

namespace LineProductionWPF
{
    /// <summary>
    /// Access to the DailyScheduler database: reads schedules and records production sticker scans.
    /// Uses the same db.ini as DailyScheduler (put it next to the .exe).
    /// Split by topic into partial files:
    /// SchedulerDb.cs (connection, settings, shared helpers), SchedulerDb.Schedule.cs (lines, jobs, revisions),
    /// SchedulerDb.Scans.cs (sticker + manual scans), SchedulerDb.Boxes.cs (boxes, labels, reprints).
    /// </summary>
    public static partial class SchedulerDb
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
            string baseUrl = ReadSetting("WebUrl") ?? DefaultWebUrl;
            string filter = string.IsNullOrWhiteSpace(line.OldName) ? line.Name : line.OldName;
            return baseUrl + "?filter_line=" + System.Net.WebUtility.UrlEncode(filter);
        }

        /// <summary>
        /// Company name printed in the footer of the box label: "Company=" in db.ini, e.g. Company=PT. SUNGWOO INDONESIA.
        /// Missing: the footer stays empty (so a forgotten line is easy to notice on the first label).
        /// </summary>
        public static string CompanyName => ReadSetting("Company") ?? "";

        /// <summary>The value of "Key=value" in db.ini (key not case sensitive, last one wins), or null when missing/empty.</summary>
        private static string? ReadSetting(string key)
        {
            string? value = null;
            try
            {
                if (File.Exists(SettingsPath))
                    foreach (string raw in File.ReadAllLines(SettingsPath))
                    {
                        string t = raw.Trim();
                        int eq = t.IndexOf('=');
                        if (eq > 0 && t.Length > eq + 1 && t.Substring(0, eq).Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                            value = t.Substring(eq + 1).Trim();
                    }
            }
            catch (IOException ex)
            {
                AppLog.Error("ReadSetting " + key, ex);
            }
            return string.IsNullOrEmpty(value) ? null : value;
        }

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
