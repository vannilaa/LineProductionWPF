using System.Windows;

namespace LineProductionWPF
{
    // Catatan/Kendala: the header button and the two per-Jam columns (Catatan/Kendala | Countermeasure).
    public partial class LinePanel
    {
        private void btnCatatan_Click(object sender, RoutedEventArgs e)
        {
            if (_line == null)
            {
                txtStatus.Text = "Pilih line terlebih dahulu.";
                return;
            }

            _pickerOpen = true;
            try
            {
                var dlg = new LineNoteWindow(_date, _line, _jobs, _current) { Owner = Window.GetWindow(this) };
                dlg.ShowDialog();
                if (dlg.Saved) _lastRead = DateTime.MinValue;   // re-read now so the per-Jam table shows the new note
            }
            finally
            {
                _pickerOpen = false;
            }
        }

        /// <summary>
        /// Puts every note in one row of the per-Jam table: the hour of its Jam kejadian and its job
        /// (barcode + occurrence = the schedule row). A note for the whole line goes to the job it was made in
        /// (context job, saved with the note). No matching row: the first row of that hour. No row in that hour at all: not shown here
        /// (it is still in the Catatan/Kendala window). One note per line; the Countermeasure column keeps the
        /// same lines (empty for a Catatan) so a countermeasure sits next to its problem.
        /// </summary>
        private void AssignNotes(List<HourSlotRow> rows)
        {
            var notesOf = new Dictionary<HourSlotRow, List<LineNote>>();
            foreach (LineNote note in _notes)
            {
                List<HourSlotRow> inHour = rows.Where(r => r.Hour == note.JamKejadian.Hour).ToList();
                if (inHour.Count == 0) continue;

                // the note's job, or for a whole-line note the job it was made in (older rows without it: running at that time)
                string? jobBarcode = note.Barcode ?? note.ContextBarcode;
                int? jobOccurrence = note.Barcode != null ? note.Occurrence : note.ContextOccurrence;
                KanbanJob? job = jobBarcode != null
                    ? _jobs.FirstOrDefault(j => SameBarcode(j.Barcode, jobBarcode) && j.Occurrence == jobOccurrence)
                    : _jobs.FirstOrDefault(j => j.Mulai.HasValue && j.Mulai.Value <= note.JamKejadian &&
                                                (!j.Selesai.HasValue || note.JamKejadian < j.Selesai.Value));
                string? barcode = jobBarcode ?? job?.Barcode;

                HourSlotRow? target = null;
                if (job != null)
                    target = inHour.FirstOrDefault(r => SameBarcode(r.Barcode, job.Barcode) && (r.Urutan == job.Urutan || r.SourceUrutan == job.Urutan));
                if (target == null && barcode != null)
                    target = inHour.FirstOrDefault(r => SameBarcode(r.Barcode, barcode));
                target ??= inHour[0];

                if (!notesOf.TryGetValue(target, out List<LineNote>? list))
                    notesOf[target] = list = new List<LineNote>();
                list.Add(note);
            }

            foreach (HourSlotRow row in rows)
            {
                if (notesOf.TryGetValue(row, out List<LineNote>? list))
                {
                    row.NoteText = string.Join("\n", list.Select(n => OneLine(n.HourText)));
                    row.CountermeasureText = list.Any(n => n.Countermeasure.Length > 0)
                        ? string.Join("\n", list.Select(n => OneLine(n.Countermeasure)))
                        : "";
                }
                else
                {
                    row.NoteText = "";
                    row.CountermeasureText = "";
                }
            }
        }

        private static bool SameBarcode(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static string OneLine(string text) => text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
    }
}
