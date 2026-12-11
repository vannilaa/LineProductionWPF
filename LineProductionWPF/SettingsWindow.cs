using System;
using System.IO.Ports;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Sungwoo.Connection;

namespace LineProductionWPF
{
    /// <summary>
    /// Pengaturan (gear button on the dashboard), saved per PC in AppSettings:
    ///  - Checker: today's checker of the line on the dashboard, printed on every box label and saved in box_print_job / box.checker_name.
    ///  - Printer label box: which printer prints the box labels (empty = Windows default), with its status.
    ///  - Database: connection window shared with DailyScheduler; company name for the box label footer.
    ///  - ESP (COM): port, baud, line ending, connect automatically when the app starts. Used by the Log Serial / COM tab.
    /// </summary>
    public sealed class SettingsWindow : Window
    {
        private const string WindowsDefault = "(Default Windows)";

        private readonly SerialMonitorView _serial;
        private readonly KanbanLine? _line;   // the line on the dashboard: the Checker field is for this line
        private readonly string _role;         // "Checker", or "Operator" on a Sub Assy line
        private readonly TextBox _txtChecker = new TextBox { FontSize = 16, MaxLength = 100, Margin = new Thickness(0, 4, 0, 2) };
        private readonly TextBox _txtCompany = new TextBox { FontSize = 14, MaxLength = 100, Margin = new Thickness(0, 4, 0, 2) };
        private readonly ComboBox _cbPrinter = new ComboBox { FontSize = 14, MinWidth = 260 };
        private readonly TextBlock _txtPrinterStatus = new TextBlock { Margin = new Thickness(0, 4, 0, 0) };
        private readonly ComboBox _cbPort = new ComboBox { FontSize = 14, Width = 110 };
        private readonly ComboBox _cbBaud = new ComboBox { FontSize = 14, Width = 110, ItemsSource = SerialMonitorView.Bauds };
        private readonly ComboBox _cbEnding = new ComboBox { FontSize = 14, Width = 170, ItemsSource = SerialMonitorView.Endings };
        private readonly CheckBox _chkAuto = new CheckBox { Content = "Hubungkan otomatis saat aplikasi dibuka", Margin = new Thickness(0, 8, 0, 0) };
        private readonly TextBlock _txtEspStatus = new TextBlock { Margin = new Thickness(0, 4, 0, 0), Foreground = Brushes.DimGray };
        private readonly TextBlock _txtError = new TextBlock { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };

        private readonly bool _subAssy;   // Sub Assy prints on a 75 mm roll, other lines on 90 x 60 mm labels

