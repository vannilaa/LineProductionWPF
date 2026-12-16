using System;
using System.Collections.Generic;
using System.IO.Ports;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace LineProductionWPF
{
    /// <summary>
    /// Serial monitor (like the Arduino IDE) for the ESP: shows what arrives, sends text, Connect / Disconnect.
    /// Port and baud are NOT chosen here: they come only from Pengaturan (AppSettings.EspPort / EspBaud),
    /// so there is one place that decides which COM port the ESP is on.
    /// </summary>
    public partial class SerialMonitorView : UserControl
    {
        public static readonly int[] Bauds = { 300, 1200, 2400, 4800, 9600, 19200, 38400, 57600, 74880, 115200, 230400, 250000, 500000, 1000000 };
        public static readonly string[] Endings = { "Tanpa akhiran baris", "Newline", "Carriage return", "Both NL & CR" };
        private const int MaxChars = 200_000;   // the log keeps the last part only

        private SerialPort? _port;
        private bool _lineStart = true;         // next character starts a new line (for the timestamp)
        private bool _prevCr;                   // last character received was CR (so a following LF is not a second line break)

        // USB-serial adapters can be unplugged without any event: check now and then that the port still exists.
        private readonly DispatcherTimer _watch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };

        /// <summary>A button of the ESP was pressed: its slot number (1, 2, ...) and the press counter (null when the ESP sends none).</summary>
        public event Action<int, int?>? ButtonPressed;
        private readonly StringBuilder _rx = new StringBuilder();   // text received since the last line end

        public SerialMonitorView()
        {
            InitializeComponent();
            cbEnding.ItemsSource = Endings;
            cbEnding.SelectedIndex = 0;
            _watch.Tick += (s, e) => CheckPortStillThere();
            UpdateUi();
        }

        // ---------------- settings (Pengaturan window) ----------------
        public bool IsConnected => _port != null;

        /// <summary>
        /// Takes the ESP port / baud / line ending from the settings. When connected to another port or baud, it
        /// reconnects. With <paramref name="connectNow"/> it connects (app start with auto-connect, or Pengaturan saved).
        /// </summary>
        public void ApplySettings(AppSettings st, bool connectNow)
        {
            bool changed = _port != null &&
                           (!string.Equals(_port.PortName, st.EspPort, StringComparison.OrdinalIgnoreCase) || _port.BaudRate != st.EspBaud);
            if (changed) Disconnect(null);
            if (st.EspLineEnding >= 0 && st.EspLineEnding < Endings.Length) cbEnding.SelectedIndex = st.EspLineEnding;
            UpdateUi();
            if (_port == null && (connectNow || changed) && !string.IsNullOrEmpty(st.EspPort)) Connect();
        }

        // ---------------- connect / disconnect ----------------
        private void btnConnect_Click(object sender, RoutedEventArgs e)
        {
            if (_port != null) { Disconnect("Terputus."); return; }
            Connect();
        }

        /// <summary>Opens the port saved in Pengaturan.</summary>
        private void Connect()
        {
            string name = AppSettings.Current.EspPort;
            int baud = AppSettings.Current.EspBaud > 0 ? AppSettings.Current.EspBaud : 115200;
            if (string.IsNullOrEmpty(name))
            {
                txtState.Text = "Port ESP belum diatur. Pilih port di Pengaturan.";
                return;
            }
            if (!SerialPort.GetPortNames().Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                txtState.Text = "ESP: " + name + " tidak ditemukan (kabel belum dicolok?). Colok lalu tekan Hubungkan, atau ganti port di Pengaturan.";
                return;
            }

            try
            {
                var port = new SerialPort(name, baud, Parity.None, 8, StopBits.One) { Encoding = Encoding.UTF8, WriteTimeout = 1000 };
                port.DataReceived += Port_DataReceived;
                port.Open();
                _port = port;
                _lineStart = true;
                _prevCr = false;
                _watch.Start();
                UpdateUi();
            }
            catch (UnauthorizedAccessException)
            {
                txtState.Text = name + " sedang dipakai program lain (tutup Arduino IDE / PuTTY dulu).";
            }
            catch (Exception ex)
            {
                txtState.Text = "Gagal membuka " + name + ": " + ex.Message;
            }
        }

        /// <summary>Closes the port. Also called when the window closes.</summary>
        public void Shutdown() => Disconnect(null);

        private void Disconnect(string? message)
        {
            _watch.Stop();
            SerialPort? p = _port;
            _port = null;
            if (p != null)
            {
                p.DataReceived -= Port_DataReceived;
                try { p.Close(); } catch { /* adapter already gone */ }
                try { p.Dispose(); } catch { }
            }
            UpdateUi();
            if (message != null) txtState.Text = message;
        }

        private void CheckPortStillThere()
        {
            if (_port == null) return;
            if (!SerialPort.GetPortNames().Contains(_port.PortName, StringComparer.OrdinalIgnoreCase))
            {
                string n = _port.PortName;
                Disconnect(n + " hilang (kabel dicabut?). Terputus.");
            }
        }

        private void UpdateUi()
        {
            bool on = _port != null;
            btnConnect.Content = on ? "Putuskan" : "Hubungkan";
            string port = AppSettings.Current.EspPort;
            txtPortInfo.Text = "ESP: " + (port.Length > 0 ? port + " · " + AppSettings.Current.EspBaud + " baud" : "port belum diatur") +
                               "  (ubah di Pengaturan)";
            txtSend.IsEnabled = on;
            cbEnding.IsEnabled = on;
            btnSend.IsEnabled = on;
            txtState.Text = on ? "Terhubung: " + _port!.PortName + " @ " + _port.BaudRate + " baud" : "Tidak terhubung.";
        }

        // ---------------- receive ----------------
        // Sub Assy push buttons (one ESP, one COM port, one button per line slot): a press is one text line "BTN_1" or "BTN_1 17"
        // (the number after it = press counter, so a resent line is not counted twice; "BTN 1" and "button_1" work too).
        // Complete lines are raised as ButtonPressed(slot, counter); any other text (boot messages, noise) is only shown in the
        // log. Slot 1 = the first panel of the Container, slot 2 = the second, ... What a press does is decided by the host.

        private void Port_DataReceived(object sender, SerialDataReceivedEventArgs e)
        {
            var port = (SerialPort)sender;
            string text;
            try { text = port.ReadExisting(); }
            catch { return; }   // closed or unplugged meanwhile
            if (text.Length == 0) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!ReferenceEquals(_port, port)) return;
                Append(text);
                FeedButtons(text);
            }));
        }

        /// <summary>Collects received text into lines and raises <see cref="ButtonPressed"/> for every "BTN A [n]" line.</summary>
        private void FeedButtons(string text)
        {
            foreach (char ch in text)
            {
                if (ch != '\r' && ch != '\n')
                {
                    if (_rx.Length < 64) _rx.Append(ch);   // a longer line is not a button line: stop collecting
                    continue;
                }
                string line = _rx.ToString().Trim();
                _rx.Clear();
                if (TryParseButton(line, out int button, out int? sequence)) ButtonPressed?.Invoke(button, sequence);
            }
        }

        private static readonly System.Text.RegularExpressions.Regex ButtonLine = new System.Text.RegularExpressions.Regex(
            @"^(?:BTN|BUTTON)[ _]?(\d{1,2})(?:\s+(\d{1,9}))?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>"BTN_1", "BTN 1", "button_1" (any letter case), optionally followed by the press counter -> slot 1, counter.</summary>
        internal static bool TryParseButton(string line, out int button, out int? sequence)
        {
            button = 0;
            sequence = null;
            var m = ButtonLine.Match((line ?? "").Trim());
            if (!m.Success) return false;
            button = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (m.Groups[2].Success) sequence = int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            return button > 0;
        }

        // ---------------- virtual ESP (for testing without the hardware) ----------------
        private int _simulatedCounter, _simulatedSlot = 1;

        private void btnSimulate_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out int slot)) return;
            // A simulated press goes through the normal path: it saves real scans, boxes and labels.
            if (MessageBox.Show("Simulasi ini berjalan seperti tombol ESP sungguhan: scan, box, dan label akan dibuat dan disimpan di database.\n\nLanjutkan?",
                    "Simulasi ESP", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            if (slot == 0) { SimulateButton(_simulatedSlot, repeatCounter: true); return; }   // same press again
            _simulatedSlot = slot;
            SimulateButton(slot);
        }

        /// <summary>
        /// Pretends the ESP sent "BTN_n counter": the text goes through the same path as real serial data (log, line split,
        /// parser, ButtonPressed). Repeating <paramref name="repeatCounter"/> sends the same counter again (a resent press).
        /// </summary>
        private void SimulateButton(int slot, bool repeatCounter = false)
        {
            if (!repeatCounter) _simulatedCounter++;
            string text = "BTN_" + slot + " " + _simulatedCounter + "\n";
            Append("[simulasi] " + text);
            FeedButtons(text);
        }

        private void Append(string text)
        {
            var sb = new StringBuilder(text.Length + 16);
            foreach (char raw in text)
            {
                char ch = raw;
                if (ch == '\r') { ch = '\n'; _prevCr = true; }
                else if (ch == '\n') { if (_prevCr) { _prevCr = false; continue; } }   // LF of a CR+LF pair
                else _prevCr = false;

                if (ch != '\n' && ch != '\t' && char.IsControl(ch)) continue;   // hide other control characters

                if (_lineStart && chkTimestamp.IsChecked == true)
                    sb.Append(DateTime.Now.ToString("HH:mm:ss.fff -> "));
                sb.Append(ch);
                _lineStart = ch == '\n';
            }

            txtLog.AppendText(sb.ToString());
            if (txtLog.Text.Length > MaxChars)
                txtLog.Text = txtLog.Text.Substring(txtLog.Text.Length - MaxChars / 2);
            if (chkAutoscroll.IsChecked == true) txtLog.ScrollToEnd();
        }

        private void btnClear_Click(object sender, RoutedEventArgs e)
        {
            txtLog.Clear();
            _lineStart = true;
        }

        // ---------------- send ----------------
        private void txtSend_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { Send(); e.Handled = true; }
        }

        private void btnSend_Click(object sender, RoutedEventArgs e) => Send();

        private void Send()
        {
            if (_port == null || !_port.IsOpen) return;
            string ending = cbEnding.SelectedIndex switch { 1 => "\n", 2 => "\r", 3 => "\r\n", _ => "" };
            try
            {
                _port.Write(txtSend.Text + ending);
                txtSend.Clear();
            }
            catch (Exception ex)
            {
                Disconnect("Gagal mengirim: " + ex.Message);
            }
        }
    }
}
