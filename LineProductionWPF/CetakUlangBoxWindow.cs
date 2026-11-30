using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LineProductionWPF
{
    /// <summary>
    /// Dialog for reprinting a completed box label ("Cetak Ulang"),
    /// adapted from DailyScheduler's ReprintDialog: requires QR/serial, masked authorization code (map_code),
    /// and a reprint reason (with a mandatory note when "Lainnya" is chosen).
    /// </summary>
    public sealed class CetakUlangBoxWindow : Window
    {
        private const string OtherReason = "Lainnya";

        private static readonly string[] Reasons =
        {
            "Stiker rusak / sobek",
            "Hasil cetak miring / bergeser",
            "Hasil cetak pudar / tidak terbaca",
            "Printer macet / berhenti di tengah",
            "Data stiker salah",
            "Stiker hilang",
            OtherReason
        };

        private readonly int _lineId;

        // Boxes of today, newest first. Up in the serial field = one box older, Down = one box newer, past the newest = empty.
        private readonly IReadOnlyList<string> _recentBoxes;
        private int _historyPosition;   // -1 = own text (nothing picked)
        private readonly TextBox _txtQr;
        private readonly PasswordBox _txtAuth;
        private readonly ComboBox _reason = new ComboBox { FontSize = 14, Margin = new Thickness(0, 4, 0, 10) };
        private readonly TextBlock _noteLabel = new TextBlock { Text = "Catatan (wajib):", FontWeight = FontWeights.SemiBold, Visibility = Visibility.Collapsed };
        private readonly TextBox _note = new TextBox
        {
            FontSize = 14,
            Height = 64,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxLength = 500,
            Margin = new Thickness(0, 4, 0, 10),
            Visibility = Visibility.Collapsed
        };
        private readonly TextBlock _txtError;
        private readonly Button _btnPrint;

        // First print: the box never got a label (auto-print skipped). Then it is not a reprint, so no reason is asked
        // and it is saved like the first print of print_job (reprint_reason NULL).
        private readonly TextBlock _reasonLabel = new TextBlock { Text = "Alasan cetak ulang (wajib):", FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _firstPrintInfo = new TextBlock
        {
            Text = "Cetak pertama — label box ini belum pernah tercetak, jadi tidak perlu alasan.",
            Foreground = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8)),
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
            Visibility = Visibility.Collapsed
        };
        private bool _firstPrint;
        private int _checkVersion;
        private readonly System.Windows.Threading.DispatcherTimer _checkTimer =
            new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };

        /// <summary>Serial of the box whose label was printed (set when the dialog returns true).</summary>
        public string? PrintedSerial { get; private set; }

        public string Reason { get; private set; } = "";
        public string? Note { get; private set; }

        /// <summary>Set when the label printed but saving it to box_print_job failed (the dialog still returns true).</summary>
        public string? LogError { get; private set; }

        public CetakUlangBoxWindow(int lineId, IReadOnlyList<string>? recentBoxes = null)
        {
            _lineId = lineId;
            _recentBoxes = recentBoxes ?? Array.Empty<string>();
            _historyPosition = -1;

            Title = "Cetak Ulang Label Box";
            Width = 460;
            SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF4, 0xF6));

            var root = new StackPanel { Margin = new Thickness(18) };

            root.Children.Add(new TextBlock
            {
                Text = "Cetak Ulang Label Box",
                FontSize = 18,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 12)
            });

            // QR / Box Serial
            root.Children.Add(new TextBlock { Text = "QR / Serial Box", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            _txtQr = new TextBox
            {
                FontSize = 14,
                Padding = new Thickness(6, 4, 6, 4),
                Margin = new Thickness(0, 0, 0, 10)
            };
            root.Children.Add(_txtQr);
            _txtQr.PreviewKeyDown += TxtQr_PreviewKeyDown;
            root.Children.Add(new TextBlock
            {
                Text = "\u2191 / \u2193 : pilih box hari ini (mulai dari yang terbaru)",
                FontSize = 11,
                Foreground = Brushes.DimGray,
                Margin = new Thickness(0, -6, 0, 10)
            });

            // Kode Otorisasi (masked)
            root.Children.Add(new TextBlock { Text = "Kode Otorisasi", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            _txtAuth = new PasswordBox
            {
                FontSize = 14,
                Padding = new Thickness(6, 4, 6, 4),
                Margin = new Thickness(0, 0, 0, 10)
            };
            root.Children.Add(_txtAuth);

            // Alasan cetak ulang (wajib) — same as DailyScheduler ReprintDialog
            root.Children.Add(_firstPrintInfo);
            root.Children.Add(_reasonLabel);
            foreach (string r in Reasons) _reason.Items.Add(r);
            root.Children.Add(_reason);

            root.Children.Add(_noteLabel);
            root.Children.Add(_note);

            _txtError = new TextBlock
            {
                Foreground = Brushes.Firebrick,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed,
                Margin = new Thickness(0, 0, 0, 10)
            };
            root.Children.Add(_txtError);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var btnCancel = new Button
            {
                Content = "Batal",
                Width = 90,
                Height = 32,
                Margin = new Thickness(0, 0, 8, 0),
                IsCancel = true
            };
            _btnPrint = new Button
            {
                Content = "Cetak ulang",
                Width = 115,
                Height = 32,
                FontWeight = FontWeights.Bold,
                IsDefault = true,
                IsEnabled = false
            };
            _btnPrint.Click += BtnPrint_Click;

            buttons.Children.Add(btnCancel);
            buttons.Children.Add(_btnPrint);
            root.Children.Add(buttons);

            Content = root;

            _txtQr.TextChanged += (_, _) => { _checkTimer.Stop(); _checkTimer.Start(); UpdatePrintEnabled(); };
            _checkTimer.Tick += async (_, _) => { _checkTimer.Stop(); await CheckFirstPrint(); };
            _txtAuth.PasswordChanged += (_, _) => UpdatePrintEnabled();
            _reason.SelectionChanged += (_, _) => UpdatePrintEnabled();
            _note.TextChanged += (_, _) => UpdatePrintEnabled();

            Loaded += (_, _) =>
            {
                UpdatePrintEnabled();
                _ = CheckFirstPrint();
                if (string.IsNullOrWhiteSpace(_txtQr.Text)) _txtQr.Focus();
                else _txtAuth.Focus();
            };
        }

        private void TxtQr_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Up)
            {
                if (_historyPosition < _recentBoxes.Count - 1) ShowHistory(_historyPosition + 1);
                e.Handled = true;
            }
            else if (e.Key == System.Windows.Input.Key.Down)
            {
                if (_historyPosition >= 0) ShowHistory(_historyPosition - 1);
                e.Handled = true;
            }
        }

        private void ShowHistory(int position)
        {
            _historyPosition = position;
            _txtQr.Text = position >= 0 ? _recentBoxes[position] : "";
            _txtQr.CaretIndex = _txtQr.Text.Length;
        }

        /// <summary>Looks up whether the typed box ever printed; a never-printed box hides the reason.</summary>
        private async Task CheckFirstPrint()
        {
            string qr = _txtQr.Text.Trim();
            int version = ++_checkVersion;
            bool first = false;
            if (qr.Length > 0)
            {
                try { first = await Task.Run(() => SchedulerDb.GetBoxPrintCount(qr, _lineId)) == 0; }
                catch { first = false; }   // unknown: ask the reason, the save decides anyway
            }
            if (version != _checkVersion) return;   // the QR changed again meanwhile
            _firstPrint = first;
            UpdatePrintEnabled();
        }

        private void UpdatePrintEnabled()
        {
            string? reason = _reason.SelectedItem as string;
            bool isOther = reason == OtherReason;

            _firstPrintInfo.Visibility = _firstPrint ? Visibility.Visible : Visibility.Collapsed;
            _reasonLabel.Visibility = _firstPrint ? Visibility.Collapsed : Visibility.Visible;
            _reason.Visibility = _firstPrint ? Visibility.Collapsed : Visibility.Visible;
            _noteLabel.Visibility = isOther && !_firstPrint ? Visibility.Visible : Visibility.Collapsed;
            _note.Visibility = isOther && !_firstPrint ? Visibility.Visible : Visibility.Collapsed;
            _btnPrint.Content = _firstPrint ? "Cetak" : "Cetak ulang";

            bool hasQr = !string.IsNullOrWhiteSpace(_txtQr.Text);
            bool hasAuth = !string.IsNullOrWhiteSpace(_txtAuth.Password);
            bool hasReason = _firstPrint || (reason != null && (!isOther || !string.IsNullOrWhiteSpace(_note.Text)));

            _btnPrint.IsEnabled = hasQr && hasAuth && hasReason;
        }

        private void ShowError(string msg)
        {
            _txtError.Text = msg;
            _txtError.Visibility = Visibility.Visible;
        }

        private async void BtnPrint_Click(object sender, RoutedEventArgs e)
        {
            _txtError.Visibility = Visibility.Collapsed;

            string qr = _txtQr.Text.Trim();
            string auth = _txtAuth.Password.Trim();
            string? reason = _firstPrint ? null : _reason.SelectedItem as string;
            string? note = _firstPrint || string.IsNullOrWhiteSpace(_note.Text) ? null : _note.Text.Trim();

            if (qr.Length == 0 || auth.Length == 0 || (!_firstPrint && reason == null)) return;

            string checker = AppSettings.Current.CheckerFor(_lineId);
            if (checker.Length == 0)
            {
                ShowError("Nama Checker line ini belum diisi hari ini. Isi dulu lewat tombol Pengaturan di dashboard.");
                return;
            }

            _btnPrint.IsEnabled = false;
            try
            {
                string mapCode = await Task.Run(() => SchedulerDb.GetLineMapCode(_lineId));
                if (string.IsNullOrEmpty(mapCode) || !string.Equals(auth, mapCode, StringComparison.OrdinalIgnoreCase))
                {
                    ShowError("Kode Otorisasi salah.");
                    _txtAuth.SelectAll();
                    _txtAuth.Focus();
                    return;
                }

                var box = await Task.Run(() => SchedulerDb.LoadBoxForReprint(qr, _lineId));
                if (box == null)
                {
                    ShowError("Box dengan serial \"" + qr + "\" tidak ditemukan di line ini.");
                    _txtQr.Focus();
                    return;
                }

                Reason = reason ?? "";
                Note = note;

                var printResult = BoxLabelPrinter.Print(
                    customer: box.Customer,
                    model: box.Model,
                    jobNo: box.JobNo,
                    partNumber: box.PartNumber,
                    productName: box.ProductName,
                    qtyPerBox: box.QtyPerBox,
                    boxSerial: box.BoxSerial,
                    lineName: box.LineName,
                    prodDate: box.ProdDate,
                    qrModelPartNumber: box.QrModelPartNumber,
                    checkerName: checker,
                    askOnPaperMismatch: true,
                    sparePart: box.SparePart);

                if (printResult != BoxLabelPrinter.PrintResult.Printed)
                {
                    ShowError("Label tidak tercetak: " + BoxLabelPrinter.Describe(printResult) +
                              ". Periksa printer lalu coba lagi.");
                    return;
                }

                // Save the print. A box that never printed gets its FIRST print here (reason/note NULL, like print_job);
                // otherwise it is a reprint with the chosen reason and note.
                string printer = BoxLabelPrinter.LastPrinterName ?? "";
                string serial = box.BoxSerial;
                try { await Task.Run(() => SchedulerDb.RecordBoxPrint(serial, _lineId, checker, printer, reason, note)); }
                catch (Exception ex) { LogError = ex.Message; }

                PrintedSerial = box.BoxSerial;
                DialogResult = true;
            }
            catch (Exception ex)
            {
                ShowError("Gagal mencetak ulang: " + ex.Message);
            }
            finally
            {
                UpdatePrintEnabled();
            }
        }
    }
}
