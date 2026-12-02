using System.Globalization;
using ProductionTime.Shared;

namespace LineProductionWPF
{
    /// <summary>One row of the "Jadwal Produksi (per Jam)" table: one part number inside one clock hour.</summary>
    public class HourSlotRow
    {
        public int Hour { get; set; }                 // clock hour, 8 = 08:00-09:00
        public string Barcode { get; set; } = "";
        public int Urutan { get; set; }               // schedule row the target comes from (0 = not planned in this hour)
        public int SourceUrutan { get; set; }         // schedule row the scans belong to (by sticker number); 0 = row no longer in the schedule

        public string JamText { get; set; } = "";     // "1", "2", ... only on the first row of the hour
        public string CycleText { get; set; } = "";   // "08:00-09:00", only on the first row of the hour
        public string PartNumber { get; set; } = "";
        public string Model { get; set; } = "";
        public string PosisiPart { get; set; } = "";
        public int Actual { get; set; }
        public int Target { get; set; }
        public string Note { get; set; } = "";        // "di luar rencana" for scans in an hour the plan did not have them
        public string NoteText { get; set; } = "";            // Catatan/Kendala column: one note per line (set by AssignNotes)
        public string CountermeasureText { get; set; } = "";  // Countermeasure column: same lines as NoteText ("" for a Catatan)
        public string? NoteToolTip => NoteText.Length == 0 ? null : NoteText + (CountermeasureText.Trim().Length > 0 ? "\n\nCountermeasure:\n" + CountermeasureText.Trim() : "");

        public bool IsFirstOfHour { get; set; }
        public bool IsCurrentHour { get; set; }
        public bool IsCurrentJob { get; set; }        // current hour + the job that is running now (same Urutan, not just same part number)
        /// <summary>"" = hour not over yet (or nothing planned), "Ok" = target reached, "Short" = below target.</summary>
        public string ActualKind { get; set; } = "";

        public string Key => Hour + "|" + Barcode + "|" + Urutan + "|" + SourceUrutan;

        public void CopyValuesFrom(HourSlotRow o)
        {
            JamText = o.JamText; CycleText = o.CycleText; PartNumber = o.PartNumber; Model = o.Model;
            PosisiPart = o.PosisiPart; Actual = o.Actual; Target = o.Target; Note = o.Note;
            IsFirstOfHour = o.IsFirstOfHour; IsCurrentHour = o.IsCurrentHour; IsCurrentJob = o.IsCurrentJob;
            ActualKind = o.ActualKind; NoteText = o.NoteText; CountermeasureText = o.CountermeasureText;
        }
    }

