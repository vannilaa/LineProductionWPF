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
    // Drawing the boards: job/day numbers, per-hour table, selisih colours, customer logo, clock and screen scaling.
    public partial class LinePanel
    {
        // ---------- display ----------
        private void Render()
        {
            KanbanNumbers n = _tracker.Calculate(_jobs, DateTime.Now);

            // the next job became current: the scan panel starts fresh
            if (!ReferenceEquals(n.Current, _current) && (n.Current == null || _current == null || n.Current.Urutan != _current.Urutan))
            {
                ResetScanPanel();
                LogJobChange(_current, n);
            }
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
                        foreach (string code in SchedulerDb.GetBoxScans(_line.MapCode, _boxName))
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

            // Sub Assy has no customer: its item name takes that place.
            bool subAssy = _current?.IsSubAssy ?? _jobs.Any(j => j.IsSubAssy);
            ApplySubAssyView(subAssy);
            UpdateCustomer(subAssy ? _current?.ProductName : _current?.Customer);
            string note = subAssy ? _current?.Note ?? "" : "";
            txtNote.Text = note;
            txtNote.Visibility = note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            PartNomor.Text = _current?.PartNumber
                             ?? (_line != null && _jobsRead && _jobs.Count == 0 ? "TIDAK ADA JADWAL HARI INI" : "-");
            // An empty value is left out (no "-"): posisi, part, model and job no only show when the job has them.
            string posisi = (_current?.Posisi ?? "").Trim(), part = (_current?.Part ?? "").Trim(), model = (_current?.Model ?? "").Trim();
            Posisi.Text = posisi;
            Posisi.Visibility = posisi.Length > 0 && posisi != "-" ? Visibility.Visible : Visibility.Collapsed;
            PartHeader.Text = part;
            PartHeader.Visibility = part.Length > 0 && part != "-" ? Visibility.Visible : Visibility.Collapsed;
            _hasPosisiPart = Posisi.Visibility == Visibility.Visible || PartHeader.Visibility == Visibility.Visible;
            Model.Text = model;
            Model.Visibility = model.Length > 0 && model != "-" ? Visibility.Visible : Visibility.Collapsed;
            bool hasJobNo = _current != null && !string.IsNullOrWhiteSpace(_current.JobNo) && _current.JobNo != "-";
            JobNo.Text = hasJobNo ? _current!.JobNo : "";
            JobNo.Visibility = hasJobNo ? Visibility.Visible : Visibility.Collapsed;
            HeaderJobSeparator.Visibility = hasJobNo && Model.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
            SizeHeaderColumns();   // keeps the buttons and the clock on screen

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

        // Log Activity: the job that finished and the job that is now current.
        private void LogJobChange(KanbanJob? previous, KanbanNumbers n)
        {
            if (previous != null)
            {
                KanbanJob? done = _jobs.FirstOrDefault(j => j.Urutan == previous.Urutan && j.Barcode == previous.Barcode);
                if (done != null && done.IsComplete)
                    ActivityLog.Add("Job", "Job selesai: " + JobText(done) + ", " + done.Discan + "/" + done.Jumlah + By());
            }
            if (n.Current == null) return;
            if (n.AllDone) ActivityLog.Add("Job", "Semua job hari ini selesai" + LineTag());
            else ActivityLog.Add("Job", (previous == null ? "Job aktif: " : "Job mulai: ") + JobText(n.Current) + ", " + n.Current.Discan + "/" + n.Current.Jumlah + LineTag());
        }

        // Per-hour table: same rows as last time (only the numbers changed) = keep the rows so the scroll position stays.
        private void RenderHourly(DateTime now)
        {
            List<HourSlotRow> rows = HourlyPlanBuilder.Build(_jobs, _hourlyScans, _current, _date, now, _scanProducts);
            AssignNotes(rows);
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

        private void fitHost_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyFit(e.NewSize);

        private void ApplyFit(Size host)
        {
            if (host.Width <= 0 || host.Height <= 0) return;
            double s = Math.Max(_minScale, Math.Min(host.Width / _designWidth, host.Height / _designHeight));
            scale.ScaleX = scale.ScaleY = s;
            rootGrid.Width = host.Width / s;
            rootGrid.Height = host.Height / s;
            if (_web?.CoreWebView2 != null) _web.ZoomFactor = WebZoom * s;   // the web tab is a native window: it does not follow the transform, so zoom it by the same scale
        }
    }
}
