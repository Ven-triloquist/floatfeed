using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace FloatFeed
{
    /// <summary>
    /// Side panel that shows an article: either a clean "reader view" (from the feed's own content,
    /// or simplified from the web page) or the original web page, using WebView2 (Edge).
    /// </summary>
    public partial class ReaderWindow : Window
    {
        // Links inside our generated pages that the app handles itself.
        private const string AppLinkPrefix = "https://floatfeed.invalid/";

        private readonly AppSettings _s;
        private readonly Func<Article, int, Article?> _neighbour;
        private readonly Action<Article> _onOpened;
        private readonly Action _save;

        private Article? _article;
        private Task<bool>? _init;
        private bool _webReady;
        private string _initError = "";

        private bool _inReaderDoc;          // showing our generated reader page (links open externally)
        private string? _lastDocBody;       // body of the current reader page, to re-render on theme changes
        private bool _lastDocExtracted;
        private bool _pendingExtract;       // page is loading hidden, simplify it when done
        private bool _awaitingNavStart;
        private ulong _pendingNavId;
        private int _loadId;               // goes up with every load, so late results of an earlier one are dropped
        private bool _revealPending;       // reader page is on its way; keep the old page hidden until it's there
        private ulong _revealNavId;
        private int _webSteps;              // pages the user clicked through from the article (for Back)
        private bool _ownNavPending;
        private readonly DispatcherTimer _extractTimeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };

        private bool _positioning;
        private bool _reallyClose;

        private Color _fg = Color.FromRgb(0xF2, 0xF2, 0xF2);
        private Color _accent = Color.FromRgb(0x5A, 0xA9, 0xFF);
        private Color _bg = Color.FromRgb(0x14, 0x18, 0x1F);
        private double _fontSize = 13;

        /// <summary>True while the panel sits next to the main window and follows it around.</summary>
        public bool Docked { get; set; } = true;

        public Article? Current => _article;

        public ReaderWindow(AppSettings settings, Func<Article, int, Article?> neighbour, Action<Article> onOpened, Action save)
        {
            InitializeComponent();
            _s = settings;
            _neighbour = neighbour;
            _onOpened = onOpened;
            _save = save;
            Width = _s.ReaderWidth;
            Height = _s.ReaderHeight;
            _extractTimeout.Tick += async (_, __) =>
            {
                _extractTimeout.Stop();
                if (_pendingExtract)
                {
                    _pendingExtract = false;
                    await TryExtractAsync();
                }
            };
            UpdateButtons();
        }

        // ------------------------------------------------------------ appearance

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            try
            {
                // Windows 11: ask for rounded corners on this borderless window (ignored on Windows 10).
                var hwnd = new WindowInteropHelper(this).Handle;
                int round = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int));
            }
            catch (Exception) { /* not supported */ }
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WndProc);

            _settleTimer.Tick += (_, __) => { _settleTimer.Stop(); Redock(); };
            _lateSettleTimer.Tick += (_, __) => { _lateSettleTimer.Stop(); Redock(); };
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }

        private const int WM_WINDOWPOSCHANGED = 0x0047, WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232;
        private bool _userSizing;

        // Windows moves windows by itself when monitors sleep, wake or reconnect, and may move only this one.
        private readonly DispatcherTimer _settleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        private readonly DispatcherTimer _lateSettleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };

        private void Redock()
        {
            if (IsVisible && !_userSizing && !_dragging && Owner != null) DockTo(Owner);
        }

        private void RedockAfterDisplayChange()
        {
            // These events can arrive on another thread, and Windows can still move windows afterwards: settle twice.
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                _settleTimer.Stop(); _settleTimer.Start();
                _lateSettleTimer.Stop(); _lateSettleTimer.Start();
            }));
        }

        private void OnDisplaySettingsChanged(object? sender, EventArgs e) => RedockAfterDisplayChange();

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock) RedockAfterDisplayChange();
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume) RedockAfterDisplayChange();
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_ENTERSIZEMOVE) _userSizing = true;
            else if (msg == WM_EXITSIZEMOVE) _userSizing = false;
            else if (msg == WM_WINDOWPOSCHANGED && _s.AnchorReader && IsVisible && !_positioning && !_userSizing)
            {
                // Something other than DockTo moved an anchored panel: bring it back once things are quiet.
                _settleTimer.Stop();
                _settleTimer.Start();
            }

            // After the user resizes an anchored panel (say from the edge next to the widget),
            // put it back beside the widget at its new size.
            if (msg == WM_EXITSIZEMOVE && _s.AnchorReader && Owner != null)
                _ = Dispatcher.BeginInvoke(new Action(() => { if (Owner != null) DockTo(Owner); }), DispatcherPriority.Background);
            return IntPtr.Zero;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        private static SolidColorBrush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private static bool IsDark(Color c) => (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) < 140;

        public void ApplyTheme(Color fg, Color accent, Color bg, double fontSize, bool topmost)
        {
            bool changed = fg != _fg || accent != _accent || bg != _bg || Math.Abs(fontSize - _fontSize) > 0.01;
            _fg = fg;
            _accent = accent;
            _bg = bg;
            _fontSize = fontSize;

            Resources["Fg"] = Frozen(fg);
            Resources["FgDim"] = Frozen(Color.FromArgb(0xB8, fg.R, fg.G, fg.B));
            Resources["Accent"] = Frozen(accent);
            Background = Frozen(bg);
            Topmost = topmost;

            SetPageBackground(readerPage: _inReaderDoc || !IsVisible);
            ApplyColorScheme();
            UpdateButtons();

            if (changed && IsVisible && _inReaderDoc && _article != null && _lastDocBody != null)
                ShowReaderDoc(_article, _lastDocBody, _lastDocExtracted);
        }

        /// <summary>
        /// Our reader page uses the theme colour; real web pages get white, like a normal browser,
        /// because many sites don't paint a background and would otherwise show dark text on dark.
        /// </summary>
        private void SetPageBackground(bool readerPage)
        {
            var c = readerPage ? _bg : Colors.White;
            Web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, c.R, c.G, c.B);
        }

        private void ApplyColorScheme()
        {
            if (!_webReady || Web.CoreWebView2 == null) return;
            try
            {
                Web.CoreWebView2.Profile.PreferredColorScheme = IsDark(_bg)
                    ? CoreWebView2PreferredColorScheme.Dark
                    : CoreWebView2PreferredColorScheme.Light;
            }
            catch (Exception) { /* older runtime */ }
        }

        // ------------------------------------------------------------ docking

        // Docking works in physical screen pixels (straight from Windows), so display scaling
        // such as 125% or 150% can't put the panel in the wrong place.

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        private const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
        private double _dockW, _dockH;   // size (DIPs) DockTo last picked, so it isn't saved as the user's choice
        private int _side;               // side of the widget the panel sits on: -1 left, +1 right, 0 not chosen yet

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
        private const uint SWP_NOSIZE = 0x0001;

        // Dragging the header of an anchored panel moves the widget; the panel follows it.
        private bool _dragging;
        private POINT _dragFrom;
        private RECT _ownerFrom;

        private static double ScaleOf(IntPtr hwnd, Visual fallback)
        {
            try
            {
                uint d = GetDpiForWindow(hwnd);
                if (d > 0) return d / 96.0;
            }
            catch (EntryPointNotFoundException) { }
            return VisualTreeHelper.GetDpi(fallback).DpiScaleX;
        }

        /// <summary>Place the panel beside the main window, on whichever side has more room.</summary>
        public void DockTo(Window main)
        {
            if (!Docked || main.WindowState == WindowState.Minimized) return;
            var mainHwnd = new WindowInteropHelper(main).Handle;
            if (mainHwnd == IntPtr.Zero || !GetWindowRect(mainHwnd, out var mr)) return;
            var me = new WindowInteropHelper(this).EnsureHandle();

            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(MonitorFromWindow(mainHwnd, 2 /* nearest */), ref info)) return;
            var wa = info.rcWork;

            double scale = ScaleOf(mainHwnd, main);
            int gap = (int)Math.Round(8 * scale);
            int minW = (int)Math.Round(MinWidth * scale);
            int w = (int)Math.Round(Math.Max(MinWidth, _s.ReaderWidth) * scale);
            int h = Math.Min((int)Math.Round(Math.Max(MinHeight, _s.ReaderHeight) * scale), wa.Bottom - wa.Top);

            int spaceLeft = mr.Left - gap - wa.Left;
            int spaceRight = wa.Right - mr.Right - gap;
            // Stay on the side the panel is already on while it still fits there, so it doesn't
            // jump across when the widget is moved past the middle of the screen.
            bool onLeft;
            if (_side < 0 && spaceLeft >= minW) onLeft = true;
            else if (_side > 0 && spaceRight >= minW) onLeft = false;
            else onLeft = spaceLeft >= spaceRight;
            _side = onLeft ? -1 : 1;
            int space = onLeft ? spaceLeft : spaceRight;
            if (w > space && space >= minW) w = space;
            w = Math.Min(w, wa.Right - wa.Left);

            int x = onLeft ? mr.Left - gap - w : mr.Right + gap;
            x = Math.Max(wa.Left, Math.Min(x, wa.Right - w));
            int y = Math.Max(wa.Top, Math.Min(mr.Top, wa.Bottom - h));

            _dockW = w / scale;
            _dockH = h / scale;
            _positioning = true;
            try
            {
                if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
                // Moving to a monitor with other scaling makes WPF resize the window again on arrival,
                // so check where it ended up and place it a second time if needed.
                for (int i = 0; i < 2; i++)
                {
                    if (GetWindowRect(me, out var now) && now.Left == x && now.Top == y
                        && now.Right - now.Left == w && now.Bottom - now.Top == h) break;
                    SetWindowPos(me, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
                }
            }
            finally
            {
                _positioning = false;
            }
        }

        /// <summary>True when the panel covers part of the main window.</summary>
        public bool Overlaps(Window main)
        {
            var a = new WindowInteropHelper(main).Handle;
            var b = new WindowInteropHelper(this).Handle;
            if (a == IntPtr.Zero || b == IntPtr.Zero) return false;
            if (!GetWindowRect(a, out var ra) || !GetWindowRect(b, out var rb)) return false;
            return ra.Left < rb.Right && rb.Left < ra.Right && ra.Top < rb.Bottom && rb.Top < ra.Bottom;
        }

        private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // Only remember sizes the user drags to, not the ones DockTo picks to fit the screen.
            if (_positioning || !IsVisible || Mouse.LeftButton != MouseButtonState.Pressed) return;
            if (Math.Abs(ActualWidth - _dockW) < 2 && Math.Abs(ActualHeight - _dockH) < 2) return;
            _s.ReaderWidth = Math.Round(ActualWidth);
            _s.ReaderHeight = Math.Round(ActualHeight);
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                Docked = true;
                if (Owner != null) DockTo(Owner);
                return;
            }
            if (e.ButtonState != MouseButtonState.Pressed) return;

            if (_s.AnchorReader)
            {
                // Anchored: never pull the panel loose. Move the widget instead and the panel comes along.
                Docked = true;
                if (Owner == null || sender is not UIElement header) return;
                var ownerHwnd = new WindowInteropHelper(Owner).Handle;
                if (ownerHwnd == IntPtr.Zero || !GetCursorPos(out _dragFrom) || !GetWindowRect(ownerHwnd, out _ownerFrom)) return;
                _dragging = header.CaptureMouse();
                e.Handled = true;
                return;
            }

            // Compare real screen positions: WPF's Left/Top can lag behind after DockTo moves the window.
            var me = new WindowInteropHelper(this).Handle;
            if (!GetWindowRect(me, out var before)) return;
            try { DragMove(); } catch (InvalidOperationException) { return; }
            if (!GetWindowRect(me, out var after)) return;
            // A click with a slight wobble shouldn't count as "I moved it myself".
            double limit = 12 * ScaleOf(me, this);
            if (Math.Abs(after.Left - before.Left) > limit || Math.Abs(after.Top - before.Top) > limit) Docked = false;
            else if (Owner != null) DockTo(Owner);
        }

        private void Header_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragging || Owner == null) return;
            if (e.LeftButton != MouseButtonState.Pressed) { EndHeaderDrag(sender); return; }
            var ownerHwnd = new WindowInteropHelper(Owner).Handle;
            if (ownerHwnd == IntPtr.Zero || !GetCursorPos(out var p)) return;
            // Physical pixels throughout; moving the widget fires its LocationChanged, which re-docks this panel.
            SetWindowPos(ownerHwnd, IntPtr.Zero,
                         _ownerFrom.Left + (p.X - _dragFrom.X), _ownerFrom.Top + (p.Y - _dragFrom.Y),
                         0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }

        private void Header_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => EndHeaderDrag(sender);

        private void Header_LostMouseCapture(object sender, MouseEventArgs e) => _dragging = false;

        private void EndHeaderDrag(object sender)
        {
            if (!_dragging) return;
            _dragging = false;
            (sender as UIElement)?.ReleaseMouseCapture();
            if (Owner != null) DockTo(Owner);
        }

        // ------------------------------------------------------------ opening articles

        public async void Open(Article a)
        {
            // Second click of a double-click: this article is already on its way.
            if (a == _article && IsVisible && (_pendingExtract || _init?.IsCompleted == false))
            {
                Activate();
                return;
            }
            int id = ++_loadId;
            _article = a;
            _onOpened(a);
            UpdateHeader();
            UpdateButtons();
            if (!IsVisible)
            {
                Show();
                // Windows can still adjust a window as it first appears; settle the position once it's up.
                if (Docked && Owner != null)
                    _ = Dispatcher.BeginInvoke(new Action(() => { if (Owner != null) DockTo(Owner); }), DispatcherPriority.Loaded);
            }
            Activate();

            _init ??= InitWebAsync();
            _webReady = await _init;
            if (_article != a || id != _loadId) return;   // user moved on while WebView2 was starting
            Load(a);
        }

        private async Task<bool> InitWebAsync()
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                          "FloatFeed", "WebView2");
                var env = await CoreWebView2Environment.CreateAsync(null, dir);
                await Web.EnsureCoreWebView2Async(env);
                var core = Web.CoreWebView2;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsGeneralAutofillEnabled = false;
                core.Settings.IsPasswordAutosaveEnabled = false;
                core.NavigationStarting += Core_NavigationStarting;
                core.NavigationCompleted += Core_NavigationCompleted;
                core.DOMContentLoaded += (_, e) => Reveal(e.NavigationId);
                core.NewWindowRequested += Core_NewWindowRequested;
                core.HistoryChanged += (_, __) => UpdateButtons();
                _webReady = true;
                ApplyColorScheme();
                return true;
            }
            catch (Exception ex)
            {
                _initError = ex.Message;
                return false;
            }
        }

        private static bool IsWebLink(string? url) =>
            !string.IsNullOrWhiteSpace(url) &&
            (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

        private void Load(Article a)
        {
            _loadId++;
            _pendingExtract = false;
            _awaitingNavStart = false;
            _pendingNavId = 0;
            _revealPending = false;
            _extractTimeout.Stop();
            SetStatus("");

            if (!_webReady)
            {
                ShowFallback(a);
                return;
            }

            bool hasLink = IsWebLink(a.Link);
            if (!hasLink || (_s.ReaderView && a.HasFullContent))
            {
                // The feed has the whole article (or there's no page to load): show it straight away.
                ShowReaderDoc(a, string.IsNullOrWhiteSpace(a.ContentHtml) ? a.Summary : a.ContentHtml, extracted: false);
            }
            else if (_s.ReaderView)
            {
                // Load the page out of sight, then simplify it.
                ShowInfo(a, "Loading reader view…", a.Preview, showBrowserButton: false);
                _pendingExtract = true;
                _awaitingNavStart = true;
                NavigateWeb(a.Link, visible: false);
                _extractTimeout.Start();
            }
            else
            {
                NavigateWeb(a.Link, visible: true);
            }
        }

        private void NavigateWeb(string url, bool visible)
        {
            _inReaderDoc = false;
            _revealPending = false;
            _lastDocBody = null;
            _webSteps = 0;
            _ownNavPending = true;   // WebView2 reports API navigations as "user initiated"; don't count this one
            SetPageBackground(readerPage: false);
            SetWebVisible(visible);
            if (visible) SetStatus("Loading…");
            try
            {
                Web.CoreWebView2.Navigate(url);
            }
            catch (Exception ex)
            {
                SetStatus("Couldn't open the page: " + ex.Message);
            }
            UpdateButtons();
        }

        private void SetWebVisible(bool visible)
        {
            Web.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
            InfoPanel.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ShowInfo(Article a, string status, string body, bool showBrowserButton)
        {
            InfoTitle.Text = a.Title;
            InfoMeta.Text = MetaLine(a);
            InfoStatus.Text = status;
            InfoStatus.Visibility = string.IsNullOrEmpty(status) ? Visibility.Collapsed : Visibility.Visible;
            InfoBody.Text = body;
            InfoBody.FontSize = _fontSize + 2;
            InfoBody.LineHeight = (_fontSize + 2) * 1.6;
            InfoBrowserButton.Visibility = showBrowserButton && IsWebLink(a.Link) ? Visibility.Visible : Visibility.Collapsed;
            InfoPanel.ScrollToTop();
            SetWebVisible(false);
        }

        private void ShowFallback(Article a)
        {
            string text = FeedService.HtmlToText(a.ContentHtml);
            if (text.Length == 0) text = a.Summary;
            ShowInfo(a,
                "The page viewer needs the Microsoft Edge WebView2 Runtime, which isn't available on this PC" +
                (string.IsNullOrEmpty(_initError) ? "" : " (" + _initError + ")") +
                ". Showing the text from the feed instead.",
                text, showBrowserButton: true);
        }

        private static string MetaLine(Article a) =>
            a.Source + (a.Published.HasValue ? "  ·  " + a.FullDate : "");

        // ------------------------------------------------------------ reader page

        private static readonly Regex ScriptOrStyle = new Regex(@"<(script|style|noscript)\b[^>]*>.*?</\1\s*>",
            RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

        // "Follow this topic / author" boxes some feeds (e.g. The Verge) put in front of the article.
        private static readonly Regex FollowBoxes = new Regex(
            @"<li\b[^>]*>(?:(?!</li>).)*?Posts (?:from|by) this (?:topic|author) will be added to your daily email digest(?:(?!</li>).)*?</li>",
            RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        private static readonly Regex EmptyLists = new Regex(@"<(ul|ol)\b[^>]*>\s*</\1>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static string Css(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

        private void ShowReaderDoc(Article a, string bodyHtml, bool extracted)
        {
            _lastDocBody = bodyHtml;
            _lastDocExtracted = extracted;

            string body = bodyHtml ?? "";
            if (!body.Contains('<'))
            {
                // Plain text: turn line breaks into paragraphs.
                var paras = body.Replace("\r", "").Split(new[] { "\n\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                body = string.Concat(Array.ConvertAll(paras, p => "<p>" + WebUtility.HtmlEncode(p.Trim()) + "</p>"));
            }
            body = ScriptOrStyle.Replace(body, "");
            body = FollowBoxes.Replace(body, "");
            body = EmptyLists.Replace(body, "");

            string hero = a.HasImage && body.IndexOf("<img", StringComparison.OrdinalIgnoreCase) < 0
                ? $"<img class=\"hero\" src=\"{WebUtility.HtmlEncode(a.ImageUrl)}\" alt=\"\">"
                : "";
            bool hasLink = IsWebLink(a.Link);
            string baseTag = hasLink ? $"<base href=\"{WebUtility.HtmlEncode(a.Link)}\">" : "";
            string note = !hasLink ? ""
                : extracted
                    ? $"Reader view, simplified from the web page. Something missing? <a href=\"{AppLinkPrefix}web\">Show the original page</a> · <a href=\"{AppLinkPrefix}browser\">Open in your browser</a>"
                    : $"From the feed. <a href=\"{AppLinkPrefix}web\">Show the original page</a> · <a href=\"{AppLinkPrefix}browser\">Open in your browser</a>";

            string scheme = IsDark(_bg) ? "dark" : "light";
            double px = Math.Round(_fontSize + 3);

            string page = $$"""
                <!doctype html>
                <html><head><meta charset="utf-8">
                <meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src * data: blob:; media-src *; style-src 'unsafe-inline'; font-src * data:; frame-src https://www.youtube.com https://www.youtube-nocookie.com https://player.vimeo.com">
                {{baseTag}}
                <style>
                  :root { color-scheme: {{scheme}}; }
                  html, body { margin: 0; background: {{Css(_bg)}}; color: {{Css(_fg)}}; }
                  body { font: {{px}}px/1.65 "Segoe UI", system-ui, sans-serif; }
                  .wrap { max-width: 720px; margin: 0 auto; padding: 22px 28px 56px; }
                  h1 { font-size: 1.55em; line-height: 1.25; margin: 0 0 .35em; }
                  .meta { color: {{Css(_accent)}}; font-size: .82em; margin-bottom: 1.4em; }
                  a { color: {{Css(_accent)}}; }
                  img, video, iframe, figure, picture, svg { max-width: 100% !important; height: auto !important; }
                  img { border-radius: 6px; }
                  .hero { width: 100%; max-height: 380px; object-fit: cover; margin-bottom: 1.2em; }
                  figure { margin: 1.2em 0; }
                  figcaption { font-size: .82em; opacity: .7; margin-top: .3em; }
                  blockquote { border-left: 3px solid {{Css(_accent)}}; margin: 1.2em 0; padding: .1em 0 .1em 1em; opacity: .92; }
                  pre, code { font-family: Consolas, monospace; font-size: .9em; }
                  pre { overflow: auto; padding: 10px 12px; background: rgba(127,127,127,.14); border-radius: 6px; }
                  table { border-collapse: collapse; max-width: 100%; display: block; overflow-x: auto; }
                  td, th { border: 1px solid rgba(127,127,127,.3); padding: 4px 8px; }
                  hr { border: 0; border-top: 1px solid rgba(127,127,127,.3); }
                  .note { opacity: .75; font-size: .82em; border-top: 1px solid rgba(127,127,127,.3); margin-top: 2.4em; padding-top: 1em; }
                </style></head>
                <body><div class="wrap">
                <h1>{{WebUtility.HtmlEncode(a.Title)}}</h1>
                <div class="meta">{{WebUtility.HtmlEncode(MetaLine(a))}}</div>
                {{hero}}
                <div class="content">{{body}}</div>
                <div class="note">{{note}}</div>
                </div></body></html>
                """;

            // NavigateToString is limited to 2 MB; very large articles just open as the web page.
            if (page.Length > 1_900_000 && hasLink)
            {
                NavigateWeb(a.Link, visible: true);
                return;
            }

            _pendingExtract = false;
            _awaitingNavStart = false;
            _extractTimeout.Stop();
            // The original web page may still be loaded: keep it out of sight until the reader page replaces it.
            if (!_inReaderDoc || Web.Visibility != Visibility.Visible)
            {
                ShowInfo(a, "Loading reader view…", a.Preview, showBrowserButton: false);
                _revealNavId = 0;
                _revealPending = true;
            }
            _inReaderDoc = true;
            SetPageBackground(readerPage: true);
            try
            {
                Web.CoreWebView2.NavigateToString(page);
            }
            catch (Exception ex)
            {
                _revealPending = false;
                SetStatus("Couldn't show the article: " + ex.Message);
            }
            UpdateButtons();
        }

        // A small, self-contained "reader mode": find the block with the most paragraph text
        // and copy its paragraphs, headings, lists, quotes and pictures.
        private const string ExtractScript = """
            (() => {
              const SKIP = new Set(['SCRIPT','STYLE','NOSCRIPT','NAV','ASIDE','FOOTER','HEADER','FORM','BUTTON','SVG','IFRAME','INPUT','SELECT','TEXTAREA','DIALOG','LINK','META']);
              const KEEP = new Set(['P','H2','H3','H4','H5','H6','UL','OL','BLOCKQUOTE','PRE','FIGURE','PICTURE','TABLE','HR']);
              const JUNK = /(^|[\s_-])(share|sharing|social|related|promo|advert|advertisement|ads?|newsletter|comments?|cookie|consent|subscribe|sidebar|breadcrumbs?|recommended|outbrain|taboola|popup|modal|paywall|signup)([\s_-]|$)/i;
              const len = el => (el.textContent || '').replace(/\s+/g, ' ').trim().length;
              const pScore = el => { let n = 0; el.querySelectorAll('p').forEach(p => { const t = len(p); if (t > 30) n += t; }); return n; };

              let best = null, bestScore = 0;
              document.querySelectorAll('article, main, [role="main"], [itemprop="articleBody"]').forEach(el => {
                const s = pScore(el); if (s > bestScore) { best = el; bestScore = s; }
              });
              const scores = new Map();
              document.querySelectorAll('p').forEach(p => {
                const t = len(p); if (t < 40) return;
                const a = p.parentElement; if (!a) return;
                scores.set(a, (scores.get(a) || 0) + t);
                const b = a.parentElement; if (b) scores.set(b, (scores.get(b) || 0) + t / 2);
              });
              let alt = null, altScore = 0;
              scores.forEach((s, el) => { if (s > altScore) { alt = el; altScore = s; } });
              if (!best || bestScore < altScore * 0.6) { best = alt; bestScore = altScore; }
              if (!best || bestScore < 200) return { len: 0, html: '' };

              const abs = u => { try { return new URL(u, location.href).href; } catch (e) { return ''; } };
              const isJunk = el => {
                if (SKIP.has(el.tagName)) return true;
                if (el.hidden || el.getAttribute('aria-hidden') === 'true') return true;
                const id = (el.id || '') + ' ' + (typeof el.className === 'string' ? el.className : '');
                if (JUNK.test(id)) return true;
                const st = getComputedStyle(el);
                return st.display === 'none' || st.visibility === 'hidden';
              };
              const ALLOWED = new Set(['href','src','srcset','sizes','alt','title','colspan','rowspan','type','media','datetime']);
              const fix = n => {
                for (const at of Array.from(n.attributes)) if (!ALLOWED.has(at.name)) n.removeAttribute(at.name);
                if (n.tagName === 'A' && n.getAttribute('href')) n.setAttribute('href', abs(n.getAttribute('href')));
                if (n.tagName === 'IMG' || n.tagName === 'SOURCE') {
                  if (n.tagName === 'IMG' && n.getAttribute('src')) n.setAttribute('src', abs(n.getAttribute('src')));
                }
              };
              const copy = el => {
                const c = el.cloneNode(true);
                // Lazy-loaded images keep the real address in data-* attributes.
                const origImgs = el.querySelectorAll('img'), newImgs = c.querySelectorAll('img');
                newImgs.forEach((img, i) => {
                  const o = origImgs[i];
                  const real = (o && o.currentSrc) || img.getAttribute('data-src') || img.getAttribute('data-original') || img.getAttribute('data-lazy-src') || img.getAttribute('src') || '';
                  if (real && !real.startsWith('data:')) img.setAttribute('src', real);
                });
                c.querySelectorAll('script,style,noscript,button,form,iframe,svg,input,select,textarea').forEach(x => x.remove());
                c.querySelectorAll('*').forEach(fix);
                fix(c);
                return c;
              };
              const out = document.createElement('div');
              const walk = el => {
                for (const c of Array.from(el.children)) {
                  if (isJunk(c)) continue;
                  if (c.tagName === 'IMG') {
                    const src = c.currentSrc || c.getAttribute('data-src') || c.src;
                    if (src && !src.startsWith('data:') && (c.naturalWidth === 0 || c.naturalWidth >= 150)) {
                      const img = document.createElement('img');
                      img.setAttribute('src', abs(src));
                      img.setAttribute('alt', c.alt || '');
                      out.appendChild(img);
                    }
                    continue;
                  }
                  if (KEEP.has(c.tagName)) {
                    if (c.tagName === 'P' && len(c) === 0 && !c.querySelector('img')) continue;
                    out.appendChild(copy(c));
                    continue;
                  }
                  walk(c);
                }
              };
              walk(best);
              return { len: len(out), html: out.innerHTML };
            })()
            """;

        private async Task TryExtractAsync()
        {
            var a = _article;
            if (a == null || !_webReady) return;
            int id = _loadId;
            SetStatus("Simplifying the page…");

            string json = "null";
            try { json = await Web.CoreWebView2.ExecuteScriptAsync(ExtractScript); }
            catch (Exception) { /* page went away */ }
            if (a != _article || id != _loadId) return;

            string html = "";
            int length = 0;
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    html = doc.RootElement.GetProperty("html").GetString() ?? "";
                    length = doc.RootElement.GetProperty("len").GetInt32();
                }
            }
            catch (Exception) { /* not an object */ }

            if (length >= 400)
            {
                SetStatus("");
                ShowReaderDoc(a, html, extracted: true);
            }
            else
            {
                SetWebVisible(true);
                SetStatus("Reader view couldn't find the article text, showing the original page");
                UpdateButtons();
            }
        }

        // ------------------------------------------------------------ WebView2 events

        private void Core_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            string uri = e.Uri ?? "";

            if (uri.StartsWith(AppLinkPrefix, StringComparison.OrdinalIgnoreCase))
            {
                e.Cancel = true;
                if (_inReaderDoc && e.IsUserInitiated) HandleAppLink(uri.Substring(AppLinkPrefix.Length));
                return;
            }

            if (_inReaderDoc && IsWebLink(uri) && e.NavigationKind == CoreWebView2NavigationKind.NewDocument)
            {
                // Links inside the clean reader page open in the normal browser.
                e.Cancel = true;
                if (_ownNavPending) _ownNavPending = false;   // our own page load, overtaken by the reader page
                else if (e.IsUserInitiated && !e.IsRedirected) OpenExternal(uri);
                return;
            }

            if (_revealPending && !IsWebLink(uri)) _revealNavId = e.NavigationId;
            if (e.IsRedirected) return;   // same navigation, already counted

            if (IsWebLink(uri))
            {
                if (_ownNavPending)
                {
                    _ownNavPending = false;
                    if (_awaitingNavStart)
                    {
                        _pendingNavId = e.NavigationId;
                        _awaitingNavStart = false;
                    }
                }
                else if (!_inReaderDoc && e.IsUserInitiated && e.NavigationKind == CoreWebView2NavigationKind.NewDocument)
                {
                    _webSteps++;
                }
                else if (e.NavigationKind == CoreWebView2NavigationKind.BackOrForward && _webSteps > 0)
                {
                    _webSteps--;
                }
                _inReaderDoc = false;
                _lastDocBody = null;
                if (!_pendingExtract) SetStatus("Loading…");
            }
        }

        private async void Core_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            Reveal(e.NavigationId);
            if (_pendingExtract && e.NavigationId == _pendingNavId)
            {
                _pendingExtract = false;
                _extractTimeout.Stop();
                if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled && _article != null)
                    ShowInfo(_article, "Couldn't load the page (" + e.WebErrorStatus + ")", _article.Preview, showBrowserButton: true);
                else
                    await TryExtractAsync();
            }
            else if (!_inReaderDoc && !_pendingExtract)
            {
                if (e.IsSuccess || e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) SetStatus("");
                else SetStatus("Couldn't load the page (" + e.WebErrorStatus + ")");
            }
            UpdateButtons();
        }

        /// <summary>Show the WebView once the reader page has replaced whatever was loaded before.</summary>
        private void Reveal(ulong navigationId)
        {
            if (!_revealPending || navigationId != _revealNavId) return;
            _revealPending = false;
            SetWebVisible(true);
            UpdateButtons();
        }

        private void Core_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;   // never open extra WebView windows
            if (!e.IsUserInitiated) return;   // block pop-ups
            if (_inReaderDoc) OpenExternal(e.Uri);
            else Web.CoreWebView2.Navigate(e.Uri);
        }

        private void HandleAppLink(string action)
        {
            var a = _article;
            if (a == null) return;
            if (action.StartsWith("web", StringComparison.OrdinalIgnoreCase)) NavigateWeb(a.Link, visible: true);
            else if (action.StartsWith("browser", StringComparison.OrdinalIgnoreCase)) OpenExternal(a.Link);
        }

        private void OpenExternal(string url)
        {
            if (!IsWebLink(url)) return;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { SetStatus("Couldn't open your browser: " + ex.Message); }
        }

        // ------------------------------------------------------------ header & buttons

        private void UpdateHeader()
        {
            if (_article == null) return;
            HeaderText.Text = MetaLine(_article);
            HeaderText.ToolTip = _article.Title;
            Title = _article.Title + " - FloatFeed";
        }

        private void SetStatus(string text)
        {
            StatusText.Text = text;
            StatusText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private static void SetEnabled(UIElement b, bool on)
        {
            b.IsEnabled = on;
            b.Opacity = on ? 1 : 0.35;
        }

        private void UpdateButtons()
        {
            SetEnabled(PrevButton, _article != null && _neighbour(_article, -1) != null);
            SetEnabled(NextButton, _article != null && _neighbour(_article, +1) != null);

            bool canBack = _webReady && Web.CoreWebView2 != null && !_inReaderDoc && _article != null &&
                           _webSteps > 0 && Web.CoreWebView2.CanGoBack;
            BackButton.Visibility = canBack ? Visibility.Visible : Visibility.Collapsed;

            ReaderButton.Foreground = _s.ReaderView ? (Brush)FindResource("Accent") : (Brush)FindResource("Fg");
            ReaderButton.ToolTip = _s.ReaderView
                ? "Reader view is ON: clean text. Click to show original web pages instead."
                : "Reader view is OFF: original web pages. Click for clean, text-only articles.";
        }

        private void Prev_Click(object sender, RoutedEventArgs e) => Step(-1);
        private void Next_Click(object sender, RoutedEventArgs e) => Step(+1);

        private void Step(int dir)
        {
            if (_article == null) return;
            var n = _neighbour(_article, dir);
            if (n != null) Open(n);
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (_webReady && Web.CoreWebView2?.CanGoBack == true) Web.CoreWebView2.GoBack();
        }

        private async void Reader_Click(object sender, RoutedEventArgs e)
        {
            _s.ReaderView = !_s.ReaderView;
            _save();
            UpdateButtons();
            var a = _article;
            if (a == null || !_webReady) return;

            if (_s.ReaderView && !a.HasFullContent && !_inReaderDoc && Web.Visibility == Visibility.Visible)
            {
                // The page is already loaded: simplify it in place instead of loading it again.
                await TryExtractAsync();
            }
            else
            {
                Load(a);
            }
        }

        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            if (_article == null || string.IsNullOrEmpty(_article.Link)) return;
            try
            {
                Clipboard.SetText(_article.Link);
                SetStatus("Link copied");
            }
            catch (Exception) { /* clipboard busy */ }
        }

        private void Browser_Click(object sender, RoutedEventArgs e)
        {
            if (_article == null) return;
            // Open whatever page is showing, if the user browsed on from the article.
            string url = _article.Link;
            if (_webReady && !_inReaderDoc && IsWebLink(Web.CoreWebView2?.Source)) url = Web.CoreWebView2!.Source;
            OpenExternal(url);
        }

        private void Close_Click(object sender, RoutedEventArgs e) => HideReader();

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
            if (key == Key.Escape)
            {
                e.Handled = true;
                HideReader();
            }
            else if (alt && key == Key.Up)
            {
                e.Handled = true;
                Step(-1);
            }
            else if (alt && key == Key.Down)
            {
                e.Handled = true;
                Step(+1);
            }
        }

        // ------------------------------------------------------------ hide / close

        public void HideReader()
        {
            _loadId++;
            _revealPending = false;
            _pendingExtract = false;
            _awaitingNavStart = false;
            _extractTimeout.Stop();
            if (_webReady && Web.CoreWebView2 != null)
            {
                // Stop any audio/video and free the page.
                _inReaderDoc = false;
                try { Web.CoreWebView2.Navigate("about:blank"); } catch (Exception) { }
            }
            _article = null;
            _lastDocBody = null;
            SetStatus("");
            Hide();
            _save();
        }

        public void CloseForGood()
        {
            _reallyClose = true;
            Close();
        }

        private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_reallyClose) return;
            e.Cancel = true;   // Alt+F4 just hides the panel
            HideReader();
        }

        private void Window_Closed(object? sender, EventArgs e)
        {
            // Static events: they would keep this window alive.
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _settleTimer.Stop();
            _lateSettleTimer.Stop();
            try { Web.Dispose(); } catch (Exception) { }
        }
    }
}