    /// <summary>
    /// Splits every job into clock hours (:00 marks), following the job's real / expected start (see TargetsPerHour):
    ///  - Target of a part in an hour = its pcs per hour x the working time of its run in that hour (rounded so the hours
    ///    add up to Jumlah). An hour that is only partly working time (start 07:30, overtime from 18:30, ...) gets its share,
    ///    e.g. 30 minutes = half the target per jam. Break time counts for nothing; an hour that is all break is not shown.
    ///    A job started early moves its targets (and the next jobs') earlier; a job finished early ends in that hour.
    ///  - Actual = real scans of that schedule ROW during that clock hour. The same part number can be in the schedule
    ///    more than once: each scan belongs to the row whose sticker numbers it falls in (see LoadJobs / LoadHourlyScans),
    ///    so row 1 (Jumlah 48) never takes the scans of row 2 (Jumlah 32). Scans in an hour the plan did not have that
    ///    part get their own row with target 0 ("di luar rencana"), so no scan is missing from the table.
    /// LineProductionWPF only: DailyScheduler does not use this table.
    /// </summary>
    public static class HourlyPlanBuilder
    {
        public static List<HourSlotRow> Build(IList<KanbanJob> jobs, IReadOnlyDictionary<(string Barcode, int Urutan, int Hour), int> scans,
                                              KanbanJob? current, DateTime date, DateTime now,
                                              IReadOnlyDictionary<string, KanbanJob>? scanProducts = null)
        {
            var planned = new List<HourSlotRow>();
            foreach (KanbanJob job in jobs)
            {
                if (job.Jumlah <= 0 || job.Target <= 0 || !job.PlannedStart.HasValue || !job.PlannedEnd.HasValue) continue;
                foreach (var (hourStart, target) in TargetsPerHour(job, scans))
                    planned.Add(NewRow(job, hourStart.Hour, target));
            }

            // actual scans: the planned row of that schedule row in that hour takes them; otherwise a row of its own
            var rows = new List<HourSlotRow>(planned);
            var taken = new HashSet<(string, int, int)>(new KeyComparer());
            foreach (HourSlotRow row in planned)
            {
                if (!taken.Add((row.Barcode, row.Urutan, row.Hour))) continue;
                row.Actual = scans.TryGetValue((row.Barcode, row.Urutan, row.Hour), out int n) ? n : 0;
            }
            // what is left of a schedule row at the start of this hour (urutan 0 = deleted row: whole barcode)
            int RemainingTarget(string barcode, int urutan, int hour)
            {
                bool Same(string b) => string.Equals(b, barcode, StringComparison.OrdinalIgnoreCase);
                int totalPlanned = jobs.Where(j => Same(j.Barcode) && (urutan == 0 || j.Urutan == urutan)).Sum(j => j.Jumlah);
                int scannedBefore = scans.Where(s => Same(s.Key.Barcode) && (urutan == 0 || s.Key.Urutan == urutan) && s.Key.Hour < hour).Sum(s => s.Value);
                return Math.Max(0, totalPlanned - scannedBefore);
            }

            foreach (var scan in scans.Where(s => s.Value > 0 && !taken.Contains((s.Key.Barcode, s.Key.Urutan, s.Key.Hour))))
            {
                // the row of these scans, or (row deleted) any row of that part, or the name from dbo.product
                KanbanJob? job = jobs.FirstOrDefault(j => j.Urutan == scan.Key.Urutan && string.Equals(j.Barcode, scan.Key.Barcode, StringComparison.OrdinalIgnoreCase))
                                 ?? jobs.FirstOrDefault(j => string.Equals(j.Barcode, scan.Key.Barcode, StringComparison.OrdinalIgnoreCase))
                                 ?? (scanProducts != null && scanProducts.TryGetValue(scan.Key.Barcode, out var p) ? p : null);
                HourSlotRow extra = job != null ? NewRow(job, scan.Key.Hour, RemainingTarget(scan.Key.Barcode, scan.Key.Urutan, scan.Key.Hour)) : new HourSlotRow { Hour = scan.Key.Hour, Barcode = scan.Key.Barcode, PartNumber = scan.Key.Barcode };
                extra.Urutan = 0;
                extra.SourceUrutan = scan.Key.Urutan;
                extra.Actual = scan.Value;
                extra.Note = "di luar rencana";
                rows.Add(extra);
            }

            bool today = date.Date == now.Date;
            // the running job is behind its run and has no row this hour: show what is left of it now. Not for a job
            // that has not started yet (e.g. Mulai 10:00 picked in DailyScheduler): it waits for its own hour.
            bool currentStarted = current != null && (current.Discan > 0 || !current.FlowStart.HasValue || current.FlowStart.Value <= now);
            if (today && current != null && !current.IsComplete && currentStarted &&
                !rows.Any(r => r.Hour == now.Hour && string.Equals(r.Barcode, current.Barcode, StringComparison.OrdinalIgnoreCase) &&
                               (r.Urutan == current.Urutan || r.SourceUrutan == current.Urutan)))
            {
                HourSlotRow late = NewRow(current, now.Hour, RemainingTarget(current.Barcode, current.Urutan, now.Hour));
                late.Urutan = 0;
                late.SourceUrutan = current.Urutan;
                rows.Add(late);
            }

            // hour order; inside an hour: planned rows in schedule order, unplanned scans last
            rows = rows.Select((r, i) => (r, i))
                       .OrderBy(x => x.r.Hour).ThenBy(x => x.r.Urutan == 0 ? 1 : 0).ThenBy(x => x.i)
                       .Select(x => x.r).ToList();

            int jam = 0, lastHour = -1;
            foreach (HourSlotRow row in rows)
            {
                if (row.Hour != lastHour)
                {
                    jam++;
                    lastHour = row.Hour;
                    row.IsFirstOfHour = true;
                    row.JamText = jam.ToString(CultureInfo.InvariantCulture);
                    row.CycleText = row.Hour.ToString("00") + ":00-" + ((row.Hour + 1) % 24).ToString("00") + ":00";
                }
                row.IsCurrentHour = today && row.Hour == now.Hour;
                // The running job is matched by its schedule row (Urutan), like the per-job tab: the same part number
                // can be in the schedule twice, and only the row of the job that runs now may light up.
                // An unplanned row (Urutan 0, "di luar rencana") of that part this hour = scans of the running job
                // when it runs late, so it lights up too.
                row.IsCurrentJob = row.IsCurrentHour && current != null && !current.IsComplete && currentStarted &&
                                   string.Equals(row.Barcode, current.Barcode, StringComparison.OrdinalIgnoreCase) &&
                                   (row.Urutan == current.Urutan || (row.Urutan == 0 && row.SourceUrutan == current.Urutan));
                bool hourOver = date.Date < now.Date || (today && row.Hour < now.Hour);
                row.ActualKind = !hourOver || row.Target <= 0 ? "" : row.Actual > row.Target ? "Ahead" : row.Actual == row.Target ? "Ok" : "Short";
            }
            return rows;
        }

