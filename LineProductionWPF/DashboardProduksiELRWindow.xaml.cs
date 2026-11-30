using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
    public partial class DashboardProduksiELRWindow : Window
    {
        private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(5);   // how often the database is read

        // ---- schedule (from the DailyScheduler database) ----
        private readonly KanbanTracker _tracker = new KanbanTracker();
        private KanbanLine _line;                                     // null = no line picked / no schedule today
        private DateTime _date = DateTime.Today;
        private List<KanbanJob> _jobs = new List<KanbanJob>();
        private KanbanJob _current;                                   // the job on the boards
        private Dictionary<(string Barcode, int Urutan, int Hour), int> _hourlyScans = new Dictionary<(string Barcode, int Urutan, int Hour), int>();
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

        // Scans are saved one at a time, in the order they were scanned, each for the job that was active when scanned.
        private sealed record PendingScan(KanbanLine Line, KanbanJob Job, DateTime Date, string Code);
        private readonly Queue<PendingScan> _scanQueue = new Queue<PendingScan>();
        private bool _scanBusy;
        private int _scanVersion;          // +1 per saved scan: tells whether a database read is older than a scan
        private bool _syncBoxProgress;     // next Render() takes the box progress from the (fresh) database read
        private readonly DispatcherTimer _popupTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        private readonly DispatcherTimer _clockTimer = new DispatcherTimer();
        // After a box completes the scan list stays visible for a moment (so the last scan is not gone at once), then clears.
        private readonly DispatcherTimer _clearListTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        private int _scansInBox, _boxCount;
        private string _boxName = "";      // name of the box being filled (or the one that was just completed), e.g. B261119.13.9CE.001
        private bool _boxFull;             // true right after a scan completed the box (shown as "penuh")

        public DashboardProduksiELRWindow()
        {
            InitializeComponent();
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

            _clockTimer.Interval = TimeSpan.FromSeconds(1);
            _clockTimer.Tick += (s, e) => Tick();
            _clockTimer.Start();

            UpdateClock();
            Render();

            Loaded += (s, e) =>
            {
                serialMonitor.ApplySettings(AppSettings.Current, connectNow: AppSettings.Current.EspAutoConnect);
                UpdateCheckerText();
                AutoPickLabelPrinter();
            };
        }

        /// <summary>
        /// No label printer chosen yet (first start on this PC): if exactly one printer has 90 × 60 mm paper, use and save it,
        /// so the label printer never has to be the Windows default. With none or several, it stays as it is (Pengaturan).
        /// </summary>
        private void AutoPickLabelPrinter()
        {
            if (!string.IsNullOrEmpty(AppSettings.Current.PrinterName)) return;
            var found = BoxLabelPrinter.FindLabelPrinters();
            if (found.Count != 1) return;
            AppSettings.Current.PrinterName = found[0];
            AppSettings.Save();
            txtStatus.Text = "Printer label box otomatis dipilih: " + found[0] + " (ubah di Pengaturan).";
        }

        // ---------- Pengaturan (gear): Checker, printer, ESP COM ----------
        private void btnSettings_Click(object sender, RoutedEventArgs e) => OpenSettings();

        private void OpenSettings()
        {
            _pickerOpen = true;
            try
            {
                var dlg = new SettingsWindow(serialMonitor, _line) { Owner = this };
                dlg.ShowDialog();
            }
            finally
            {
                _pickerOpen = false;
                UpdateCheckerText();
                txtScan.Focus();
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
                try { new CheckerWindow(line) { Owner = this }.ShowDialog(); }
                finally
                {
                    _pickerOpen = false;
                    UpdateCheckerText();
                    txtScan.Focus();
                }
            }), DispatcherPriority.ApplicationIdle);
        }

        /// <summary>"Checker: name" next to the gear; red when no Checker was entered today for this line.</summary>
        private void UpdateCheckerText()
        {
            string checker = _line != null ? AppSettings.Current.CheckerFor(_line.Id) : "";
            txtChecker.Text = "Checker: " + (checker.Length > 0 ? checker : "BELUM DIISI");
            txtChecker.Foreground = checker.Length > 0
                ? new SolidColorBrush(Color.FromRgb(0x37, 0x41, 0x51))
                : new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
        }

        // ---------- data in ----------
        /// <summary>
        /// App start: opens the line this PC used last (AppSettings.LastLineId), even when it has no job today
        /// (then it shows TIDAK ADA JADWAL and keeps checking, so the jobs appear as soon as DailyScheduler saves them).
        /// It never jumps to another line by itself, so scans can't go to the wrong line.
        /// First start (no saved line, or the line was deleted): the line picker opens.
        /// </summary>
        private async Task OpenStartLine()
        {
            try
            {
                int savedId = AppSettings.Current.LastLineId;
                if (savedId > 0)
                {
                    var all = await Task.Run(() => SchedulerDb.LoadLines());
                    KanbanLine? saved = all.FirstOrDefault(l => l.Id == savedId);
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
            _line = line;
            _date = DateTime.Today;
            _jobsRead = false;
            NomorLine.Text = line.Name;
            if (AppSettings.Current.LastLineId != line.Id)
            {
                AppSettings.Current.LastLineId = line.Id;   // the same line opens next time
                AppSettings.Save();
            }
            if (ReferenceEquals(tabMain.SelectedItem, tabWeb)) _ = ShowWebAsync();   // web tab is open: show the new line
            _jobs = new List<KanbanJob>();
            _hourlyScans = new Dictionary<(string Barcode, int Urutan, int Hour), int>();
            _terimaBoxRows.Clear();
            _labelStatus.Clear();
            _lastScheduleRevisionVersion = null;
            _scheduleNoticeUntil = DateTime.MinValue;
            _scheduleNoticeText = "";
            _tracker.Open(_date, line.Id);
            UpdatePauseButton();
            ResetScanPanel();
            _lastRead = DateTime.MinValue;   // read right away
            UpdateCheckerText();
            AskChecker();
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
                    var snap = await DashboardSnapshot.LoadAsync(date, line.Id);
                    var jobs = snap.Jobs;
                    var revisionReadError = snap.RevisionReadError;

                    if (ReferenceEquals(line, _line) && date == _date)
                    {
                        _jobs = jobs;
                        if (snap.HourlyScans != null) _hourlyScans = snap.HourlyScans;
                        if (snap.ScanProducts != null) _scanProducts = snap.ScanProducts;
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
                    txtStatus.Text = "Gagal membaca database (angka terakhir tetap ditampilkan): " + ex.Message;
                }
                finally
                {
                    _reading = false;
                }
            }

            Render();
        }

        /// <summary>Midnight: a new day, a new schedule. Clears everything that belonged to yesterday.</summary>
        private void ResetForNewDay()
        {
            _date = DateTime.Today;
            _jobsRead = false;
            UpdateCheckerText();   // yesterday's Checker is no longer valid
            AskChecker();
            _jobs = new List<KanbanJob>();
            _hourlyScans = new Dictionary<(string Barcode, int Urutan, int Hour), int>();
            _terimaBoxRows.Clear();
            _labelStatus.Clear();
            _lastScheduleRevisionVersion = null;
            _scheduleNoticeUntil = DateTime.MinValue;
            _scheduleNoticeText = "";
            _tracker.Open(_date, _line.Id);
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

            UpdatePauseButton();
            Render();
            txtScan.Focus();   // keep the scanner ready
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

        // ---------- display ----------
        private void Render()
        {
            KanbanNumbers n = _tracker.Calculate(_jobs, DateTime.Now);

            // the next job became current: the scan panel starts fresh
            if (!ReferenceEquals(n.Current, _current) && (n.Current == null || _current == null || n.Current.Urutan != _current.Urutan))
                ResetScanPanel();
            _current = n.Current;
            foreach (KanbanJob job in _jobs)
            {
                job.IsCurrent = _current != null &&
                                job.Urutan == _current.Urutan &&
                                job.Barcode == _current.Barcode;
            }

            // After a restart or a job change the panel shows what the database holds (also scans from other stations).
            if (_syncBoxProgress && _current != null)
            {
                _scansInBox = _current.OpenBoxScans;
                _boxName = _current.OpenBoxSerial;
                _boxFull = false;
                _boxCount = _current.CompletedBoxes;
                _clearListTimer.Stop();
                _scans.Clear();
                if (!string.IsNullOrEmpty(_boxName) && _line != null)
                {
                    try
                    {
                        foreach (string code in SchedulerDb.GetBoxScans(_line.Id, _boxName))
                        {
                            _scans.Add(code);
                            if (!_scanHistory.Contains(code)) _scanHistory.Add(code);
                        }
                        _scanHistoryPosition = _scanHistory.Count;
                    }
                    catch (Exception ex) { AppLog.Error("Render: box scans", ex); }   // keep UI responsive if DB read fails
                }
            }
            _syncBoxProgress = false;

            UpdateCustomer(_current?.Customer);
            PartNomor.Text = _current?.PartNumber
                             ?? (_line != null && _jobsRead && _jobs.Count == 0 ? "TIDAK ADA JADWAL HARI INI" : "-");
            Posisi.Text = _current == null || string.IsNullOrWhiteSpace(_current.Posisi) ? "-" : _current.Posisi;
            PartHeader.Text = _current == null || string.IsNullOrWhiteSpace(_current.Part) ? "-" : _current.Part;
            Model.Text = _current == null || string.IsNullOrWhiteSpace(_current.Model) ? "-" : _current.Model;
            bool hasJobNo = _current != null && !string.IsNullOrWhiteSpace(_current.JobNo) && _current.JobNo != "-";
            JobNo.Text = hasJobNo ? _current!.JobNo : "";
            JobNo.Visibility = hasJobNo ? Visibility.Visible : Visibility.Collapsed;
            HeaderJobSeparator.Visibility = hasJobNo ? Visibility.Visible : Visibility.Collapsed;

            txtTarget.Text = n.TargetJob.ToString();
            txtTargetJam.Text = n.TargetDay.ToString();
            txtActual.Text = n.ActualJob.ToString();
            txtActualJam.Text = n.ActualDay.ToString();
            txtCount.Text = n.CountJob.ToString();
            txtCountJam.Text = n.CountDay.ToString();

            UpdateSelisih(n.SelisihJob, n.SelisihSecondsJob, _current?.Target ?? 0);
            UpdateScanCounters();

            // the table: re-bind when the jobs list changed, otherwise only refresh the numbers
            if (!ReferenceEquals(dgvSchedule.ItemsSource, _jobs)) dgvSchedule.ItemsSource = _jobs;
            else dgvSchedule.Items.Refresh();

            RenderHourly(DateTime.Now);
        }

        // Per-hour table: same rows as last time (only the numbers changed) = keep the rows so the scroll position stays.
        private void RenderHourly(DateTime now)
        {
            List<HourSlotRow> rows = HourlyPlanBuilder.Build(_jobs, _hourlyScans, _current, _date, now, _scanProducts);
            bool sameRows = rows.Count == _hourRows.Count && rows.Select(r => r.Key).SequenceEqual(_hourRows.Select(r => r.Key));
            if (sameRows && ReferenceEquals(dgvHourly.ItemsSource, _hourRows))
            {
                for (int i = 0; i < rows.Count; i++) _hourRows[i].CopyValuesFrom(rows[i]);
                dgvHourly.Items.Refresh();
            }
            else
            {
                _hourRows = rows;
                dgvHourly.ItemsSource = _hourRows;
            }
        }

        // Customer name + logo of the current job. Render() runs every second, so only reload the logo file when the customer changes.
        private string? _customerShown;

        private void UpdateCustomer(string? customer)
        {
            customer = (customer ?? "").Trim();
            if (customer == _customerShown) return;
            _customerShown = customer;

            txtCustomer.Text = customer.Length == 0 ? "-" : customer;
            var logo = CustomerLogo.LoadFromBytes(SchedulerDb.GetCustomerLogo(CustomerLogo.Keys(customer)));
            imgCustomerLogo.Source = logo;
            imgCustomerLogo.Visibility = logo == null ? Visibility.Collapsed : Visibility.Visible;
        }

        // Median qty_per_box of the product master (DailyScheduler sql/006, 614 products with a box size): being this many
        // items behind turns the Selisih card fully red. Median rather than average: a few 480-pcs boxes pull the average to ~28.
        private const int SelisihRedAtItems = 12;

        private void UpdateSelisih(int selisih, double selisihSeconds, int targetPerJam)
        {
            txtSelisih.Text = selisih.ToString();

            // DIFFERENCE = how far the job is ahead (+) or behind (-) in time: what the scans are worth at this job's rate
            // minus the working time elapsed, so it ticks every second. Frozen once the job is complete.
            txtSelisihCaption.Text = "DIFFERENCE";
            txtSelisihJam.Text = targetPerJam > 0 ? FormatMmSs(selisihSeconds) : "-";

            Color color;
            if (selisih > 0)
                color = (Color)ColorConverter.ConvertFromString("#22C55E");   // green: ahead
            else if (selisih == 0)
                color = (Color)ColorConverter.ConvertFromString("#2563EB");   // blue: exactly on target
            else
            {
                Color amber = (Color)ColorConverter.ConvertFromString("#F59E0B");
                Color deepRed = (Color)ColorConverter.ConvertFromString("#DC2626");
                double ratio = Math.Min(1.0, -selisih / (double)SelisihRedAtItems);
                color = Blend(amber, deepRed, ratio);
            }

            bdSelisih.Background = new SolidColorBrush(color);

            // text color follows the background
            Brush textBrush = GetTextBrush(color);
            txtSelisihTitle.Foreground = textBrush;
            txtSelisih.Foreground = textBrush;
            txtSelisihJam.Foreground = textBrush;
            txtSelisihCaption.Foreground = textBrush;
        }

        // +mm:ss / -mm:ss (minutes keep growing past 59, e.g. -75:10)
        private static string FormatMmSs(double seconds)
        {
            int total = (int)Math.Round(Math.Abs(seconds));
            string sign = seconds > 0.5 ? "+" : seconds < -0.5 ? "-" : "";
            return sign + (total / 60).ToString("00") + ":" + (total % 60).ToString("00");
        }

        // Light backgrounds get black text, dark backgrounds get white text.
        private static Brush GetTextBrush(Color background)
        {
            double brightness = 0.299 * background.R + 0.587 * background.G + 0.114 * background.B;
            return brightness > 130 ? Brushes.Black : Brushes.White;
        }

        private static Color Blend(Color a, Color b, double t)
        {
            return Color.FromRgb(
                (byte)(a.R + (b.R - a.R) * t),
                (byte)(a.G + (b.G - a.G) * t),
                (byte)(a.B + (b.B - a.B) * t));
        }

        private void UpdateClock()
        {
            DateTime now = DateTime.Now;
            txtClockDate.Text = now.ToString("dd MMMM yyyy", CultureInfo.InvariantCulture);
            txtClockTime.Text = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        // ---------- keep the cursor in the scan box ----------
        // ---------- auto-fit to any screen ----------
        // The layout is designed for 1366 x 768. The whole UI is scaled by min(width/1366, height/768) (never below MinScale),
        // and rootGrid is given the window size divided by that scale, so the * rows/columns absorb the spare space
        // on the other axis instead of leaving black bars.
        private const double DesignWidth = 1366, DesignHeight = 768, MinScale = 0.7;

        private void fitHost_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyFit(e.NewSize);

        private void ApplyFit(Size host)
        {
            if (host.Width <= 0 || host.Height <= 0) return;
            double s = Math.Max(MinScale, Math.Min(host.Width / DesignWidth, host.Height / DesignHeight));
            scale.ScaleX = scale.ScaleY = s;
            rootGrid.Width = host.Width / s;
            rootGrid.Height = host.Height / s;
            if (_web?.CoreWebView2 != null) _web.ZoomFactor = WebZoom * s;   // the web tab is a native window: it does not follow the transform, so zoom it by the same scale
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            ApplyFit(new Size(fitHost.ActualWidth, fitHost.ActualHeight));
            txtScan.Focus();
            await OpenStartLine();
        }

        private void Window_Activated(object sender, EventArgs e)
        {
            txtScan.Focus();
        }

        // ---------- buttons and closing ----------
        private void btnKeluar_Click(object sender, RoutedEventArgs e)
        {
            Application.Current.Shutdown();
        }

        /// <summary>
        /// Updates the Terima Box / Pallet grid from a database read. Rebuilt whenever any row differs
        /// (new box, or a changed Status / Jam Terima once those come from the warehouse).
        /// </summary>
        private void SyncTerimaBoxRows(List<ScannedBoxRow> fresh)
        {
            // Printed according to the database (survives a restart, also when printed on another PC) -> "Tercetak".
            // Otherwise this session's result (also covers a print whose database save is still running), else "Belum tercetak".
            string printed = BoxLabelPrinter.Describe(BoxLabelPrinter.PrintResult.Printed);
            foreach (var row in fresh)
            {
                if (row.PrintedInDb)
                {
                    if (row.ReprintCount > 0)
                    {
                        string reason = string.IsNullOrWhiteSpace(row.ReprintReason) ? "" : ": " + row.ReprintReason;
                        row.LabelStatus = $"Cetak ulang #{row.ReprintCount}{reason}";
                    }
                    else
                    {
                        row.LabelStatus = printed;
                    }
                }
                else
                {
                    row.LabelStatus = _labelStatus.TryGetValue(row.BoxSerial, out var st) ? st : "Belum tercetak";
                }
            }

            bool same = fresh.Count == _terimaBoxRows.Count;
            for (int i = 0; same && i < fresh.Count; i++)
                same = fresh[i].SameAs(_terimaBoxRows[i]);
            if (same) return;

            _terimaBoxRows.Clear();
            foreach (var row in fresh)
                _terimaBoxRows.Add(row);
        }

        private void btnCetakUlang_Click(object sender, RoutedEventArgs e)
        {
            if (_line == null)
            {
                txtStatus.Text = "Pilih line terlebih dahulu.";
                return;
            }

            // The serial starts empty; Up / Down in the serial field steps through the boxes, newest first (like the scan box).
            var recentBoxes = _terimaBoxRows.Select(r => r.BoxSerial).Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
            _pickerOpen = true;
            try
            {
                var dlg = new CetakUlangBoxWindow(_line.Id, recentBoxes) { Owner = this };
                if (dlg.ShowDialog() == true && dlg.PrintedSerial != null)
                {
                    string ok = BoxLabelPrinter.Describe(BoxLabelPrinter.PrintResult.Printed);
                    _labelStatus[dlg.PrintedSerial] = ok;
                    foreach (var row in _terimaBoxRows)
                        if (string.Equals(row.BoxSerial, dlg.PrintedSerial, StringComparison.OrdinalIgnoreCase))
                            row.LabelStatus = ok;
                    txtStatus.Text = dlg.LogError == null
                        ? "Label box " + dlg.PrintedSerial + " berhasil dicetak."
                        : "Label box " + dlg.PrintedSerial + " tercetak, tapi riwayat cetak gagal disimpan: " + dlg.LogError;
                    _lastRead = DateTime.MinValue;   // re-read the grid (print_count changed)
                }
            }
            finally
            {
                _pickerOpen = false;
                txtScan.Focus();
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _clockTimer.Stop();
            CloseScanPopup();
            _webRetry.Stop();
            try { _web?.Dispose(); } catch { }
            serialMonitor.Shutdown();
            base.OnClosed(e);
        }

        // ---------- ganti nomor line: only lines that have a schedule today ----------
        private async void bdNomorLine_Click(object sender, MouseButtonEventArgs e)
        {
            List<KanbanLine> lines;
            try
            {
                lines = await Task.Run(() => SchedulerDb.LoadScheduledLines(DateTime.Today));   // fresh: a schedule may have been made just now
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
                    IsChecked = _line != null && line.Id == _line.Id
                };
                var chosen = line;
                item.Click += (s, args) => { if (_line == null || chosen.Id != _line.Id) SelectLine(chosen); };
                menu.Items.Add(item);
            }

            _pickerOpen = true;
            menu.Closed += (s, args) => { _pickerOpen = false; txtScan.Focus(); };
            menu.IsOpen = true;
        }
    }
}
