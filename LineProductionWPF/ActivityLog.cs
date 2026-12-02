using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;

namespace LineProductionWPF
{
    /// <summary>One line of the "Log Activity" tab.</summary>
    public sealed class ActivityEntry
    {
        public DateTime Time { get; init; }
        public string Kind { get; init; } = "";      // Job, Scan, Ditolak, Peringatan, Revisi, Box, Catatan, Kendala, Error, Info
        public string Message { get; init; } = "";
        public string TimeText => Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Everything that happens on this station (job started / finished, stickers scanned / rejected / warned, schedule
    /// revisions, boxes, errors). Oldest first, newest at the bottom. Kept in memory for the tab and appended to
    /// %LocalAppData%\LineProductionWPF\activity_yyyyMMdd.log, so a restart shows the rest of today again.
    /// Safe to call from any thread. Never throws.
    /// </summary>
    public static class ActivityLog
    {
        private const int MaxEntries = 5000;
        private static readonly object FileGate = new object();
        private static DateTime _loadedDay = DateTime.MinValue;

        public static ObservableCollection<ActivityEntry> Entries { get; } = new ObservableCollection<ActivityEntry>();

        private static string Dir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LineProductionWPF");

        private static string FileFor(DateTime day) =>
            Path.Combine(Dir, "activity_" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");

        public static void Add(string kind, string message)
        {
            var entry = new ActivityEntry { Time = DateTime.Now, Kind = kind, Message = (message ?? "").Replace(Environment.NewLine, " | ") };
            try
            {
                lock (FileGate)
                {
                    Directory.CreateDirectory(Dir);
                    File.AppendAllText(FileFor(entry.Time),
                        entry.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "\t" + entry.Kind + "\t" + entry.Message + Environment.NewLine);
                }
            }
            catch
            {
                // the tab still shows it
            }

            try
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher == null) return;
                if (dispatcher.CheckAccess()) AddOnUi(entry);
                else dispatcher.BeginInvoke(new Action(() => AddOnUi(entry)));
            }
            catch
            {
                // logging must never break the app
            }
        }

        private static void AddOnUi(ActivityEntry entry)
        {
            // a new day: start the list again (yesterday stays in its own file)
            if (_loadedDay != DateTime.MinValue && entry.Time.Date != _loadedDay)
            {
                Entries.Clear();
                _loadedDay = entry.Time.Date;
            }
            Entries.Add(entry);
            while (Entries.Count > MaxEntries) Entries.RemoveAt(0);
        }

        /// <summary>Loads today's file into the list (once per day). Call on the UI thread at startup.</summary>
        public static void LoadToday()
        {
            DateTime today = DateTime.Today;
            if (_loadedDay == today) return;
            _loadedDay = today;
            Entries.Clear();
            try
            {
                string path = FileFor(today);
                if (!File.Exists(path)) return;
                string[] lines;
                lock (FileGate) lines = File.ReadAllLines(path);
                foreach (string line in lines.Skip(Math.Max(0, lines.Length - MaxEntries)))
                {
                    string[] parts = line.Split('\t', 3);
                    if (parts.Length < 3 || !TimeSpan.TryParseExact(parts[0], @"hh\:mm\:ss", CultureInfo.InvariantCulture, out TimeSpan t)) continue;
                    Entries.Add(new ActivityEntry { Time = today + t, Kind = parts[1], Message = parts[2] });
                }
            }
            catch
            {
                // unreadable file: start with an empty list
            }
        }
    }
}