        public SettingsWindow(SerialMonitorView serial, KanbanLine? line, bool subAssy)
        {
            _subAssy = subAssy;
            _role = AppSettings.RoleName(subAssy);
            _serial = serial;
            _line = line;
            AppSettings st = AppSettings.Current;

            Title = "Pengaturan";
            Width = 520;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            var root = new StackPanel { Margin = new Thickness(16) };

            // ---- Checker ----
            root.Children.Add(Header(_role));
            root.Children.Add(new TextBlock
            {
                Text = line != null ? "Nama " + _role.ToLowerInvariant() + " " + line.Name + " (dicetak di label box):" : "Pilih line dulu, baru " + _role + " bisa diisi."
            });
            root.Children.Add(_txtChecker);
            root.Children.Add(Hint("Disimpan per line di PC ini. Ditanya lagi saat aplikasi dibuka, saat ganti line, dan setiap hari baru."));
            _txtChecker.Text = line != null ? st.CheckerFor(line.MapCode) : "";
            _txtChecker.IsEnabled = line != null;

            // ---- Printer ----
            root.Children.Add(Header("Printer label box"));
            var printerRow = new DockPanel();
            var btnPrinterRefresh = new Button { Content = "Segarkan", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(6, 0, 0, 0) };
            var btnPrinterFind = new Button { Content = "Cari printer 60×90", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(6, 0, 0, 0) };
            DockPanel.SetDock(btnPrinterRefresh, Dock.Right);
            DockPanel.SetDock(btnPrinterFind, Dock.Right);
            printerRow.Children.Add(btnPrinterRefresh);
            printerRow.Children.Add(btnPrinterFind);
            printerRow.Children.Add(_cbPrinter);
            root.Children.Add(printerRow);
            root.Children.Add(_txtPrinterStatus);
            root.Children.Add(Hint("Pilihan ini disimpan sebagai printer label box di PC ini, jadi printer label tidak perlu dijadikan " +
                                   "default Windows. \"Cari printer 60×90\" memilih printer yang kertasnya 90 × 60 mm."));
            btnPrinterRefresh.Click += (s, e) => LoadPrinters(SelectedPrinter());
            btnPrinterFind.Click += (s, e) =>
            {
                var found = BoxLabelPrinter.FindLabelPrinters();
                if (found.Count == 0)
                {
                    _txtPrinterStatus.Text = "Tidak ada printer dengan kertas 90 × 60 mm. Atur ukuran kertas di Printer Preferences, lalu coba lagi.";
                    _txtPrinterStatus.Foreground = Brushes.Firebrick;
                    return;
                }
                LoadPrinters(found[0]);
                if (found.Count > 1) _txtPrinterStatus.Text += "  (ada " + found.Count + " printer 90 × 60 mm, pilih yang benar)";
            };
            _cbPrinter.SelectionChanged += (s, e) => ShowPrinterStatus();
            LoadPrinters(st.PrinterName);

            root.Children.Add(new TextBlock { Text = "Nama perusahaan (footer label box):", Margin = new Thickness(0, 8, 0, 0) });
            root.Children.Add(_txtCompany);
            _txtCompany.Text = st.CompanyName;

            // ---- Database ----
            root.Children.Add(Header("Database"));
            var btnDatabase = new Button { Content = "Koneksi database...", Padding = new Thickness(10, 2, 10, 2), HorizontalAlignment = HorizontalAlignment.Left };
            btnDatabase.Click += (s, e) =>
            {
                if (new DbConnectionWindow("LineProductionWPF") { Owner = this }.ShowDialog() == true)
                    MessageBox.Show(this, "Koneksi disimpan. Tutup lalu buka aplikasi lagi supaya semua data dimuat ulang.", "Koneksi Database");
            };
            root.Children.Add(btnDatabase);

            // ---- ESP (COM) ----
            root.Children.Add(Header("ESP (COM)"));
            var espRow = new WrapPanel();
            espRow.Children.Add(Label("Port"));
            espRow.Children.Add(_cbPort);
            var btnPortRefresh = new Button { Content = "Segarkan", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(4, 0, 12, 0) };
            espRow.Children.Add(btnPortRefresh);
            espRow.Children.Add(Label("Baud"));
            espRow.Children.Add(_cbBaud);
            root.Children.Add(espRow);
            var endRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            endRow.Children.Add(Label("Akhiran baris"));
            endRow.Children.Add(_cbEnding);
            root.Children.Add(endRow);
            root.Children.Add(_chkAuto);
            root.Children.Add(_txtEspStatus);
            btnPortRefresh.Click += (s, e) => LoadPorts(_cbPort.SelectedItem as string);
            LoadPorts(st.EspPort);
            _cbBaud.SelectedItem = SerialMonitorView.Bauds.Contains(st.EspBaud) ? st.EspBaud : 115200;
            _cbEnding.SelectedIndex = st.EspLineEnding >= 0 && st.EspLineEnding < SerialMonitorView.Endings.Length ? st.EspLineEnding : 0;
            _chkAuto.IsChecked = st.EspAutoConnect;
            _txtEspStatus.Text = _serial.IsConnected ? "Status: terhubung (lihat tab Log Serial / COM)." : "Status: tidak terhubung.";

            // ---- buttons ----
            root.Children.Add(_txtError);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            var btnSave = new Button { Content = "Simpan", IsDefault = true, FontWeight = FontWeights.Bold, Padding = new Thickness(18, 4, 18, 4), Margin = new Thickness(0, 0, 8, 0) };
            var btnCancel = new Button { Content = "Batal", IsCancel = true, Padding = new Thickness(18, 4, 18, 4) };
            btnSave.Click += (s, e) => Save();
            buttons.Children.Add(btnSave);
            buttons.Children.Add(btnCancel);
            root.Children.Add(buttons);

            Content = root;
            Loaded += (s, e) => { if (_line != null) { _txtChecker.Focus(); _txtChecker.SelectAll(); } };
        }

