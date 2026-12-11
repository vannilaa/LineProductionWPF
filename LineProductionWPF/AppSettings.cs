using System;
using System.IO;
using System.Text.Json;
using Sungwoo.Connection;

namespace LineProductionWPF
{
    /// <summary>One line's Checker and the day it was entered (yyyy-MM-dd).</summary>
    public sealed class CheckerEntry
    {
        public string Name { get; set; } = "";
        public string Date { get; set; } = "";
    }

    /// <summary>
    /// Settings of this PC, changed in the Pengaturan (gear) window and saved to
    /// %LocalAppData%\LineProductionWPF\settings.json (next to kanban_pauses.json).
    /// The database connection is not here: it is shared with DailyScheduler (DbConnectionStore).
    /// </summary>
    public sealed class AppSettings
    {
        // ---- Line of this PC ----
        /// <summary>line_production.map_code opened last on this PC (empty = none yet: the line picker opens on the first start).</summary>
        public string LastLineCode { get; set; } = "";

        // ---- Checker (printed on the box label, saved per print in box_print_job) ----
        /// <summary>Checker per line, key = line_production.map_code. Local to this PC, so another PC never changes it.</summary>
        public System.Collections.Generic.Dictionary<string, CheckerEntry> LineCheckers { get; set; } = new();

        // ---- Sub Assy container (several lines on one screen) ----
        /// <summary>How many line panels are on screen (1 = the normal single line).</summary>
        public int ContainerCount { get; set; } = 1;
        /// <summary>map_code of panel 2, 3, ... ("" = nothing picked yet). Panel 1 is the line in LastLineCode.</summary>
        public System.Collections.Generic.List<string> ContainerLines { get; set; } = new();

        // ---- Box label / website ----
        /// <summary>Company name in the footer of the box label.</summary>
        public string CompanyName { get; set; } = "";
        /// <summary>Production website address. Empty = the built-in default.</summary>
        public string WebUrl { get; set; } = "";

        /// <summary>Copies "Company=" and "WebUrl=" from an old db.ini into empty settings, so db.ini can be deleted.</summary>
        public static void ImportOldIni()
        {
            AppSettings st = Current;
            string company = st.CompanyName.Length == 0 ? DbConnectionStore.ReadOldIni("Company") ?? "" : "";
            string url = st.WebUrl.Length == 0 ? DbConnectionStore.ReadOldIni("WebUrl") ?? "" : "";
            if (company.Length == 0 && url.Length == 0) return;
            if (company.Length > 0) st.CompanyName = company;
            if (url.Length > 0) st.WebUrl = url;
            if (Save() is { } error) AppLog.Error("AppSettings.ImportOldIni", new IOException(error));
        }

        // ---- Box label printer ----
        /// <summary>Printer for box labels. Empty = the Windows default printer.</summary>
        public string PrinterName { get; set; } = "";

        // ---- ESP (serial / COM) ----
        public string EspPort { get; set; } = "";
        public int EspBaud { get; set; } = 115200;
        /// <summary>0 = none, 1 = Newline, 2 = Carriage return, 3 = Both NL &amp; CR (same order as the serial monitor).</summary>
        public int EspLineEnding { get; set; } = 0;
        /// <summary>Connect to <see cref="EspPort"/> when the app starts.</summary>
        public bool EspAutoConnect { get; set; } = false;

        /// <summary>The Checker entered today for this line, or "" when none (a new day asks again).</summary>
        public string CheckerFor(string lineId) =>
            LineCheckers.TryGetValue(lineId, out var c) && c.Date == Today ? CapitalizeName(c.Name) : "";

        /// <summary>Sets today's Checker of this line (call <see cref="Save"/> after).</summary>
        /// Writes "Checker diisi" / "Checker diganti" to the Log Activity tab when the name changes.
        public void SetChecker(string lineId, string name, string? lineName = null, bool subAssy = false)
        {
            string before = CheckerFor(lineId);
            string after = CapitalizeName(name);
            LineCheckers[lineId] = new CheckerEntry { Name = after, Date = Today };
            string where = string.IsNullOrWhiteSpace(lineName) ? "" : " (" + lineName + ")";
            string role = RoleName(subAssy);
            if (before.Length == 0) ActivityLog.Add(role, role + " diisi: " + after + where);
            else if (!string.Equals(before, after, StringComparison.Ordinal))
                ActivityLog.Add(role, role + " diganti: " + before + " -> " + after + where);
        }

        /// <summary>What the screens call the person on duty: "Operator" on Sub Assy, "Checker" elsewhere (same saved name).</summary>
        public static string RoleName(bool subAssy) => subAssy ? "Operator" : "Checker";

        /// <summary>First letter of every word upper case ("fachri" → "Fachri", "muhammad fachri" → "Muhammad Fachri");
        /// the other letters stay as typed. Extra spaces are removed.</summary>
        public static string CapitalizeName(string? name)
        {
            var words = (name ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < words.Length; i++)
                words[i] = char.ToUpper(words[i][0], System.Globalization.CultureInfo.CurrentCulture) + words[i][1..];
            return string.Join(" ", words);
        }

        private static string Today => DateTime.Today.ToString("yyyy-MM-dd");

        // ---------------- load / save ----------------
        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LineProductionWPF", "settings.json");

        private static AppSettings? _current;

        /// <summary>The settings of this PC (loaded once; defaults when the file is missing or broken).</summary>
        public static AppSettings Current => _current ??= Load();

        private static AppSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
            }
            catch (Exception ex) { AppLog.Error("AppSettings.Load", ex); }   // broken file: start with defaults
            return new AppSettings();
        }

        /// <summary>Saves <see cref="Current"/>. Returns an error message, or null when saved.</summary>
        public static string? Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true }));
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }
    }
}
