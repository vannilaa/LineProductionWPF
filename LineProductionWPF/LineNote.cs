using System.Globalization;

namespace LineProductionWPF
{
    /// <summary>
    /// One Catatan / Kendala of a line for one day (table dbo.line_note, DailyScheduler sql/019).
    /// Add-only for now: written by LineNoteEditWindow, read by LineNoteWindow, the per-Jam table and DailyScheduler Cek Scan.
    /// </summary>
    public sealed class LineNote
    {
        public const string KindCatatan = "Catatan";
        public const string KindKendala = "Kendala";

        /// <summary>4M + Environment (+ Lainnya). Must match CK_line_note_kategori in sql/019.</summary>
        public static readonly string[] Categories = { "Man", "Machine", "Material", "Method", "Environment", "Lainnya" };

        public int Id { get; set; }
        public string Kind { get; set; } = KindCatatan;
        public DateTime JamKejadian { get; set; }

        // job (Barcode null = note for the whole line)
        public string? Barcode { get; set; }
        public int? Occurrence { get; set; }
        public string PartNumber { get; set; } = "";
        public string Model { get; set; } = "";
        public string PosisiPart { get; set; } = "";
        public string JobNo { get; set; } = "";

        // whole-line note: the job it was made in (running at Jam kejadian); shown with that job in Cek Scan and per Jam
        public string? ContextBarcode { get; set; }
        public int? ContextOccurrence { get; set; }

        public string Kategori { get; set; } = "";
        public int? NgQty { get; set; }
        public string ItemText { get; set; } = "";
        public string NoteText { get; set; } = "";         // Catatan text, or Masalah of a Kendala
        public string Countermeasure { get; set; } = "";   // Penanggulangan (Kendala only, may be empty)
        public string CheckerName { get; set; } = "";

        public bool IsKendala => Kind == KindKendala;
        public string JamText => JamKejadian.ToString("HH:mm", CultureInfo.InvariantCulture);
        public string NgText => NgQty.HasValue ? NgQty.Value.ToString(CultureInfo.InvariantCulture) : "";

        /// <summary>"part number;model;position+part;job no", or "(seluruh line)" for a note without a job.</summary>
        public string JobText => Barcode == null ? "(seluruh line)" : JobName(PartNumber, Model, PosisiPart, JobNo);

        /// <summary>Shown in the per-Jam table: "⚠ masalah (84-90)" for a Kendala, the plain text for a Catatan.</summary>
        public string HourText => IsKendala
            ? "⚠ " + NoteText + (ItemText.Length > 0 ? " (" + ItemText + ")" : "")
            : NoteText;

        /// <summary>The agreed job name: part number;model;position+part;job no (empty parts are left out).</summary>
        public static string JobName(string partNumber, string model, string posisiPart, string jobNo) =>
            string.Join(";", new[] { partNumber, model, posisiPart, jobNo }.Where(x => !string.IsNullOrWhiteSpace(x) && x != "-"));

        public static string JobName(KanbanJob job) =>
            JobName(job.PartNumber, job.Model, job.PosisiPart, job.JobNo) +
            (job.SameBarcodeRows > 1 ? "  [" + job.Occurrence + "/" + job.SameBarcodeRows + "]" : "");
    }

    /// <summary>Item numbers typed like the DailyScheduler print window: "2,3,80,365" or "1-10,25".</summary>
    public static class ItemNumbers
    {
        public const int MaxItems = 2000;

        /// <summary>Parses the text into sorted, distinct numbers. Returns false with a message when the text is wrong.</summary>
        public static bool TryParse(string text, out List<int> numbers, out string error)
        {
            numbers = new List<int>();
            error = "";
            var set = new SortedSet<int>();
            foreach (string raw in (text ?? "").Split(','))
            {
                string part = raw.Trim();
                if (part.Length == 0) continue;
                int dash = part.IndexOf('-');
                if (dash < 0)
                {
                    if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int one) || one < 1)
                    {
                        error = "Nomor item \"" + part + "\" tidak valid.";
                        return false;
                    }
                    set.Add(one);
                }
                else
                {
                    if (!int.TryParse(part.Substring(0, dash).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int from) ||
                        !int.TryParse(part.Substring(dash + 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int to) ||
                        from < 1 || to < from)
                    {
                        error = "Rentang item \"" + part + "\" tidak valid (contoh: 1-10).";
                        return false;
                    }
                    if (to - from + 1 > MaxItems)
                    {
                        error = "Rentang item terlalu besar (maksimal " + MaxItems + " item).";
                        return false;
                    }
                    for (int i = from; i <= to; i++) set.Add(i);
                }
                if (set.Count > MaxItems)
                {
                    error = "Terlalu banyak item (maksimal " + MaxItems + ").";
                    return false;
                }
            }
            numbers = set.ToList();
            return true;
        }

        /// <summary>[84, 85, 86, 90] -> "84-86, 90" (numbers must be sorted).</summary>
        public static string Format(IList<int> numbers)
        {
            var parts = new List<string>();
            int i = 0;
            while (i < numbers.Count)
            {
                int start = numbers[i];
                int end = start;
                while (i + 1 < numbers.Count && numbers[i + 1] == end + 1) { i++; end = numbers[i]; }
                parts.Add(start == end ? start.ToString(CultureInfo.InvariantCulture)
                                       : start.ToString(CultureInfo.InvariantCulture) + "-" + end.ToString(CultureInfo.InvariantCulture));
                i++;
            }
            return string.Join(", ", parts);
        }
    }
}
