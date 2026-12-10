using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace LineProductionWPF
{
    /// <summary>
    /// The line part of sticker and box serials: the line's prefix (line_production.line_group_prefix, e.g. "E") followed by the
    /// line number of its name as ONE hex digit ("RC0 #01" = E1, "WEB BKL #10" = WA, a name without a number = W0).
    /// A line without a prefix (discontinued), or with a number above 15, keeps its map_code. map_code stays the key of
    /// the line everywhere else (schedule, scans, boxes, authorization); only the serial text changes.
    /// DailyScheduler (SerialCode.cs) has the same rule: keep both in sync.
    /// </summary>
    public static class SerialCode
    {
        private static readonly Regex LineNumber = new(@"#\s*(\d+)\s*$", RegexOptions.Compiled);

        public static string For(string? lineName, string? prefix, string mapCode)
        {
            string fallback = (mapCode ?? string.Empty).Trim();
            string p = (prefix ?? string.Empty).Trim().ToUpperInvariant();
            if (p.Length == 0) return fallback;

            int number = 0;
            Match m = LineNumber.Match(lineName ?? string.Empty);
            if (m.Success && (!int.TryParse(m.Groups[1].Value, out number) || number > 15)) return fallback;

            return p + number.ToString("X");
        }
    }

    public static partial class SchedulerDb
    {
        /// <summary>The line part of the serials of this line (see <see cref="SerialCode"/>); the map code itself when the line is unknown.</summary>
        internal static string GetSerialCode(SqlConnection con, SqlTransaction tx, string lineCode)
        {
            string code = lineCode.Trim();
            using var cmd = Command(con, tx, "SELECT name, line_group_prefix FROM dbo.line_production WHERE map_code = @lp");
            cmd.Parameters.AddWithValue("@lp", code);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return code;
            return SerialCode.For(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), code);
        }
    }
}
