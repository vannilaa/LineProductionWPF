using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LineProductionWPF
{
    /// <summary>
    /// "Tambah Catatan/Kendala": the form opened from LineNoteWindow. Saves one row in dbo.line_note (+ line_note_item).
    ///   Catatan: Jam kejadian, Job (optional, "(seluruh line)" = whole line), text.
    ///   Kendala: Jam kejadian, Job (required), Item, Kategori, NG qty, Masalah (required), Penanggulangan (may be empty).
    /// NG qty is filled from the number of items typed until the Checker changes it by hand.
    /// </summary>
    public sealed class LineNoteEditWindow : Window
    {
        private sealed class JobChoice
        {
            public KanbanJob? Job { get; init; }
            public string Text { get; init; } = "";
            public override string ToString() => Text;
        }

        private readonly DateTime _date;
        private readonly string _lineId;
        private readonly string _checker;
        private readonly IList<KanbanJob> _jobs;
        private readonly KanbanJob? _current;

        private readonly RadioButton _rbCatatan = new RadioButton { Content = "Catatan", FontSize = 15, Margin = new Thickness(0, 0, 18, 0), IsChecked = true };
        private readonly RadioButton _rbKendala = new RadioButton { Content = "Kendala", FontSize = 15 };
        private readonly TimeField _jam = new TimeField(DateTime.Now.TimeOfDay) { HorizontalAlignment = HorizontalAlignment.Left };   // scroll wheels, like DailyScheduler
        private readonly ComboBox _cmbJob = new ComboBox { FontSize = 14 };
        private readonly TextBox _txtItems = new TextBox { FontSize = 14, MaxLength = 500 };
        private readonly ComboBox _cmbKategori = new ComboBox { FontSize = 14, Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly TextBox _txtNg = new TextBox { Width = 80, FontSize = 14, MaxLength = 6, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly TextBlock _lblText = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 10, 0) };
        private readonly TextBox _txtText = MultiLine();
        private readonly TextBox _txtCountermeasure = MultiLine();
        private readonly TextBlock _itemInfo = new TextBlock { FontSize = 11, Foreground = Brushes.DimGray };
        private readonly TextBlock _error = new TextBlock { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
        private readonly List<FrameworkElement> _kendalaOnly = new List<FrameworkElement>();
        private bool _ngTypedByHand;
        private bool _settingNg;

        public LineNoteEditWindow(DateTime date, KanbanLine line, IList<KanbanJob> jobs, KanbanJob? current, string checker)
        {
            _date = date;
            _lineId = line.MapCode;
            _checker = checker;
            _jobs = jobs;
            _current = current;

            Title = "Tambah Catatan/Kendala - " + line.Name;
            Width = 620;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            var form = new Grid { Margin = new Thickness(18) };
            form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var kind = new StackPanel { Orientation = Orientation.Horizontal };
            kind.Children.Add(_rbCatatan);
            kind.Children.Add(_rbKendala);
            AddRow(form, "Jenis", kind, false);
            AddRow(form, "Jam kejadian", _jam, false);
            AddRow(form, "Job", _cmbJob, false);

            var items = new StackPanel();
            items.Children.Add(_txtItems);
            items.Children.Add(new TextBlock { Text = "Contoh: 2,3,80,365 (boleh juga 1-10,25). Boleh kosong.", FontSize = 11, Foreground = Brushes.DimGray });
            items.Children.Add(_itemInfo);
            AddRow(form, "Item", items, true);
            AddRow(form, "Kategori", _cmbKategori, true);
            AddRow(form, "NG qty", _txtNg, true);

            form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(_lblText, form.RowDefinitions.Count - 1);
            Grid.SetRow(_txtText, form.RowDefinitions.Count - 1);
            Grid.SetColumn(_txtText, 1);
            _txtText.Margin = new Thickness(0, 4, 0, 4);
            form.Children.Add(_lblText);
            form.Children.Add(_txtText);

            AddRow(form, "Penanggulangan", _txtCountermeasure, true);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            var save = new Button { Content = "Simpan", FontWeight = FontWeights.Bold, Padding = new Thickness(24, 4, 24, 4), Margin = new Thickness(0, 0, 8, 0) };
            var cancel = new Button { Content = "Batal", IsCancel = true, Padding = new Thickness(18, 4, 18, 4) };
            save.Click += (s, e) => Save();
            buttons.Children.Add(save);
            buttons.Children.Add(cancel);

            var root = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
            root.Children.Add(form);
            var bottom = new StackPanel { Margin = new Thickness(18, 0, 18, 0) };
            bottom.Children.Add(new TextBlock { Text = AppSettings.RoleName(jobs.Any(j => j.IsSubAssy)) + ": " + checker, Foreground = Brushes.DimGray });
            bottom.Children.Add(_error);
            bottom.Children.Add(buttons);
            root.Children.Add(bottom);
            Content = root;

            // job list: the whole line first, then every job of today's schedule; the running job is picked
            _cmbJob.Items.Add(new JobChoice { Text = "(seluruh line)" });
            foreach (KanbanJob job in jobs.OrderBy(j => j.Urutan))
                _cmbJob.Items.Add(new JobChoice { Job = job, Text = job.Urutan + ".  " + LineNote.JobName(job) });
            _cmbJob.SelectedIndex = 0;
            if (current != null)
            {
                for (int i = 1; i < _cmbJob.Items.Count; i++)
                    if (_cmbJob.Items[i] is JobChoice c && c.Job != null && c.Job.Urutan == current.Urutan && c.Job.Barcode == current.Barcode)
                        _cmbJob.SelectedIndex = i;
            }

            _cmbKategori.Items.Add("(tidak dipilih)");
            foreach (string k in LineNote.Categories) _cmbKategori.Items.Add(k);
            _cmbKategori.SelectedIndex = 0;

            _rbCatatan.Checked += (s, e) => ApplyKind();
            _rbKendala.Checked += (s, e) => ApplyKind();
            _txtItems.TextChanged += (s, e) => ItemsChanged();
            _txtNg.TextChanged += (s, e) => { if (!_settingNg) _ngTypedByHand = _txtNg.Text.Trim().Length > 0; };
            ApplyKind();
            Loaded += (s, e) => _txtText.Focus();
        }

        private static TextBox MultiLine() => new TextBox
        {
            FontSize = 14,
            MinHeight = 64,
            MaxLength = 2000,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        private void AddRow(Grid form, string label, FrameworkElement input, bool kendalaOnly)
        {
            form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            int row = form.RowDefinitions.Count - 1;
            var text = new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 10, 0) };
            input.Margin = new Thickness(0, 4, 0, 4);
            Grid.SetRow(text, row);
            Grid.SetRow(input, row);
            Grid.SetColumn(input, 1);
            form.Children.Add(text);
            form.Children.Add(input);
            if (kendalaOnly)
            {
                _kendalaOnly.Add(text);
                _kendalaOnly.Add(input);
            }
        }

        private bool IsKendala => _rbKendala.IsChecked == true;

        private void ApplyKind()
        {
            foreach (FrameworkElement e in _kendalaOnly)
                e.Visibility = IsKendala ? Visibility.Visible : Visibility.Collapsed;
            _lblText.Text = IsKendala ? "Masalah *" : "Catatan *";
            _error.Visibility = Visibility.Collapsed;
        }

        // NG qty follows the number of items until it is typed by hand
        private void ItemsChanged()
        {
            if (!ItemNumbers.TryParse(_txtItems.Text, out List<int> numbers, out string error))
            {
                _itemInfo.Text = error;
                _itemInfo.Foreground = Brushes.Firebrick;
                return;
            }
            _itemInfo.Foreground = Brushes.DimGray;
            _itemInfo.Text = numbers.Count == 0 ? "" : numbers.Count + " item";
            if (_ngTypedByHand) return;
            _settingNg = true;
            try { _txtNg.Text = numbers.Count == 0 ? "" : numbers.Count.ToString(CultureInfo.InvariantCulture); }
            finally { _settingNg = false; }
        }

        private KanbanJob? JobRunningAt(DateTime time) =>
            _jobs.FirstOrDefault(j => j.Mulai.HasValue && j.Mulai.Value <= time && (!j.Selesai.HasValue || time < j.Selesai.Value));

        private void ShowError(string message, Control focus)
        {
            _error.Text = message;
            _error.Visibility = Visibility.Visible;
            focus.Focus();
        }

        private void Save()
        {
            TimeSpan jam = _jam.Value;
            KanbanJob? job = (_cmbJob.SelectedItem as JobChoice)?.Job;
            // whole-line note: remember the job it was made in (running at Jam kejadian, else the running job now)
            KanbanJob? context = job == null ? JobRunningAt(_date.Date + jam) ?? _current : null;
            string text = _txtText.Text.Trim();
            var note = new LineNote
            {
                Kind = IsKendala ? LineNote.KindKendala : LineNote.KindCatatan,
                JamKejadian = _date.Date + jam,
                Barcode = job?.Barcode,
                Occurrence = job?.Occurrence,
                PartNumber = job?.PartNumber ?? "",
                Model = job?.Model ?? "",
                PosisiPart = job?.PosisiPart ?? "",
                JobNo = job?.JobNo ?? "",
                ContextBarcode = context?.Barcode,
                ContextOccurrence = context?.Occurrence,
                NoteText = text,
                CheckerName = _checker
            };

            var items = new List<int>();
            if (IsKendala)
            {
                if (job == null)
                {
                    ShowError("Kendala harus memilih Job.", _cmbJob);
                    return;
                }
                if (!ItemNumbers.TryParse(_txtItems.Text, out items, out string itemError))
                {
                    ShowError(itemError, _txtItems);
                    return;
                }
                string ng = _txtNg.Text.Trim();
                if (ng.Length > 0)
                {
                    if (!int.TryParse(ng, NumberStyles.None, CultureInfo.InvariantCulture, out int ngQty))
                    {
                        ShowError("NG qty harus angka.", _txtNg);
                        return;
                    }
                    note.NgQty = ngQty;
                }
                note.ItemText = ItemNumbers.Format(items);
                note.Kategori = _cmbKategori.SelectedIndex > 0 ? _cmbKategori.SelectedItem as string ?? "" : "";
                note.Countermeasure = _txtCountermeasure.Text.Trim();
            }

            if (text.Length == 0)
            {
                ShowError(IsKendala ? "Isi Masalah." : "Isi Catatan.", _txtText);
                return;
            }

            try
            {
                SchedulerDb.InsertNote(_date, _lineId, note, items);
            }
            catch (Exception ex)
            {
                AppLog.Error("InsertNote", ex);
                ShowError("Gagal menyimpan, tidak ada yang tersimpan.\n" + ex.Message, _txtText);
                return;
            }

            // the log kind is the note's own kind (Catatan or Kendala), so a Kendala is not logged as "Catatan"
            ActivityLog.Add(note.Kind, LogText(note, _checker));
            DialogResult = true;
        }

        /// <summary>Log line: "08:17 job: masalah | Item: 4 | Penanggulangan: ... oleh Checker" (item and countermeasure only when filled in).</summary>
        private static string LogText(LineNote note, string checker)
        {
            string text = note.JamText + " " + note.JobText + ": " + note.NoteText;
            if (note.IsKendala)
            {
                if (note.ItemText.Length > 0) text += " | Item: " + note.ItemText;
                if (note.Countermeasure.Length > 0) text += " | Penanggulangan: " + note.Countermeasure;
            }
            return text + " oleh " + checker;
        }
    }
}
