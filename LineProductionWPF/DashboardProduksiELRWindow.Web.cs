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
    // Production website tab (WebView2): create, retry, reset and position the browser.
    public partial class DashboardProduksiELRWindow
    {
        // ---------------- Tampilan Web: the production website filtered on the picked line ----------------
        // Read-only display: clicks, selection, context menu, new windows and navigation away are blocked; only scrolling works.
        // Never throws: any failure (runtime missing, browser process crash, site unreachable) shows a message and retries.
        private WebView2? _web;
        private string _webLoaded = "";     // address the web view was last told to open
        private string _webWanted = "";     // address it should show (newest request wins)
        private bool _webBusy;
        private const double WebZoom = 0.75;   // 75 %
        private readonly DispatcherTimer _webRetry = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        private bool _webRetryHooked;

        // Runs in every page: swallow mouse / keyboard actions that could click a link or button, and make text unselectable.
        // Mouse wheel, touch and scroll bars are not affected, so scrolling still works.
        private const string WebLockScript = @"(function () {
            var stop = function (e) { e.preventDefault(); e.stopPropagation(); e.stopImmediatePropagation(); };
            ['click','dblclick','auxclick','contextmenu','mousedown','mouseup','pointerdown','pointerup','dragstart','selectstart','submit']
                .forEach(function (t) { document.addEventListener(t, stop, true); });
            document.addEventListener('keydown', function (e) { if (e.key === 'Tab' || e.key === 'Enter') stop(e); }, true);
            var st = document.createElement('style');
            st.textContent = '*{user-select:none!important;-webkit-user-select:none!important;cursor:default!important}' +
                             'a,button,input,select,textarea,label{pointer-events:none!important}';
            (document.head || document.documentElement).appendChild(st);
        })();";

        // The WebView2 is a native window, so it cannot live inside the scaled tree (its window would keep the unscaled size).
        // It sits in fitHost (not scaled) on top of the webHost placeholder and is moved / sized to cover exactly the
        // placeholder's on-screen rectangle. It is hidden whenever the web tab is not showing.
        private Rect _webRect = Rect.Empty;

        private void UpdateWebBounds()
        {
            if (_web == null) return;
            try
            {
                bool show = webHost.IsVisible && webHost.ActualWidth > 0 && webHost.ActualHeight > 0;
                var vis = show ? Visibility.Visible : Visibility.Collapsed;
                if (_web.Visibility != vis) _web.Visibility = vis;
                if (!show) return;

                Rect r = webHost.TransformToAncestor(fitHost).TransformBounds(new Rect(0, 0, webHost.ActualWidth, webHost.ActualHeight));
                if (r == _webRect) return;   // unchanged: do not trigger another layout pass
                _webRect = r;
                _web.Margin = new Thickness(Math.Round(r.X), Math.Round(r.Y), 0, 0);
                _web.Width = Math.Round(r.Width);
                _web.Height = Math.Round(r.Height);
            }
            catch (InvalidOperationException) { }   // placeholder not connected to the window yet
        }

        private void tabMain_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, tabMain)) return;   // ignore selection changes of grids / combo boxes inside the tabs
            if (ReferenceEquals(tabMain.SelectedItem, tabWeb)) _ = ShowWebAsync();
        }

        private void ShowWebMessage(string text)
        {
            txtWebInfo.Text = text;
            txtWebInfo.Visibility = Visibility.Visible;
        }

        private void ScheduleWebRetry()
        {
            if (!_webRetryHooked)
            {
                _webRetryHooked = true;
                _webRetry.Tick += (s, e) =>
                {
                    _webRetry.Stop();
                    if (ReferenceEquals(tabMain.SelectedItem, tabWeb)) _ = ShowWebAsync();
                };
            }
            _webRetry.Stop();
            _webRetry.Start();
        }

        /// <summary>Throws the web view away; the next ShowWebAsync builds a fresh one.</summary>
        private void ResetWeb()
        {
            if (_web != null)
            {
                try { fitHost.Children.Remove(_web); } catch { }
                _webRect = Rect.Empty;
                try { _web.Dispose(); } catch { }
                _web = null;
            }
            _webLoaded = "";
        }

        private async Task EnsureWebAsync()
        {
            if (_web != null && _web.CoreWebView2 != null) return;
            ResetWeb();   // nothing, or a half-made control

            var web = new WebView2
            {
                CreationProperties = new CoreWebView2CreationProperties
                {
                    // the default folder (next to the .exe) may not be writable
                    UserDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LineProductionWPF", "WebView2")
                }
            };
            web.HorizontalAlignment = HorizontalAlignment.Left;   // positioned by UpdateWebBounds (Margin + Width + Height)
            web.VerticalAlignment = VerticalAlignment.Top;
            web.Visibility = Visibility.Collapsed;                // shown once it has been placed over webHost
            _web = web;
            fitHost.Children.Add(web);
            UpdateWebBounds();
            await web.EnsureCoreWebView2Async();
            ApplyFit(new Size(fitHost.ActualWidth, fitHost.ActualHeight));   // match the web page zoom to the UI scale

            CoreWebView2 core = web.CoreWebView2;
            var st = core.Settings;
            st.AreDefaultContextMenusEnabled = false;
            st.AreDevToolsEnabled = false;
            st.IsStatusBarEnabled = false;
            st.IsZoomControlEnabled = false;
            st.IsPinchZoomEnabled = false;
            st.IsSwipeNavigationEnabled = false;
            st.AreBrowserAcceleratorKeysEnabled = false;
            st.IsGeneralAutofillEnabled = false;
            st.IsPasswordAutosaveEnabled = false;
            await core.AddScriptToExecuteOnDocumentCreatedAsync(WebLockScript);

            core.NewWindowRequested += (s, a) => a.Handled = true;   // no pop-ups

            core.NavigationStarting += (s, a) =>
            {
                // only the wanted page (same host + path, the filter may differ) may load; links to anywhere else are cancelled
                try
                {
                    if (Uri.TryCreate(a.Uri, UriKind.Absolute, out Uri? to) && Uri.TryCreate(_webWanted, UriKind.Absolute, out Uri? want) &&
                        (!to.Authority.Equals(want.Authority, StringComparison.OrdinalIgnoreCase) || to.AbsolutePath != want.AbsolutePath))
                        a.Cancel = true;
                }
                catch { /* let it through */ }
            };

            web.NavigationCompleted += (s, a) =>
            {
                if (a.IsSuccess)
                {
                    txtWebInfo.Visibility = Visibility.Collapsed;
                    web.ZoomFactor = WebZoom * scale.ScaleX;   // keep 75 % (times the UI scale) after every page load
                }
                else if (a.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)   // "canceled" = a newer address replaced this one
                {
                    _webLoaded = "";
                    ShowWebMessage("Halaman web tidak bisa dimuat (" + a.WebErrorStatus + "). Mencoba lagi...");
                    ScheduleWebRetry();
                }
            };

            core.ProcessFailed += (s, a) =>
            {
                // the browser or its renderer died or hung: build a new web view
                ResetWeb();
                ShowWebMessage("Tampilan web berhenti (" + a.ProcessFailedKind + "). Memuat ulang...");
                ScheduleWebRetry();
            };

            web.ZoomFactor = WebZoom * scale.ScaleX;
        }

        private async Task ShowWebAsync()
        {
            try
            {
                if (_line == null)
                {
                    ShowWebMessage("Pilih line dulu.");
                    return;
                }

                _webWanted = SchedulerDb.BuildWebUrl(_line);   // newest request always wins
                if (_webBusy) return;   // the running call picks up the newer address in its loop below

                _webBusy = true;
                try
                {
                    while (true)
                    {
                        string url = _webWanted;
                        await EnsureWebAsync();
                        if (_webLoaded != url)
                        {
                            _webLoaded = url;
                            _web!.CoreWebView2.Navigate(url);
                        }
                        if (url == _webWanted) break;   // nothing newer came in meanwhile
                    }
                }
                finally
                {
                    _webBusy = false;
                }
            }
            catch (Exception ex)
            {
                ResetWeb();
                ShowWebMessage("Tampilan web tidak bisa dibuka (WebView2 Runtime belum terpasang?).\n" + ex.Message +
                               "\n\nMencoba lagi otomatis...");
                ScheduleWebRetry();
            }
        }
    }
}
