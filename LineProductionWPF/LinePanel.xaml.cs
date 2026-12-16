using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Controls.Primitives;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LineProductionWPF
{
    /// <summary>
    /// Line dashboard. The boards show today's schedule made in DailyScheduler (read from its database):
    /// target (planned), actual (scanned), count (pcs per hour) and selisih, each as "current job / whole day".
    /// </summary>
    public partial class LinePanel : UserControl
    {
        private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(5);   // how often the database is read

        // ---- schedule (from the DailyScheduler database) ----
        private readonly KanbanTracker _tracker = new KanbanTracker();
        private KanbanLine _line;                                     // null = no line picked / no schedule today
        private DateTime _date = DateTime.Today;
        private List<KanbanJob> _jobs = new List<KanbanJob>();
        private KanbanJob _current;                                   // the job on the boards
        private Dictionary<(string Barcode, int Urutan, int Hour), int> _hourlyScans = new Dictionary<(string Barcode, int Urutan, int Hour), int>();
        private List<LineNote> _notes = new List<LineNote>();             // Catatan/Kendala of today (per-Jam table)
        private List<HourSlotRow> _hourRows = new List<HourSlotRow>();   // "Jadwal Produksi (per Jam)" tab
        private Dictionary<string, KanbanJob> _scanProducts = new Dictionary<string, KanbanJob>(StringComparer.OrdinalIgnoreCase);   // names of scanned parts
        private bool _jobsRead;                                       // the jobs of _line/_date were read at least once (empty = really no schedule)
        private DateTime _lastRead = DateTime.MinValue;
        private bool _reading;
        private int? _lastScheduleRevisionVersion;
        private DateTime _scheduleNoticeUntil = DateTime.MinValue;
        private string _scheduleNoticeText = "";

        // ---- scan panel (box / pallet of the current job) ----
        private readonly ObservableCollection<string> _scans = new ObservableCollection<string>();

        // ---- Terima Box / Pallet tab ----
        private readonly ObservableCollection<ScannedBoxRow> _terimaBoxRows = new ObservableCollection<ScannedBoxRow>();
        // Why a label did not print in this session (kept across grid reloads). Whether a box was printed at all comes
        // from the database (box.print_count); this only adds the reason, e.g. "Printer tidak siap".
        private readonly Dictionary<string, string> _labelStatus = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _allScanned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // quick duplicate check (the database is the real one)
        private readonly List<string> _scanHistory = new List<string>();
        private int _scanHistoryPosition;
        private string _scanHistoryDraft = "";
        private bool _pickerOpen;
        private static bool _openedLogged;   // "Aplikasi dibuka" once, not once per panel
        private bool _containerMode;       // this panel is one of several (the host has the scan box, the clock and the log buttons)
        private bool _started;               // Panel_Loaded ran (a panel can be loaded again when it is moved)
        private double _minScale = 0.7;
        private bool _askCheckerPending;   // ask the Checker / Operator once the line's first read is done

        // Scans are saved one at a time, in the order they were scanned, each for the job that was active when scanned.
        private sealed record PendingScan(KanbanLine Line, KanbanJob Job, DateTime Date, string Code);
        private readonly Queue<PendingScan> _scanQueue = new Queue<PendingScan>();
        private bool _scanBusy;
        private int _scanVersion;          // +1 per saved scan: tells whether a database read is older than a scan
        private bool _syncBoxProgress;     // next Render() takes the box progress from the (fresh) database read
        private readonly DispatcherTimer _popupTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        private readonly DispatcherTimer _clockTimer = new DispatcherTimer();
        // After a box completes the scan list stays visible for a moment (so the last scan is not gone at once), then clears.
        private readonly DispatcherTimer _clearListTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        private int _scansInBox, _boxCount;
        private string _boxName = "";      // name of the box being filled (or the one that was just completed), e.g. B261119.13.9CE.001
        private bool _boxFull;             // true right after a scan completed the box (shown as "penuh")

        public LinePanel()
        {
            InitializeComponent();
            // The Visual Studio designer runs this constructor too (the window's XAML contains this panel): without
            // this it reads the database and pops up the Checker window after a build or pull, with the app closed.
            if (DesignerProperties.GetIsInDesignMode(this)) return;
            InitActivityLog();
            if (!_openedLogged) { _openedLogged = true; ActivityLog.Add("Info", "Aplikasi dibuka"); }
            serialMonitor.ButtonPressed += (button, sequence) => EspButton?.Invoke(button, sequence);
            webHost.LayoutUpdated += (s, e) => UpdateWebBounds();
            webHost.IsVisibleChanged += (s, e) => UpdateWebBounds();
            lstScans.ItemsSource = _scans;
            dgvTerimaBox.ItemsSource = _terimaBoxRows;

            _popupTimer.Tick += (s, e) => CloseScanPopup();

            _clearListTimer.Tick += (s, e) =>
            {
                _clearListTimer.Stop();
                _scans.Clear();
            };

            _flashTimer.Tick += (s, e) => { _flashTimer.Stop(); bdFlash.Visibility = Visibility.Collapsed; };

            _clockTimer.Interval = TimeSpan.FromSeconds(1);
            _clockTimer.Tick += (s, e) => Tick();
            _clockTimer.Start();

            UpdateClock();
            Render();

            Loaded += (s, e) =>
            {
                if (!IsSecondary) serialMonitor.ApplySettings(AppSettings.Current, connectNow: AppSettings.Current.EspAutoConnect);   // one ESP port: only the main panel owns it
                UpdateCheckerText();
                AutoPickLabelPrinter();
            };
        }

        // ---------- Pengaturan (gear): Checker, printer, ESP COM ----------
        private void btnSettings_Click(object sender, RoutedEventArgs e) => OpenSettings();

        private void OpenSettings()
        {
            _pickerOpen = true;
            try
            {
                var dlg = new SettingsWindow(SerialOverride ?? serialMonitor, _line, _subAssyView) { Owner = Window.GetWindow(this) };
                dlg.ShowDialog();
            }
            finally
            {
                _pickerOpen = false;
                UpdateCheckerText();
                FocusScan();
            }
        }

        /// <summary>Asks the Checker of the current line (app opened, line changed, new day). "Nanti" leaves it empty (red).</summary>
        private void AskChecker()
        {
            if (_line == null) return;
            var line = _line;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!ReferenceEquals(line, _line) || !IsLoaded) return;   // the line changed again meanwhile
                _pickerOpen = true;
                try { new CheckerWindow(line, _subAssyView) { Owner = Window.GetWindow(this) }.ShowDialog(); }
                finally
                {
                    _pickerOpen = false;
                    UpdateCheckerText();
                    FocusScan();
                }
            }), DispatcherPriority.ApplicationIdle);
        }

        /// <summary>"Checker: name" next to the gear; red when no Checker was entered today for this line.</summary>
        private void UpdateCheckerText()
        {
            string checker = _line != null ? AppSettings.Current.CheckerFor(_line.MapCode) : "";
            txtChecker.Text = "Checker: " + (checker.Length > 0 ? checker : "BELUM DIISI");
            txtOperator.Text = "Operator: " + (checker.Length > 0 ? checker : "belum diisi");   // Sub Assy header
            txtOperator.ToolTip = txtOperator.Text;
            // empty is amber there, not red: with several panels, red is kept for real problems
            txtOperator.Foreground = new SolidColorBrush(checker.Length > 0 ? Color.FromRgb(0x37, 0x41, 0x51) : Color.FromRgb(0xB4, 0x53, 0x09));
            txtChecker.Foreground = checker.Length > 0
                ? new SolidColorBrush(Color.FromRgb(0x37, 0x41, 0x51))
                : new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
        }

        // ---------- data in ----------
        /// <summary>
        /// App start: opens the line this PC used last (AppSettings.LastLineCode), even when it has no job today
        /// (then it shows TIDAK ADA JADWAL and keeps checking, so the jobs appear as soon as DailyScheduler saves them).
        /// It never jumps to another line by itself, so scans can't go to the wrong line.
        /// First start (no saved line, or the line was deleted): the line picker opens.
        /// </summary>
        private async Task OpenStartLine()
        {
            try
            {
                string savedCode = AppSettings.Current.LastLineCode;
                if (!string.IsNullOrEmpty(savedCode))
                {
                    var all = await Task.Run(() => SchedulerDb.LoadLines());
                    KanbanLine? saved = all.FirstOrDefault(l => l.MapCode == savedCode);
                    if (saved != null) { SelectLine(saved); return; }
                }

                var lines = await Task.Run(() => SchedulerDb.LoadScheduledLines(_date));
                if (lines.Count == 0) { ShowNoSchedule(); return; }
                txtStatus.Text = "Pilih line untuk PC ini.";
                ShowLinePicker(lines);
            }
            catch (Exception ex)
            {
                txtStatus.Text = "Gagal membaca database: " + ex.Message;
            }
        }

        private void ShowNoSchedule()
        {
            _line = null;
            NomorLine.Text = "TIDAK ADA JADWAL";
            txtStatus.Text = "Belum ada jadwal untuk tanggal " + _date.ToString("dd MMM yyyy", CultureInfo.InvariantCulture) + ".";
        }

        private void SelectLine(KanbanLine line)
        {
            // Log Activity: one log per PC (what happened at this station, in order); a line change is a line in it
            string? previousLine = _line?.Name;
            if (previousLine == null) ActivityLog.Add("Line", "Line dibuka: " + line.Name);
            else if (previousLine != line.Name) ActivityLog.Add("Line", "Line diganti: " + previousLine + " -> " + line.Name);
            string checkerNow = AppSettings.Current.CheckerFor(line.MapCode);
            string role = AppSettings.RoleName(_subAssyView);
            ActivityLog.Add(role, role + ": " + (checkerNow.Length > 0 ? checkerNow : "(belum diisi)") + " (" + line.Name + ")");
            _line = line;
            _current = null;   // the new line's running job is logged as "Job aktif", not as a change from the old line's job
            _date = DateTime.Today;
            _jobsRead = false;
            NomorLine.Text = line.Name;
            if (!IsSecondary && AppSettings.Current.LastLineCode != line.MapCode)
            {
                AppSettings.Current.LastLineCode = line.MapCode;   // the same line opens next time
                AppSettings.Save();
            }
            if (ReferenceEquals(tabMain.SelectedItem, tabWeb)) _ = ShowWebAsync();   // web tab is open: show the new line
            _jobs = new List<KanbanJob>();
            _hourlyScans = new Dictionary<(string Barcode, int Urutan, int Hour), int>();
            _notes = new List<LineNote>();
            _terimaBoxRows.Clear();
            _labelStatus.Clear();
            _lastScheduleRevisionVersion = null;
            _scheduleNoticeUntil = DateTime.MinValue;
            _scheduleNoticeText = "";
            _tracker.Open(_date, line.MapCode);
            UpdatePauseButton();
            ResetScanPanel();
            _lastRead = DateTime.MinValue;   // read right away
            LineChanged?.Invoke();
            UpdateCheckerText();
            _askCheckerPending = true;   // asked after the first read: it tells whether this is a Sub Assy line
            Tick();
        }

        // every second: clock, count, and (every few seconds) a fresh read of the scan numbers
        private async void Tick()
        {
            UpdateClock();

            if (_line != null && _date != DateTime.Today)   // midnight: a new day, a new schedule
                ResetForNewDay();

            UpdateScheduleNoticeCountdown();

            if (_line != null && !_reading && DateTime.Now - _lastRead >= RefreshEvery)
            {
                _reading = true;
                _lastRead = DateTime.Now;
                var line = _line;
                var date = _date;
                int versionBefore = _scanVersion;
                try
                {
                    var snap = await DashboardSnapshot.LoadAsync(date, line.MapCode);
                    var jobs = snap.Jobs;
                    var revisionReadError = snap.RevisionReadError;

                    if (ReferenceEquals(line, _line) && date == _date)
                    {
                        _jobs = jobs;
                        UpdateTutupBoxButton();
                        if (snap.HourlyScans != null) _hourlyScans = snap.HourlyScans;
                        if (snap.ScanProducts != null) _scanProducts = snap.ScanProducts;
                        if (snap.Notes != null) _notes = snap.Notes;
                        _jobsRead = true;
                        if (snap.CompletedBoxes != null)
                            SyncTerimaBoxRows(snap.CompletedBoxes);
                        // Take box progress from this read only if no scan was saved or is waiting meanwhile,
                        // otherwise the read is older than the panel.
                        _syncBoxProgress = versionBefore == _scanVersion && !_scanBusy && _scanQueue.Count == 0;
                        bool newRevision = revisionReadError == null && UpdateScheduleRevisionNotice(snap.Revision);
                        if (!newRevision && DateTime.Now >= _scheduleNoticeUntil)
                        {
                            txtStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80));
                            txtStatus.FontWeight = FontWeights.Normal;
                            txtStatus.Text = revisionReadError != null
                                ? "Gagal memeriksa revisi jadwal: " + revisionReadError
                                : jobs.Count == 0
                                    ? "Belum ada jadwal untuk " + line.Name + " tanggal " + date.ToString("dd MMM yyyy", CultureInfo.InvariantCulture) + "."
                                    : "Data diperbarui " + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Error("Refresh database", ex);
                    txtStatus.Text = "Gagal membaca database (angka terakhir tetap ditampilkan): " + ex.Message;
                }
                finally
                {
                    _reading = false;
                }
            }

            Render();

            // the first read of this line / day is done (or failed): _lastRead is reset until that read has started
            if (_askCheckerPending && !_reading && _lastRead != DateTime.MinValue)
            {
                _askCheckerPending = false;
                AskChecker();
            }
        }

        /// <summary>Midnight: a new day, a new schedule. Clears everything that belonged to yesterday.</summary>
        private void ResetForNewDay()
        {
            ActivityLog.Add("Info", "Hari baru: jadwal tanggal " + DateTime.Today.ToString("dd MMM yyyy", CultureInfo.InvariantCulture) + " dimuat");
            _date = DateTime.Today;
            _jobsRead = false;
            UpdateCheckerText();   // yesterday's Checker is no longer valid
            _askCheckerPending = true;
            _jobs = new List<KanbanJob>();
            _hourlyScans = new Dictionary<(string Barcode, int Urutan, int Hour), int>();
            _notes = new List<LineNote>();
            _terimaBoxRows.Clear();
            _labelStatus.Clear();
            _lastScheduleRevisionVersion = null;
            _scheduleNoticeUntil = DateTime.MinValue;
            _scheduleNoticeText = "";
            _tracker.Open(_date, _line.MapCode);
            UpdatePauseButton();
            _lastRead = DateTime.MinValue;
        }

        private bool UpdateScheduleRevisionNotice(SchedulerDb.ScheduleRevision? revision)
        {
            if (revision == null)
            {
                _lastScheduleRevisionVersion = null;
                return false;
            }

            bool isNewRevision = _lastScheduleRevisionVersion.HasValue &&
                                 revision.VersionNo > _lastScheduleRevisionVersion.Value;
            _lastScheduleRevisionVersion = revision.VersionNo;
            if (!isNewRevision) return false;

            string editedAt = revision.EditedAt.HasValue
                ? " " + revision.EditedAt.Value.ToString("HH:mm", CultureInfo.InvariantCulture)
                : "";
            string editor = string.IsNullOrWhiteSpace(revision.Editor) ? "" : " oleh " + revision.Editor;
            if (!string.IsNullOrWhiteSpace(revision.Machine))
                editor += string.IsNullOrWhiteSpace(revision.Editor) ? " oleh " + revision.Machine : " @ " + revision.Machine;
            string reason = string.IsNullOrWhiteSpace(revision.Reason) ? "" : ": " + revision.Reason;
            string changes = revision.Changes.Count == 0
                ? "(tidak ada perbedaan)"
                : string.Join(Environment.NewLine, revision.Changes);
            _scheduleNoticeText = "JADWAL DIREVISI (v" + revision.VersionNo + ")" + editedAt + editor + reason +
                                  Environment.NewLine + "Perubahan jadwal:" + Environment.NewLine + changes;
            _scheduleNoticeUntil = DateTime.Now.AddMinutes(1);
            UpdateScheduleNoticeCountdown();
            ActivityLog.Add("Revisi", _scheduleNoticeText);
            ScanSounds.PlayScheduleRevision();
            return true;
        }

        private void UpdateScheduleNoticeCountdown()
        {
            if (_scheduleNoticeText.Length == 0) return;

            TimeSpan remaining = _scheduleNoticeUntil - DateTime.Now;
            if (remaining <= TimeSpan.Zero)
            {
                _scheduleNoticeText = "";
                txtStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80));
                txtStatus.FontWeight = FontWeights.Normal;
                txtStatus.Text = _jobs.Count == 0
                    ? "Belum ada jadwal untuk tanggal " + _date.ToString("dd MMM yyyy", CultureInfo.InvariantCulture) + "."
                    : "Data diperbarui " + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                return;
            }

            int seconds = (int)Math.Ceiling(remaining.TotalSeconds);
            txtStatus.Text = _scheduleNoticeText + Environment.NewLine + "(hilang dalam " +
                             (seconds / 60).ToString("00", CultureInfo.InvariantCulture) + ":" +
                             (seconds % 60).ToString("00", CultureInfo.InvariantCulture) + ")";
            txtStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
            txtStatus.FontWeight = FontWeights.Bold;
        }

        // "Jeda Counter" pauses the expected count (target_per_jam x time); the same button then reads "Lanjut Counter".
        private void btnPause_Click(object sender, RoutedEventArgs e)
        {
            if (_line == null) return;

            if (_tracker.IsPaused) _tracker.Resume(DateTime.Now);
            else _tracker.Pause(DateTime.Now);
            ActivityLog.Add("Info", (_tracker.IsPaused ? "Counter dijeda" : "Counter dilanjutkan") + By());

            UpdatePauseButton();
            Render();
            FocusScan();   // keep the scanner ready
        }

        private void UpdatePauseButton()
        {
            if (_tracker.IsPaused)
            {
                btnPause.Content = "Lanjut Counter";
                btnPause.Background = new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A));   // green: press to continue
                txtStatus.Text = "Counter dijeda.";
            }
            else
            {
                btnPause.Content = "Jeda Counter";
                btnPause.ClearValue(Button.BackgroundProperty);                               // back to the red style
            }
        }

        // Customer name + logo of the current job. Render() runs every second, so only reload the logo file when the customer changes.
        private string? _customerShown;

        // Median qty_per_box of the product master (DailyScheduler sql/006, 614 products with a box size): being this many
        // items behind turns the Selisih card fully red. Median rather than average: a few 480-pcs boxes pull the average to ~28.
        private const int SelisihRedAtItems = 12;

        // ---------- keep the cursor in the scan box ----------
        // ---------- auto-fit to any screen ----------
        // The layout is designed for 1366 x 768. The whole UI is scaled by min(width/1366, height/768) (never below MinScale),
        // and rootGrid is given the window size divided by that scale, so the * rows/columns absorb the spare space
        // on the other axis instead of leaving black bars.
        private double _designWidth = 1366, _designHeight = 768;   // the layout is designed for 1366 x 768; a container panel is laid out smaller so its text stays bigger

        private async void Panel_Loaded(object sender, RoutedEventArgs e)
        {
            if (DesignerProperties.GetIsInDesignMode(this)) return;
            ApplyFit(new Size(fitHost.ActualWidth, fitHost.ActualHeight));
            if (_started) return;
            _started = true;
            if (IsSecondary)
            {
                // a container panel has no web view and no COM port: those belong to the main panel
                tabMain.Items.Remove(tabWeb);
                tabMain.Items.Remove(tabSerial);
                return;   // its line is picked in the container
            }
            FocusScan();
            await OpenStartLine();
        }

        // ---------- container (several Sub Assy lines on one screen, see DashboardProduksiELRWindow) ----------
        /// <summary>A panel besides the first: no web view, no COM port, no own start line, no KELUAR.</summary>
        public bool IsSecondary { get; set; }
        /// <summary>Set by the host in container mode: the one shared scan box takes the focus, not this panel's.</summary>
        public Action? FocusRedirect { get; set; }
        /// <summary>Set by the host: where the line picker gets its lines (container: Sub Assy lines not on screen yet). Null = every line with a schedule.</summary>
        public Func<Task<List<KanbanLine>>>? LineSource { get; set; }
        /// <summary>The ESP of the main panel, used by Pengaturan of another panel (one COM port for all).</summary>
        public SerialMonitorView? SerialOverride { get; set; }
        public SerialMonitorView EspMonitor => serialMonitor;
        public event Action<int, int?>? EspButton;
        public event Action? ContainerRequested;
        /// <summary>A scan (or ESP button) was handled or refused: line name, short text, ok. The container shows it under the scan box.</summary>
        public event Action<string, string, bool>? ScanReported;
        public event Action? LineChanged;

        public string? LineMapCode => _line?.MapCode;
        public string LineName => _line?.Name ?? "";
        public bool PickerOpen => _pickerOpen;
        /// <summary>The host shows its own dialog: the scan box must not grab the focus meanwhile.</summary>
        public void PausePicker(bool open) => _pickerOpen = open;
        public void OpenLine(KanbanLine line) => SelectLine(line);
        /// <summary>A scan routed here by the container: the item code of this panel's line (the line part is already checked).</summary>
        public void ScanFromHost(string itemCode) => ProcessScan(itemCode);

        /// <summary>Container on: this panel's own scan box is hidden (the host has one for all) and the panel may scale smaller.</summary>
        public void SetContainerMode(bool on)
        {
            _containerMode = on;
            _minScale = on ? 0.25 : 0.7;
            _designWidth = on ? 960 : 1366;     // smaller design size = bigger scale = bigger text in the cell
            _designHeight = on ? 540 : 768;
            Visibility box = on ? Visibility.Collapsed : Visibility.Visible;
            txtScan.Visibility = box;
            txtScanTitle.Visibility = box;
            pnlClock.Visibility = box;          // the container shows one date / time on top
            // the logs are the same for every panel: the container has buttons for them under the scan box
            tabActivity.Visibility = box;
            tabSerial.Visibility = box;
            if (on && tabMain.SelectedItem is TabItem { Visibility: not Visibility.Visible }) tabMain.SelectedIndex = 0;
            pnlExit.Visibility = box;           // Container / KELUAR are in the host header
            ApplyFit(new Size(fitHost.ActualWidth, fitHost.ActualHeight));
        }

        // ---------- flash + report (container) ----------
        private readonly DispatcherTimer _flashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };

        /// <summary>A green (ok) or red frame around this panel for a moment, and the text for the host's line under the scan box.</summary>
        private void ReportScan(bool ok, string message)
        {
            if (_containerMode)
            {
                bdFlash.BorderBrush = ok ? Brushes.LimeGreen : Brushes.Red;
                bdFlash.Visibility = Visibility.Visible;
                _flashTimer.Stop();
                _flashTimer.Start();
            }
            ScanReported?.Invoke(_line?.Name ?? "", message, ok);
        }

        /// <summary>The Log ESP window of the container: the serial monitor moves into it and back into its tab afterwards.</summary>
        public void ShowSerialWindow(Window owner)
        {
            tabSerial.Content = null;
            var window = new Window
            {
                Title = "Log ESP",
                Owner = owner,
                Width = 980,
                Height = 640,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new Border { Padding = new Thickness(10), Child = serialMonitor }
            };
            try { window.ShowDialog(); }
            finally
            {
                ((Border)window.Content).Child = null;
                window.Content = null;
                tabSerial.Content = serialMonitor;
            }
        }

        /// <summary>The host window calls this when it is activated: the scan box gets the focus back.</summary>
        public void FocusScan()
        {
            if (FocusRedirect != null) FocusRedirect();
            else txtScan.Focus();
        }

        // ---------- buttons and closing ----------
        private void btnKeluar_Click(object sender, RoutedEventArgs e)
        {
            Application.Current.Shutdown();
        }

        // The host window closed (or the panel was removed): stop timers, release the web view and the COM port.
        public void Shutdown()
        {
            _clockTimer.Stop();
            CloseScanPopup();
            _webRetry.Stop();
            try { _web?.Dispose(); } catch { }
            if (!IsSecondary) serialMonitor.Shutdown();
        }

        // ---------- ganti nomor line: only lines that have a schedule today ----------
        private async void bdNomorLine_Click(object sender, MouseButtonEventArgs e)
        {
            List<KanbanLine> lines;
            try
            {
                lines = LineSource != null ? await LineSource() : await Task.Run(() => SchedulerDb.LoadScheduledLines(DateTime.Today));   // fresh: a schedule may have been made just now
            }
            catch (Exception ex)
            {
                txtStatus.Text = "Gagal membaca database: " + ex.Message;
                return;
            }

            if (lines.Count == 0)
            {
                // Keep the line that is open (it may get a schedule later); only show that there is nothing to switch to.
                if (_line == null) ShowNoSchedule();
                else txtStatus.Text = "Tidak ada line yang punya jadwal hari ini.";
                return;
            }

            ShowLinePicker(lines);
        }

        /// <summary>Menu under the line name with the lines that have a schedule today.</summary>
        private void ShowLinePicker(List<KanbanLine> lines)
        {
            var menu = new ContextMenu
            {
                PlacementTarget = bdNomorLine,
                Placement = PlacementMode.Bottom,
                LayoutTransform = new ScaleTransform(scale.ScaleX, scale.ScaleY)   // popups live in their own window and do not inherit the UI scale
            };

            foreach (KanbanLine line in lines)
            {
                var item = new MenuItem
                {
                    Header = line.Name,
                    FontSize = 24,
                    Padding = new Thickness(12, 8, 12, 8),
                    IsChecked = _line != null && line.MapCode == _line.MapCode
                };
                var chosen = line;
                item.Click += (s, args) => { if (_line == null || chosen.MapCode != _line.MapCode) SelectLine(chosen); };
                menu.Items.Add(item);
            }

            _pickerOpen = true;
            menu.Closed += (s, args) => { _pickerOpen = false; FocusScan(); };
            menu.IsOpen = true;
        }
    }
}
