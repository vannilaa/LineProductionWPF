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
        // IDEA, NOT BUILT (Sub Assy only, agreed with the owner, not decided in detail):
        // Container view = several Sub Assy lines on one screen, one operator per line, one shared scan box. The ESP gets one
        // push button per line (4, fewer when fewer Sub Assy lines run that day), all on THIS ONE COM port. A press sends one
        // text line, e.g. "BTN A" / "BTN B" (or "A"), ended with the line ending chosen in Pengaturan. Here the text should be
        // split into lines (the port can deliver half a line, see ReadExisting) and each complete line raised as an event,
        // e.g. ButtonPressed(char button). The Container host maps button A = slot 1, B = slot 2, ... and does for that slot
        // what Cetak Ulang's first print does (print the label of the last closed box of that line that is still unprinted).
        // Today this port is display-only: nothing is sent or acted on. Normal (non Sub Assy) lines must not react to it.
        // Open points: the exact text the ESP sends, button debounce (ignore a repeat within ~1 s), and what a press does when
        // that line has no unprinted box (show a notice in that panel, print nothing).
        private void Port_DataReceived(object sender, SerialDataReceivedEventArgs e)
        {
            var port = (SerialPort)sender;
            string text;
            try { text = port.ReadExisting(); }
            catch { return; }   // closed or unplugged meanwhile
            if (text.Length == 0) return;
            Dispatcher.BeginInvoke(new Action(() => { if (ReferenceEquals(_port, port)) Append(text); }));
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
