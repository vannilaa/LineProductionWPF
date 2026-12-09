using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace LineProductionWPF
{
    /// <summary>
    /// The full-screen window of the app. It hosts the line panel(s) (<see cref="LinePanel"/>):
    ///  - one panel = the normal single line;
    ///  - Sub Assy container (Container button): 2 / 4 / 6 panels, each its own line and operator. Panel 1 is the line of this PC,
    ///    the other panels start with a picker (Sub Assy lines that have a schedule today and are not on screen yet).
    ///  - Scan: one scan box for all panels. "[map_code];[item code]" is sent to the panel of that line; a plain item code is
    ///    refused here (two lines may run the same item).
    ///  - ESP buttons (one COM port, owned by panel 1): BTN_1 = panel 1, BTN_2 = panel 2, ...
    /// The layout (number of panels, lines of panels 2..n) is saved per PC in AppSettings.
    /// </summary>
    public partial class DashboardProduksiELRWindow : Window
    {
        private sealed class Slot
        {
            public LinePanel Panel = null!;
            public Grid Cell = null!;
            public Border Overlay = null!;      // line picker shown while the panel has no line (panels 2..n)
            public WrapPanel Choices = null!;
        }

        private readonly List<Slot> _slots = new List<Slot>();
        private readonly Grid _layout = new Grid();   // cells of all panels; kept in the tree so panels are never unloaded when the layout changes
        private List<KanbanLine> _allLines = new List<KanbanLine>();

        private bool ContainerOn => _slots.Count > 1;
        private readonly DispatcherTimer _hostClock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private bool _restoring;   // the saved layout is being rebuilt: do not overwrite it halfway

        public DashboardProduksiELRWindow()
        {
            InitializeComponent();

            // panel 1 = the panel of the XAML, moved into a cell (before the window is shown, so it is not loaded twice)
            gridPanels.Children.Remove(mainPanel);
            var cell = new Grid();
            cell.Children.Add(mainPanel);
            _layout.Children.Add(cell);
            gridPanels.Children.Add(_layout);
            _slots.Add(new Slot { Panel = mainPanel, Cell = cell });
            mainPanel.ContainerRequested += MainPanel_ContainerRequested;
            mainPanel.EspButton += MainPanel_EspButton;
            mainPanel.LineChanged += SaveLayout;
            mainPanel.ScanReported += HostScanReported;
            _hostClock.Tick += (s, e) => UpdateHostClock();
            Loaded += async (s, e) => await RestoreLayout();
        }

        // ---------- layout ----------
        /// <summary>Columns and rows of a container of <paramref name="count"/> panels.</summary>
        internal static (int Columns, int Rows) CellsFor(int count) =>
            count <= 2 ? (count, 1) : count <= 4 ? (2, 2) : (3, 2);

        private IEnumerable<int> OfferedCounts()
        {
            // a cell needs about 440 x 300 screen pixels to stay usable
            foreach (int count in new[] { 1, 2, 4, 6 })
            {
                var (columns, rows) = CellsFor(count);
                if (count == 1 || (ActualWidth / columns >= 440 && ActualHeight / rows >= 300)) yield return count;
            }
        }

        private void MainPanel_ContainerRequested()
        {
            mainPanel.PausePicker(true);
            try
            {
                var dialog = new ContainerCountWindow(OfferedCounts(), _slots.Count) { Owner = this };
                if (dialog.ShowDialog() == true && dialog.Chosen > 0) SetCount(dialog.Chosen);
            }
            finally { mainPanel.PausePicker(false); FocusScanBox(); }
        }

        private void SetCount(int count)
        {
            // fewer: the last panels go (their lines are simply no longer shown)
            while (_slots.Count > count)
            {
                Slot last = _slots[^1];
                last.Panel.Shutdown();
                _layout.Children.Remove(last.Cell);
                _slots.RemoveAt(_slots.Count - 1);
            }
            while (_slots.Count < count) AddSlot();

            var (columns, rows) = CellsFor(count);
            _layout.ColumnDefinitions.Clear();
            _layout.RowDefinitions.Clear();
            for (int c = 0; c < columns; c++) _layout.ColumnDefinitions.Add(new ColumnDefinition());
            for (int r = 0; r < rows; r++) _layout.RowDefinitions.Add(new RowDefinition());
            for (int i = 0; i < _slots.Count; i++)
            {
                Grid.SetColumn(_slots[i].Cell, i % columns);
                Grid.SetRow(_slots[i].Cell, i / columns);
                _slots[i].Cell.Margin = count == 1 ? new Thickness(0) : new Thickness(3);
            }

            bool container = count > 1;
            bdHostTop.Visibility = container ? Visibility.Visible : Visibility.Collapsed;
            if (container) { UpdateHostClock(); _hostClock.Start(); }
            else _hostClock.Stop();
            foreach (Slot slot in _slots)
            {
                slot.Panel.SetContainerMode(container);
                slot.Panel.FocusRedirect = container ? FocusScanBox : null;
                slot.Panel.LineSource = container ? SubAssyLinesNotShown : null;
            }
            ActivityLog.Add("Info", container ? "Container: " + count + " line di layar" : "Container ditutup: 1 line");
            SaveLayout();
            _ = RefreshPickers();
            FocusScanBox();
        }

        private void AddSlot()
        {
            var panel = new LinePanel { IsSecondary = true, SerialOverride = mainPanel.EspMonitor };
            var cell = new Grid();
            cell.Children.Add(panel);

            var choices = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
            var overlay = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)),
                Child = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(16),
                    Children =
                    {
                        new TextBlock { Text = "Pilih line (Sub Assy)", FontSize = 26, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 12) },
                        choices
                    }
                }
            };
            cell.Children.Add(overlay);

            var slot = new Slot { Panel = panel, Cell = cell, Overlay = overlay, Choices = choices };
            panel.LineChanged += () => { SaveLayout(); _ = RefreshPickers(); };
            panel.ScanReported += HostScanReported;
            _slots.Add(slot);
            _layout.Children.Add(cell);
        }

        // ---------- line picker ----------
        /// <summary>Sub Assy lines with a schedule today that no panel shows yet (panel pickers: the line of the panel itself stays offered).</summary>
        private async Task<List<KanbanLine>> SubAssyLinesNotShown()
        {
            List<KanbanLine> lines = await Task.Run(() => SchedulerDb.LoadScheduledSubAssyLines(DateTime.Today));
            var shown = _slots.Select(s => s.Panel.LineMapCode).Where(c => c != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return lines.Where(l => !shown.Contains(l.MapCode)).ToList();
        }

        private async Task RefreshPickers()
        {
            try
            {
                List<KanbanLine> free = await SubAssyLinesNotShown();
                foreach (Slot slot in _slots.Where(s => s.Overlay != null))
                {
                    slot.Overlay.Visibility = slot.Panel.LineMapCode == null ? Visibility.Visible : Visibility.Collapsed;
                    slot.Choices.Children.Clear();
                    if (slot.Panel.LineMapCode != null) continue;
                    if (free.Count == 0)
                        slot.Choices.Children.Add(new TextBlock { Text = "Tidak ada line Sub Assy lain yang punya jadwal hari ini.", FontSize = 16, Foreground = Brushes.DimGray });
                    foreach (KanbanLine line in free)
                    {
                        KanbanLine chosen = line;
                        var button = new Button { Content = line.Name, FontSize = 22, Padding = new Thickness(18, 10, 18, 10), Margin = new Thickness(6), Focusable = false };
                        button.Click += (s, e) => { slot.Panel.OpenLine(chosen); };
                        slot.Choices.Children.Add(button);
                    }
                }
            }
            catch (Exception ex) { AppLog.Error("Container: line picker", ex); }
        }

        // ---------- saved layout ----------
        private void SaveLayout()
        {
            if (!IsLoaded || _restoring) return;
            AppSettings st = AppSettings.Current;
            st.ContainerCount = _slots.Count;
            st.ContainerLines = _slots.Skip(1).Select(s => s.Panel.LineMapCode ?? "").ToList();
            AppSettings.Save();
        }

        private async Task RestoreLayout()
        {
            AppSettings st = AppSettings.Current;
            if (st.ContainerCount <= 1) return;
            int count = OfferedCounts().Contains(st.ContainerCount) ? st.ContainerCount : 1;
            if (count <= 1) return;
            List<string> savedLines = st.ContainerLines.ToList();   // read before SetCount saves the (still empty) layout
            _restoring = true;
            SetCount(count);
            try
            {
                _allLines = await Task.Run(() => SchedulerDb.LoadLines());
                for (int i = 1; i < _slots.Count && i - 1 < savedLines.Count; i++)
                {
                    string code = savedLines[i - 1];
                    KanbanLine? line = _allLines.FirstOrDefault(l => string.Equals(l.MapCode, code, StringComparison.OrdinalIgnoreCase));
                    if (line != null && _slots[i].Panel.LineMapCode == null) _slots[i].Panel.OpenLine(line);
                }
            }
            catch (Exception ex) { AppLog.Error("Container: restore layout", ex); }
            finally { _restoring = false; }
            SaveLayout();
            await RefreshPickers();
        }

        // ---------- ESP buttons ----------
        private void MainPanel_EspButton(int button, int? sequence)
        {
            if (button < 1 || button > _slots.Count)
            {
                ActivityLog.Add("Info", "Tombol " + button + " ditekan, tetapi hanya " + _slots.Count + " line di layar");
                return;
            }
            _slots[button - 1].Panel.PressButton(sequence);
        }

        // ---------- one scan box for all panels ----------
        private void FocusScanBox()
        {
            if (ContainerOn) txtHostScan.Focus();
            else mainPanel.FocusScan();
        }

        private void txtHostScan_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            // a dialog, a menu or another text box (Catatan, Pengaturan) may keep the focus
            if (e.NewFocus is TextBox || OwnedWindows.Count > 0 || _slots.Any(s => s.Panel.PickerOpen)) return;
            Dispatcher.BeginInvoke(new Action(FocusScanBox), DispatcherPriority.Background);
        }

        private void txtHostScan_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            string code = txtHostScan.Text.Trim();
            txtHostScan.Clear();
            e.Handled = true;
            if (code.Length > 0) RouteScan(code);
        }

        /// <summary>"[map_code];[item code]" -> the panel of that line. A plain item code is refused: two lines may run the same item.</summary>
        private void RouteScan(string code)
        {
            string? error = null;
            if (!SchedulerDb.TryParseLineScan(code, out string mapCode, out string itemCode))
                error = "Kode tanpa nama line tidak bisa dipakai di layar Container.";
            else
            {
                Slot? slot = _slots.FirstOrDefault(s => string.Equals(s.Panel.LineMapCode, mapCode, StringComparison.OrdinalIgnoreCase));
                if (slot == null) error = "Line " + LineNameOf(mapCode) + " tidak ada di layar.";
                else
                {
                    slot.Panel.ScanFromHost(itemCode);
                    return;
                }
            }
            ActivityLog.Add("Ditolak", code + ": " + error);
            SetHostStatus("PERINGATAN: " + error, true);
            System.Media.SystemSounds.Beep.Play();
        }

        private string LineNameOf(string mapCode)
        {
            try
            {
                if (_allLines.Count == 0) _allLines = SchedulerDb.LoadLines();
                return _allLines.FirstOrDefault(l => string.Equals(l.MapCode, mapCode, StringComparison.OrdinalIgnoreCase))?.Name ?? mapCode;
            }
            catch (Exception ex) { AppLog.Error("Container: line name", ex); return mapCode; }
        }

        private void SetHostStatus(string text, bool warning)
        {
            txtHostStatus.Text = text;
            txtHostStatus.Foreground = warning ? Brushes.Firebrick : Brushes.ForestGreen;
        }

        // ---------- clock, result of the last scan, logs ----------
        private void UpdateHostClock()
        {
            DateTime now = DateTime.Now;
            txtHostDate.Text = now.ToString("dd MMMM yyyy", CultureInfo.InvariantCulture);
            txtHostTime.Text = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        /// <summary>The panel handled or refused a scan / button: "LINE · text" under the scan box, green or red.</summary>
        private void HostScanReported(string line, string message, bool ok) =>
            SetHostStatus((line.Length > 0 ? line + " · " : "") + message, !ok);

        private void btnHostContainer_Click(object sender, RoutedEventArgs e) => MainPanel_ContainerRequested();
        private void btnHostOneLine_Click(object sender, RoutedEventArgs e) => SetCount(1);
        private void btnHostExit_Click(object sender, RoutedEventArgs e) => mainPanel.RequestExit();

        private void btnLogActivity_Click(object sender, RoutedEventArgs e)
        {
            try { new ActivityLogWindow { Owner = this }.ShowDialog(); }
            finally { FocusScanBox(); }
        }

        private void btnLogEsp_Click(object sender, RoutedEventArgs e)
        {
            try { mainPanel.ShowSerialWindow(this); }
            finally { FocusScanBox(); }
        }

        // ---------- window ----------
        private void Window_Activated(object sender, EventArgs e) => FocusScanBox();

        private void Window_Closed(object? sender, EventArgs e)
        {
            foreach (Slot slot in _slots) slot.Panel.Shutdown();
        }
    }
}