        /// <summary>
        /// Target of one job per clock hour. The targets FOLLOW THE JOB, not the fixed plan:
        ///  - The job's run starts at its real start (started / finished job) or its expected start (waiting job, right
        ///    after the job before it is expected to end), see KanbanJob.FlowStart. A job started earlier than planned
        ///    gets its targets earlier, and the jobs after it move up too. Scans in an hour before that start (an
        ///    operator who started very early) pull the start back to that hour.
        ///  - From that start the job runs Jumlah / pcs-per-hour working hours; each hour gets the pcs-per-hour share of
        ///    the working seconds in it (break = nothing), rounded so the hours add up to Jumlah.
        ///  - A finished job ends in the hour of its last scan: what was still planned after that hour moves into it, so a
        ///    job done early (e.g. 80 pcs in one SAP pack) does not leave target in later hours that can never be met.
        /// Falls back to the fixed plan (PlannedStart - PlannedEnd) when no working time is found from the start.
        /// </summary>
        private static List<(DateTime HourStart, int Target)> TargetsPerHour(KanbanJob job,
            IReadOnlyDictionary<(string Barcode, int Urutan, int Hour), int> scans)
        {
            static DateTime HourOf(DateTime t) => new DateTime(t.Year, t.Month, t.Day, t.Hour, 0, 0);

            DateTime anchor = job.FlowStart ?? job.PlannedStart!.Value;
            int? firstScanHour = scans
                .Where(s => s.Value > 0 && s.Key.Urutan == job.Urutan && string.Equals(s.Key.Barcode, job.Barcode, StringComparison.OrdinalIgnoreCase))
                .Select(s => (int?)s.Key.Hour).Min();
            if (firstScanHour.HasValue && firstScanHour.Value < anchor.Hour)
                anchor = anchor.Date.AddHours(firstScanHour.Value);

            // working seconds of the run per clock hour, from the anchor until Jumlah / pcs-per-hour is used up
            double needed = job.Jumlah * 3600.0 / job.Target;
            var slices = new List<(DateTime HourStart, double Seconds)>();
            double cumulative = 0;
            DateTime t = anchor;
            for (int guard = 0; guard < 48 && cumulative < needed; guard++)
            {
                DateTime next = HourOf(t).AddHours(1);
                double seconds = WorkCalendar.WorkSecondsWithOvertime(t, next);
                if (seconds > 0)
                {
                    seconds = Math.Min(seconds, needed - cumulative);
                    slices.Add((HourOf(t), seconds));
                    cumulative += seconds;
                }
                t = next;
            }

            if (slices.Count == 0 || cumulative <= 0)
            {
                // no working time found: the fixed plan
                DateTime start = job.PlannedStart!.Value, end = job.PlannedEnd!.Value;
                for (DateTime x = start; x < end;)
                {
                    DateTime next = HourOf(x).AddHours(1);
                    DateTime sliceEnd = next < end ? next : end;
                    double seconds = WorkCalendar.WorkSecondsWithOvertime(x, sliceEnd);
                    if (seconds > 0) slices.Add((HourOf(x), seconds));
                    x = sliceEnd;
                }
                if (slices.Count == 0) slices.Add((HourOf(start), 1));
            }

            double total = slices.Sum(s => s.Seconds), sum = 0;
            int given = 0;
            var result = new List<(DateTime HourStart, int Target)>();
            foreach (var slice in slices)
            {
                sum += slice.Seconds;
                int upTo = (int)Math.Round(job.Jumlah * sum / total, MidpointRounding.AwayFromZero);
                result.Add((slice.HourStart, upTo - given));
                given = upTo;
            }

            // finished: nothing is planned after the hour of the last scan; that hour takes the rest
            if (job.IsComplete && job.LastScanAt.HasValue)
            {
                DateTime finishHour = HourOf(job.LastScanAt.Value);
                if (result.Any(r => r.HourStart > finishHour))
                {
                    var before = result.Where(r => r.HourStart < finishHour).ToList();
                    before.Add((finishHour, job.Jumlah - before.Sum(r => r.Target)));
                    result = before;
                }
            }
            return result.Where(r => r.Target > 0).ToList();
        }

        private sealed class KeyComparer : IEqualityComparer<(string, int, int)>
        {
            public bool Equals((string, int, int) a, (string, int, int) b) =>
                string.Equals(a.Item1, b.Item1, StringComparison.OrdinalIgnoreCase) && a.Item2 == b.Item2 && a.Item3 == b.Item3;
            public int GetHashCode((string, int, int) k) =>
                HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Item1), k.Item2, k.Item3);
        }

        private static HourSlotRow NewRow(KanbanJob job, int hour, int target) => new HourSlotRow
        {
            Hour = hour,
            Barcode = job.Barcode,
            Urutan = job.Urutan,
            PartNumber = job.PartNumber,
            Model = job.Model,
            PosisiPart = job.PosisiPart,
            Target = target
        };
    }
}