        // ---------------- printer ----------------
        private void LoadPrinters(string? keep)
        {
            var items = new System.Collections.Generic.List<string> { WindowsDefault };
            items.AddRange(BoxLabelPrinter.ListPrinters());
            // A saved printer that is gone stays in the list so the operator sees it is missing.
            if (!string.IsNullOrEmpty(keep) && !items.Contains(keep, StringComparer.OrdinalIgnoreCase)) items.Add(keep);
            _cbPrinter.ItemsSource = items;
            _cbPrinter.SelectedItem = string.IsNullOrEmpty(keep) ? WindowsDefault : items.First(i => string.Equals(i, keep, StringComparison.OrdinalIgnoreCase));
            ShowPrinterStatus();
        }

        /// <summary>Selected printer name; "" = Windows default.</summary>
        private string SelectedPrinter() =>
            _cbPrinter.SelectedItem is string name && name != WindowsDefault ? name : "";

        private void ShowPrinterStatus()
        {
            string name = SelectedPrinter();
            string status = BoxLabelPrinter.PrinterStatus(name);
            string which = name.Length == 0
                ? (BoxLabelPrinter.DefaultPrinterName() is { Length: > 0 } d ? "Default Windows = " + d + ". " : "Tidak ada printer default Windows. ")
                : "";
            string effective = name.Length > 0 ? name : BoxLabelPrinter.DefaultPrinterName();
            string wantedPaper = _subAssy ? "Kertas roll 75 mm" : "Kertas 90 × 60 mm";
            bool paperOk = effective.Length > 0 && (_subAssy ? BoxLabelPrinter.HasRollPaper(effective) : BoxLabelPrinter.HasLabelPaper(effective));
            string paper = effective.Length == 0 ? ""
                         : paperOk ? "  ·  " + wantedPaper
                         : "  ·  Bukan " + wantedPaper.ToLowerInvariant();
            _txtPrinterStatus.Text = which + "Status: " + status + paper;
            _txtPrinterStatus.Foreground = status == "Siap" && paperOk ? Brushes.ForestGreen : Brushes.Firebrick;
        }

        // ---------------- ESP port ----------------
        private void LoadPorts(string? keep)
        {
            var names = SerialPort.GetPortNames().OrderBy(n => n.Length).ThenBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            if (!string.IsNullOrEmpty(keep) && !names.Contains(keep, StringComparer.OrdinalIgnoreCase)) names.Add(keep);   // saved but unplugged
            _cbPort.ItemsSource = names;
            if (!string.IsNullOrEmpty(keep)) _cbPort.SelectedItem = names.First(n => string.Equals(n, keep, StringComparison.OrdinalIgnoreCase));
            else if (names.Count > 0) _cbPort.SelectedIndex = 0;
        }

        // ---------------- save ----------------
        private void Save()
        {
            string checker = (_txtChecker.Text ?? "").Trim();
            if (_line != null && checker.Length == 0)
            {
                ShowError("Isi nama " + _role + ".");
                _txtChecker.Focus();
                return;
            }

            AppSettings st = AppSettings.Current;
            if (_line != null) st.SetChecker(_line.MapCode, checker, _line.Name, _role == AppSettings.RoleName(true));
            st.PrinterName = SelectedPrinter();
            st.CompanyName = _txtCompany.Text.Trim();
            st.EspPort = _cbPort.SelectedItem as string ?? "";
            st.EspBaud = _cbBaud.SelectedItem is int b ? b : 115200;
            st.EspLineEnding = Math.Max(0, _cbEnding.SelectedIndex);
            st.EspAutoConnect = _chkAuto.IsChecked == true;

            string? error = AppSettings.Save();
            if (error != null)
            {
                ShowError("Pengaturan dipakai sekarang, tapi gagal disimpan ke file: " + error);
                _serial.ApplySettings(st, connectNow: st.EspAutoConnect);
                return;
            }

            // Reconnects when the port/baud changed; connects now when auto-connect is on.
            _serial.ApplySettings(st, connectNow: st.EspAutoConnect);
            DialogResult = true;
        }

        private void ShowError(string message)
        {
            _txtError.Text = message;
            _txtError.Visibility = Visibility.Visible;
        }

        // ---------------- small helpers ----------------
        private static TextBlock Header(string text) => new TextBlock
        {
            Text = text,
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 12, 0, 4)
        };

        private static TextBlock Hint(string text) => new TextBlock
        {
            Text = text,
            FontSize = 11,
            Foreground = Brushes.DimGray,
            TextWrapping = TextWrapping.Wrap
        };

        private static TextBlock Label(string text) => new TextBlock
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
    }
}
