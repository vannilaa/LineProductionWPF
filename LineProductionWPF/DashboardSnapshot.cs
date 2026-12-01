namespace LineProductionWPF
{
    /// <summary>
    /// Everything the dashboard reads from the database in one refresh. Loaded off the UI thread; the window only
    /// draws it. A part that fails to load is left null so the window keeps what is already on screen, and the
    /// next refresh tries again.
    /// </summary>
    public sealed class DashboardSnapshot
    {
        public List<KanbanJob> Jobs { get; private init; } = new List<KanbanJob>();
        public List<ScannedBoxRow>? CompletedBoxes { get; private init; }
        public Dictionary<(string Barcode, int Urutan, int Hour), int>? HourlyScans { get; private init; }
        public Dictionary<string, KanbanJob>? ScanProducts { get; private init; }
        public List<LineNote>? Notes { get; private init; }
        public SchedulerDb.ScheduleRevision? Revision { get; private init; }
        public string? RevisionReadError { get; private init; }

        /// <summary>Reads one refresh. Throws only when the job list itself cannot be read.</summary>
        public static async Task<DashboardSnapshot> LoadAsync(DateTime date, int lineProductionId)
        {
            // the work calendar can be changed in DailyScheduler at any time: read it with every refresh
            await Task.Run(SchedulerDb.LoadWorkCalendar);
            var jobs = await Task.Run(() => SchedulerDb.LoadJobs(date, lineProductionId));

            // Read separately: a failure here must not stop the job list from refreshing.
            List<ScannedBoxRow>? completedBoxes = null;
            try
            {
                completedBoxes = await Task.Run(() => SchedulerDb.LoadCompletedBoxes(date, lineProductionId));
            }
            catch (Exception ex)
            {
                AppLog.Error("LoadCompletedBoxes", ex);   // keep the rows already on screen
            }

            Dictionary<(string Barcode, int Urutan, int Hour), int>? hourlyScans = null;
            Dictionary<string, KanbanJob>? scanProducts = null;
            try
            {
                hourlyScans = await Task.Run(() =>
                {
                    var scans = SchedulerDb.LoadHourlyScans(date, lineProductionId, out var products);
                    scanProducts = products;
                    return scans;
                });
            }
            catch (Exception ex)
            {
                AppLog.Error("LoadHourlyScans", ex);      // keep the per-hour actuals already on screen
            }

            List<LineNote>? notes = null;
            try
            {
                notes = await Task.Run(() => SchedulerDb.LoadNotes(date, lineProductionId));
            }
            catch (Exception ex)
            {
                AppLog.Error("LoadNotes", ex);            // e.g. sql/019 not run yet: the per-Jam table just has no notes
            }

            SchedulerDb.ScheduleRevision? revision = null;
            string? revisionReadError = null;
            try
            {
                revision = await Task.Run(() => SchedulerDb.LoadLatestRevision(date, lineProductionId));
            }
            catch (Exception ex)
            {
                revisionReadError = ex.Message;
            }

            return new DashboardSnapshot
            {
                Jobs = jobs,
                CompletedBoxes = completedBoxes,
                HourlyScans = hourlyScans,
                ScanProducts = scanProducts,
                Notes = notes,
                Revision = revision,
                RevisionReadError = revisionReadError
            };
        }
    }
}
