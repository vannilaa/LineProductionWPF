using System;
using System.Collections.Generic;
using System.Linq;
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
    /// Two special reasons change the box itself (sql/018 in DailyScheduler), saved together with the reprint:
    ///   "Spare Part" (purple) turns box.spare_part on / off (asks first); the label gets / loses "SP".
    ///   "Trial" (yellow) lists the pieces of the box with a check box each plus a note; ticked pieces go to
    ///   box_trial_item and the label gets "Trial". Unticking every piece removes Trial (asks first).
    /// </summary>
    public sealed class CetakUlangBoxWindow : Window
    {
        private const string OtherReason = "Lainnya";
        private const string SparePartReason = "Spare Part";
        private const string TrialReason = "Trial";

        private static readonly Brush SparePartBack = new SolidColorBrush(Color.FromRgb(0xE9, 0xD5, 0xFF));   // same purple as Terima Box
        private static readonly Brush SparePartLine = new SolidColorBrush(Color.FromRgb(0x93, 0x33, 0xEA));
        private static readonly Brush TrialBack = new SolidColorBrush(Color.FromRgb(0xFE, 0xF0, 0x8A));       // same yellow as Terima Box
        private static readonly Brush TrialLine = new SolidColorBrush(Color.FromRgb(0xCA, 0x8A, 0x04));

        private static readonly string[] Reasons =
        {
            "Stiker rusak / sobek",
            "Hasil cetak miring / bergeser",
            "Hasil cetak pudar / tidak terbaca",
            "Printer macet / berhenti di tengah",
            "Data stiker salah",
            "Stiker hilang",
            SparePartReason,
            TrialReason,
            OtherReason
        };

        private readonly string _lineId;
        private readonly bool _subAssyLine;      // opened from the Sub Assy view
        private string BoxTabName => _subAssyLine ? "Terima Rak" : "Terima Box / Palet";
        private ComboBoxItem? _trialItem;        // hidden for Sub Assy boxes: they record no pcs, so no Trial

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

        // Spare Part panel: tells what the reprint will do with box.spare_part.
        private readonly Border _spPanel;
        private readonly TextBlock _spInfo = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13 };

        // Trial panel: one check box per piece of the box, plus a note.
        private readonly Border _trialPanel;
        private readonly StackPanel _trialList = new StackPanel();
        private readonly TextBlock _trialCount = new TextBlock { FontSize = 12, Margin = new Thickness(0, 4, 0, 6), TextWrapping = TextWrapping.Wrap };
        private readonly TextBox _trialNote = new TextBox
        {
            FontSize = 13,
            Height = 52,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxLength = 500,
            Margin = new Thickness(0, 4, 0, 0)
        };

        // Box typed in the serial field, read from the database (print count, SP, Trial, pieces).
        private SchedulerDb.BoxSpecialState? _state;
        private string _stateSerial = "";
        private string? _stateError;
        private string _trialListBox = "";   // box the Trial list was built for (ids repeat between box and box_sub_assy)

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

        public CetakUlangBoxWindow(string lineId, IReadOnlyList<string>? recentBoxes = null, bool subAssyLine = false)
        {
            _lineId = lineId;
            _subAssyLine = subAssyLine;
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
            foreach (string r in Reasons)
            {
                var item = new ComboBoxItem { Content = r, Padding = new Thickness(6, 3, 6, 3) };
                if (r == SparePartReason) { item.Background = SparePartBack; item.FontWeight = FontWeights.SemiBold; }
                else if (r == TrialReason)
                {
                    item.Background = TrialBack;
                    item.FontWeight = FontWeights.SemiBold;
                    if (_subAssyLine) item.Visibility = Visibility.Collapsed;
                    _trialItem = item;
                }
                _reason.Items.Add(item);
            }
            root.Children.Add(_reason);

            _spPanel = new Border
            {
                Background = SparePartBack,
                BorderBrush = SparePartLine,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 10),
                Visibility = Visibility.Collapsed,
                Child = _spInfo
            };
            root.Children.Add(_spPanel);

            var trialStack = new StackPanel();
            var trialHeader = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 4) };
            var btnAll = new Button { Content = "Pilih semua", Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(6, 0, 0, 0) };
            var btnNone = new Button { Content = "Kosongkan", Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(6, 0, 0, 0) };
            btnAll.Click += (_, _) => SetAllTrial(true);
            btnNone.Click += (_, _) => SetAllTrial(false);
            DockPanel.SetDock(btnNone, Dock.Right);
            DockPanel.SetDock(btnAll, Dock.Right);
            trialHeader.Children.Add(btnNone);
            trialHeader.Children.Add(btnAll);
            trialHeader.Children.Add(new TextBlock { Text = "Centang pcs yang Trial:", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            trialStack.Children.Add(trialHeader);
            trialStack.Children.Add(new Border
            {
                Background = Brushes.White,
                BorderBrush = TrialLine,
                BorderThickness = new Thickness(1),
                Child = new ScrollViewer
                {
                    MaxHeight = 190,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Padding = new Thickness(6, 4, 6, 4),
                    Content = _trialList
                }
            });
            trialStack.Children.Add(_trialCount);
            trialStack.Children.Add(new TextBlock { Text = "Catatan Trial (opsional):", FontWeight = FontWeights.SemiBold });
            trialStack.Children.Add(_trialNote);
            _trialPanel = new Border
            {
                Background = TrialBack,
                BorderBrush = TrialLine,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 10),
                Visibility = Visibility.Collapsed,
                Child = trialStack
            };
            root.Children.Add(_trialPanel);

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
                MinWidth = 115,
                Padding = new Thickness(10, 0, 10, 0),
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
            _checkTimer.Tick += async (_, _) => { _checkTimer.Stop(); await LoadBoxState(); };
            _txtAuth.PasswordChanged += (_, _) => UpdatePrintEnabled();
            _reason.SelectionChanged += (_, _) => UpdatePrintEnabled();
            _note.TextChanged += (_, _) => UpdatePrintEnabled();

            Loaded += (_, _) =>
            {
                UpdatePrintEnabled();
                _ = LoadBoxState();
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

        private string? SelectedReason => (_reason.SelectedItem as ComboBoxItem)?.Content as string;

        /// <summary>
        /// Reads the typed box: a never-printed box hides the reason (first print); for Spare Part / Trial the
        /// current state and the pieces of the box are shown.
        /// </summary>
        private async Task LoadBoxState()
        {
            string qr = _txtQr.Text.Trim();
            int version = ++_checkVersion;
            SchedulerDb.BoxSpecialState? state = null;
            string? error = null;
            if (qr.Length > 0)
            {
                try { state = await Task.Run(() => SchedulerDb.LoadBoxSpecialState(qr, _lineId)); }
                catch (Exception ex) { error = ex.Message; }   // unknown: ask the reason, the save decides anyway
            }
            if (version != _checkVersion) return;   // the QR changed again meanwhile
            _state = state;
            _stateSerial = qr;
            _stateError = error;
            _firstPrint = state != null && state.PrintCount == 0;
            ShowTrialReason(!(state?.IsSubAssy ?? _subAssyLine));
            BuildTrialList();
            UpdatePrintEnabled();
        }

        private void ShowTrialReason(bool show)
        {
            if (_trialItem == null) return;
            _trialItem.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show && ReferenceEquals(_reason.SelectedItem, _trialItem)) _reason.SelectedItem = null;
        }

        private void BuildTrialList()
        {
            string box = _state == null ? "" : (_state.IsSubAssy ? "S" : "B") + _state.BoxId;
            if (box == _trialListBox) return;   // same box: keep what the user ticked
            _trialListBox = box;
            _trialList.Children.Clear();
            _trialNote.Text = _state?.TrialNote ?? "";
            if (_state == null) return;
            int n = 0;
            foreach (var piece in _state.Pieces)
            {
                n++;
                var cb = new CheckBox
                {
                    Content = n + ".  " + (piece.Sticker.Length > 0 ? piece.Sticker : "(tanpa serial)"),
                    IsChecked = piece.IsTrial,
                    Tag = piece.ScanId,
                    FontSize = 13,
                    Margin = new Thickness(0, 2, 0, 2)
                };
                cb.Checked += (_, _) => UpdatePrintEnabled();
                cb.Unchecked += (_, _) => UpdatePrintEnabled();
                _trialList.Children.Add(cb);
            }
            if (n == 0)
                _trialList.Children.Add(new TextBlock
                {
                    Text = "Box ini tidak punya pcs hasil scan.",
                    Foreground = Brushes.DimGray
                });
        }

        private void SetAllTrial(bool value)
        {
            foreach (var cb in _trialList.Children.OfType<CheckBox>()) cb.IsChecked = value;
        }

        private List<long> CheckedTrialIds() =>
            _trialList.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (long)c.Tag).ToList();

        private string StateProblem(bool hasQr) =>
            !hasQr ? "Isi QR / serial box dulu."
            : _stateError != null ? "Status box tidak bisa dibaca: " + _stateError
            : "Box tidak ditemukan di line ini.";

        private void UpdatePrintEnabled()
        {
            string? reason = SelectedReason;
            bool isOther = reason == OtherReason;
            bool isSp = reason == SparePartReason && !_firstPrint;
            bool isTrial = reason == TrialReason && !_firstPrint;
            bool hasQr = !string.IsNullOrWhiteSpace(_txtQr.Text);
            bool stateReady = _state != null && string.Equals(_stateSerial, _txtQr.Text.Trim(), StringComparison.OrdinalIgnoreCase);

            _firstPrintInfo.Visibility = _firstPrint ? Visibility.Visible : Visibility.Collapsed;
            _reasonLabel.Visibility = _firstPrint ? Visibility.Collapsed : Visibility.Visible;
            _reason.Visibility = _firstPrint ? Visibility.Collapsed : Visibility.Visible;
            _noteLabel.Visibility = isOther && !_firstPrint ? Visibility.Visible : Visibility.Collapsed;
            _note.Visibility = isOther && !_firstPrint ? Visibility.Visible : Visibility.Collapsed;
            _spPanel.Visibility = isSp ? Visibility.Visible : Visibility.Collapsed;
            _trialPanel.Visibility = isTrial && stateReady ? Visibility.Visible : Visibility.Collapsed;

            int trialTicked = 0;
            if (isSp)
            {
                _spInfo.Text = !stateReady ? StateProblem(hasQr)
                    : _state!.SparePart
                        ? "Box ini SUDAH Spare Part.\nSaat dicetak, akan ditanya apakah tanda Spare Part dilepas (label tanpa \"SP\", baris di " + BoxTabName + " tidak ungu lagi)."
                        : "Box ini belum Spare Part.\nCetak ulang akan menjadikannya Spare Part: label diberi \"SP\" dan baris di " + BoxTabName + " jadi ungu.";
            }
            if (isTrial)
            {
                if (!stateReady)
                {
                    // the panel needs the pieces: show why it is not there in the Spare Part info box style
                    _spInfo.Text = StateProblem(hasQr);
                    _spPanel.Visibility = Visibility.Visible;
                }
                else
                {
                    trialTicked = CheckedTrialIds().Count;
                    _trialCount.Text = trialTicked + " dari " + _state!.Pieces.Count + " pcs dipilih" +
                        (trialTicked == 0 && _state.Trial ? "  —  Trial akan DILEPAS dari box ini." : trialTicked == 0 ? "  —  centang minimal 1 pcs." : "");
                }
            }

            _btnPrint.Content = _firstPrint ? "Cetak"
                : isSp && stateReady ? (_state!.SparePart ? "Lepas SP & cetak ulang" : "Jadikan SP & cetak ulang")
                : isTrial && stateReady ? (trialTicked == 0 && _state!.Trial ? "Lepas Trial & cetak ulang" : "Simpan Trial & cetak ulang")
                : "Cetak ulang";

            bool hasAuth = !string.IsNullOrWhiteSpace(_txtAuth.Password);
            bool hasReason = _firstPrint || (reason != null && (!isOther || !string.IsNullOrWhiteSpace(_note.Text)));
            if (isSp) hasReason = stateReady;
            if (isTrial) hasReason = stateReady && (trialTicked > 0 || _state!.Trial);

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
            string? reason = _firstPrint ? null : SelectedReason;
            string? note = _firstPrint || string.IsNullOrWhiteSpace(_note.Text) ? null : _note.Text.Trim();

            if (qr.Length == 0 || auth.Length == 0 || (!_firstPrint && reason == null)) return;

            string checker = AppSettings.Current.CheckerFor(_lineId);
            if (checker.Length == 0)
            {
                ShowError("Nama " + AppSettings.RoleName(_subAssyLine) + " line ini belum diisi hari ini. Isi dulu lewat tombol Pengaturan di dashboard.");
                return;
            }

            _btnPrint.IsEnabled = false;
            try
            {
                string mapCode = _lineId.Trim();
                if (string.IsNullOrEmpty(mapCode) || !string.Equals(auth, mapCode, StringComparison.OrdinalIgnoreCase))
                {
                    ShowError("Kode Otorisasi salah.");
                    ActivityLog.Add("Peringatan", "Cetak ulang box " + qr + ": Kode Otorisasi salah, oleh " + checker);
                    _txtAuth.SelectAll();
                    _txtAuth.Focus();
                    return;
                }

                // An open box has no label yet and is still being filled: it must be closed first (scan, or Tutup Box).
                if (await Task.Run(() => SchedulerDb.IsBoxOpen(qr, _lineId)))
                {
                    ShowError("Box \"" + qr + "\" masih terbuka (belum ditutup), jadi belum bisa dicetak. Selesaikan scan box ini atau gunakan Tutup Box.");
                    _txtQr.Focus();
                    return;
                }

                var box = await Task.Run(() => SchedulerDb.LoadBoxForReprint(qr, _lineId));
                if (box == null)
                {
                    ShowError("Box dengan serial \"" + qr + "\" tidak ditemukan di line ini.");
                    _txtQr.Focus();
                    return;
                }

                // Spare Part / Trial: decide the new state (asking first where it removes something).
                bool sparePart = box.SparePart, trial = box.Trial;
                SchedulerDb.BoxSpecialChange? change = null;
                if (reason == SparePartReason)
                {
                    string ask = box.SparePart
                        ? "Box " + box.BoxSerial + " sudah Spare Part.\n\nLepas tanda Spare Part?\nLabel dicetak ulang tanpa \"SP\"."
                        : "Jadikan box " + box.BoxSerial + " Spare Part?\n\nLabel dicetak ulang dengan \"SP\" dan baris di " + BoxTabName + " jadi ungu.";
                    if (MessageBox.Show(this, ask, "Spare Part", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                        return;
                    sparePart = !box.SparePart;
                    change = new SchedulerDb.BoxSpecialChange(sparePart, null, null);
                    note = sparePart ? "Spare Part dipasang" : "Spare Part dilepas";
                }
                else if (reason == TrialReason)
                {
                    if (_state == null || !string.Equals(_stateSerial, qr, StringComparison.OrdinalIgnoreCase))
                    {
                        ShowError("Daftar pcs belum cocok dengan box ini. Tunggu sebentar lalu coba lagi.");
                        return;
                    }
                    var ids = CheckedTrialIds();
                    string trialNote = _trialNote.Text.Trim();
                    if (ids.Count == 0)
                    {
                        if (MessageBox.Show(this, "Tidak ada pcs yang dicentang.\n\nLepas Trial dari box " + box.BoxSerial + "?\nLabel dicetak ulang tanpa \"Trial\".",
                                "Trial", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                            return;
                    }
                    trial = ids.Count > 0;
                    change = new SchedulerDb.BoxSpecialChange(null, ids, trialNote);
                    note = trial
                        ? "Trial " + ids.Count + "/" + _state.Pieces.Count + " pcs" + (trialNote.Length > 0 ? ": " + trialNote : "")
                        : "Trial dilepas";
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
                    subAssy: box.SubAssy,
                    posisiPart: box.PosisiPart,
                    note: box.Note,
                    checkerName: checker,
                    askOnPaperMismatch: true,
                    sparePart: sparePart,
                    trial: trial);

                if (printResult != BoxLabelPrinter.PrintResult.Printed)
                {
                    ShowError("Label tidak tercetak: " + BoxLabelPrinter.Describe(printResult) +
                              ". Periksa printer lalu coba lagi." + (change != null ? " Spare Part / Trial belum diubah." : ""));
                    ActivityLog.Add("Peringatan", (_firstPrint ? "Cetak" : "Cetak ulang") + " label box " + box.BoxSerial +
                                    " gagal: " + BoxLabelPrinter.Describe(printResult) + ", oleh " + checker);
                    return;
                }

                // Save the print. A box that never printed gets its FIRST print here (reason/note NULL, like print_job);
                // otherwise it is a reprint with the chosen reason and note.
                string printer = BoxLabelPrinter.LastPrinterName ?? "";
                string serial = box.BoxSerial;
                string? savedNote = note;
                try
                {
                    await Task.Run(() => SchedulerDb.RecordBoxPrint(serial, _lineId, checker, printer, reason, savedNote, change));
                    string where = printer.Length > 0 ? " di " + printer : "";
                    ActivityLog.Add("Cetak", _firstPrint
                        ? "Cetak pertama label box " + serial + " (dari Cetak Ulang)" + where + " oleh " + checker
                        : "Cetak ulang label box " + serial + ", alasan: " + reason + (savedNote != null ? " (" + savedNote + ")" : "") + where + " oleh " + checker);
                }
                catch (Exception ex)
                {
                    LogError = ex.Message;
                    AppLog.Error("RecordBoxPrint " + serial, ex);
                    ActivityLog.Add("Error", "Label box " + serial + " tercetak, tapi riwayat cetak" +
                                    (change != null ? " dan perubahan Spare Part / Trial" : "") + " gagal disimpan: " + ex.Message);
                }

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
