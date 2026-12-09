using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace LineProductionWPF
{
    /// <summary>
    /// "Catatan/Kendala" (header button): read-only list of today's notes of the line, with a filter.
    /// "Tambah" opens LineNoteEditWindow (like the gear opens a settings window). Add-only: nothing can be changed here.
    /// </summary>
    public sealed class LineNoteWindow : Window
    {
        private static readonly Brush KendalaBack = new SolidColorBrush(Color.FromRgb(0xFE, 0xE2, 0xE2));

        private readonly DateTime _date;
        private readonly KanbanLine _line;
        private readonly IList<KanbanJob> _jobs;
        private readonly KanbanJob? _current;
        private readonly DataGrid _grid;
        private readonly ComboBox _filter = new ComboBox { Width = 130, FontSize = 14, Margin = new Thickness(6, 0, 0, 0) };
        private readonly TextBlock _status = new TextBlock { Foreground = Brushes.DimGray, VerticalAlignment = VerticalAlignment.Center };
        private List<LineNote> _notes = new List<LineNote>();

        /// <summary>True when something was saved, so the dashboard re-reads the per-Jam table.</summary>
        public bool Saved { get; private set; }

        public LineNoteWindow(DateTime date, KanbanLine line, IList<KanbanJob> jobs, KanbanJob? current)
        {
            _date = date;
            _line = line;
            _jobs = jobs;
            _current = current;

            Title = "Catatan/Kendala - " + line.Name + " - " + date.ToString("dddd, dd MMMM yyyy", new CultureInfo("id-ID"));
            Width = 1150;
            Height = 600;
            MinWidth = 800;
            MinHeight = 350;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            var root = new DockPanel { Margin = new Thickness(14) };

            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var add = new Button { Content = "+ Tambah", FontWeight = FontWeights.Bold, FontSize = 14, Padding = new Thickness(18, 4, 18, 4) };
            add.Click += (s, e) => AddNote();
            DockPanel.SetDock(add, Dock.Right);
            top.Children.Add(add);
            var left = new StackPanel { Orientation = Orientation.Horizontal };
            left.Children.Add(new TextBlock { Text = "Tampilkan:", FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
            left.Children.Add(_filter);
            _status.Margin = new Thickness(14, 0, 0, 0);
            left.Children.Add(_status);
            top.Children.Add(left);
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

            var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var close = new Button { Content = "Tutup", IsCancel = true, Padding = new Thickness(18, 4, 18, 4) };
            close.Click += (s, e) => Close();
            DockPanel.SetDock(close, Dock.Right);
            bottom.Children.Add(close);
            bottom.Children.Add(new TextBlock
            {
                Text = "Hanya bisa ditambah (belum bisa diubah / dihapus).",
                FontSize = 11,
                Foreground = Brushes.DimGray,
                VerticalAlignment = VerticalAlignment.Center
            });
            DockPanel.SetDock(bottom, Dock.Bottom);
            root.Children.Add(bottom);

            _grid = new DataGrid
            {
                AutoGenerateColumns = false,
                IsReadOnly = true,
                CanUserAddRows = false,
                CanUserDeleteRows = false,
                SelectionMode = DataGridSelectionMode.Single,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                FontSize = 14
            };
            _grid.Columns.Add(new DataGridTextColumn { Header = "Jam", Binding = new Binding(nameof(LineNote.JamText)), Width = 55 });
            _grid.Columns.Add(new DataGridTextColumn { Header = "Jenis", Binding = new Binding(nameof(LineNote.Kind)), Width = 75 });
            _grid.Columns.Add(WrapColumn("Job", nameof(LineNote.JobText), 1.3));
            _grid.Columns.Add(new DataGridTextColumn { Header = "Kategori", Binding = new Binding(nameof(LineNote.Kategori)), Width = 90 });
            _grid.Columns.Add(WrapColumn("Item", nameof(LineNote.ItemText), 0.6));
            _grid.Columns.Add(new DataGridTextColumn { Header = "NG", Binding = new Binding(nameof(LineNote.NgText)), Width = 45 });
            _grid.Columns.Add(WrapColumn("Catatan / Masalah", nameof(LineNote.NoteText), 1.6));
            _grid.Columns.Add(WrapColumn("Penanggulangan", nameof(LineNote.Countermeasure), 1.4));
            _grid.Columns.Add(new DataGridTextColumn { Header = "Oleh", Binding = new Binding(nameof(LineNote.CheckerName)), Width = 90 });

            var rowStyle = new Style(typeof(DataGridRow));
            var kendala = new DataTrigger { Binding = new Binding(nameof(LineNote.IsKendala)), Value = true };
            kendala.Setters.Add(new Setter(Control.BackgroundProperty, KendalaBack));
            rowStyle.Triggers.Add(kendala);
            _grid.RowStyle = rowStyle;
            root.Children.Add(_grid);
            Content = root;

            _filter.Items.Add("Semua");
            _filter.Items.Add(LineNote.KindCatatan);
            _filter.Items.Add(LineNote.KindKendala);
            _filter.SelectedIndex = 0;
            _filter.SelectionChanged += (s, e) => ApplyFilter();

            Loaded += (s, e) => Reload();
        }

        private static DataGridTextColumn WrapColumn(string header, string path, double star)
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
            return new DataGridTextColumn
            {
                Header = header,
                Binding = new Binding(path),
                Width = new DataGridLength(star, DataGridLengthUnitType.Star),
                ElementStyle = style
            };
        }

        private void Reload()
        {
            try
            {
                _notes = SchedulerDb.LoadNotes(_date, _line.MapCode);
                ApplyFilter();
            }
            catch (Exception ex)
            {
                AppLog.Error("LoadNotes", ex);
                _status.Foreground = Brushes.Firebrick;
                _status.Text = "Gagal memuat: " + ex.Message;
            }
        }

        private void ApplyFilter()
        {
            string kind = _filter.SelectedItem as string ?? "Semua";
            List<LineNote> shown = kind == "Semua" ? _notes : _notes.Where(n => n.Kind == kind).ToList();
            _grid.ItemsSource = shown;
            _status.Foreground = Brushes.DimGray;
            _status.Text = _notes.Count == 0
                ? "Belum ada catatan hari ini."
                : _notes.Count(n => !n.IsKendala) + " catatan, " + _notes.Count(n => n.IsKendala) + " kendala";
        }

        private void AddNote()
        {
            string checker = AppSettings.Current.CheckerFor(_line.MapCode);
            if (checker.Length == 0)
            {
                MessageBox.Show(this, "Isi nama " + AppSettings.RoleName(_jobs.Any(j => j.IsSubAssy)) + " dulu (tombol Pengaturan).", "Catatan/Kendala", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var dlg = new LineNoteEditWindow(_date, _line, _jobs, _current, checker) { Owner = this };
            if (dlg.ShowDialog() != true) return;
            Saved = true;
            Reload();
        }
    }
}
