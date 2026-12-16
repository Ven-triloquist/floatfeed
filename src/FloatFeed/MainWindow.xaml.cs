using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FloatFeed
{
    public partial class MainWindow : Window
    {
        private const int MaxReadLinks = 3000;

        private AppSettings _s;
        private readonly HashSet<string> _read;
        private readonly ObservableCollection<FeedSource> _feedsView = new ObservableCollection<FeedSource>();
        private List<Article> _all = new List<Article>();
        private readonly Dictionary<string, string> _errors = new Dictionary<string, string>();
        private readonly DispatcherTimer _refreshTimer = new DispatcherTimer();
        private readonly DispatcherTimer _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        private bool _refreshing;
        private DateTime? _lastUpdated;
        private System.Windows.Forms.NotifyIcon? _tray;
        private System.Windows.Forms.ToolStripMenuItem? _trayTopmost;
        private ReaderWindow? _reader;

        private static readonly string[] TextPresets = { "#F2F2F2", "#FFE9C7", "#B3E5FC", "#C8F7C5", "#FFD54F", "#1A1A1A" };
        private static readonly string[] AccentPresets = { "#5AA9FF", "#FF8A65", "#81C784", "#BA68C8", "#FFD54F", "#F06292" };
        private static readonly string[] BgPresets = { "#14181F", "#000000", "#0D2A4A", "#1E3326", "#2A1A3A", "#F4F4F4" };

        public MainWindow()
        {
            InitializeComponent();
            _s = SettingsStore.Load();
            _read = new HashSet<string>(_s.ReadLinks, StringComparer.OrdinalIgnoreCase);

            BuildSwatches(TextSwatches, TextPresets, TextColorBox);
            BuildSwatches(AccentSwatches, AccentPresets, AccentColorBox);
            BuildSwatches(BgSwatches, BgPresets, BgColorBox);

            PlaceWindow();
            ApplyAppearance();
            SetupTray();

            _refreshTimer.Tick += async (_, __) => await RefreshAsync();
            _clockTimer.Tick += (_, __) =>
            {
                foreach (var a in _all) a.RefreshTime();
                UpdateStatus();
            };

            // The reader panel follows the widget around while it's docked.
            LocationChanged += (_, __) => { if (_reader?.IsVisible == true) _reader.DockTo(this); };
            SizeChanged += (_, __) => { if (_reader?.IsVisible == true) _reader.DockTo(this); };
        }

        // ------------------------------------------------------------------ setup

        private void PlaceWindow()
        {
            Width = _s.Width;
            Height = _s.Height;

            var vLeft = SystemParameters.VirtualScreenLeft;
            var vTop = SystemParameters.VirtualScreenTop;
            var vRight = vLeft + SystemParameters.VirtualScreenWidth;
            var vBottom = vTop + SystemParameters.VirtualScreenHeight;

            bool valid = !double.IsNaN(_s.Left) && !double.IsNaN(_s.Top)
                         && _s.Left + 80 < vRight && _s.Left + _s.Width - 80 > vLeft
                         && _s.Top >= vTop - 10 && _s.Top + 40 < vBottom;

            if (valid)
            {
                Left = _s.Left;
                Top = _s.Top;
            }
            else
            {
                var wa = SystemParameters.WorkArea;
                Left = wa.Right - Width - 24;
                Top = wa.Top + 24;
            }
        }

        private static Color ParseColor(string? hex, Color fallback)
        {
            if (string.IsNullOrWhiteSpace(hex)) return fallback;
            string h = hex.Trim();
            if (!h.StartsWith("#")) h = "#" + h;
            try
            {
                var c = (Color)ColorConverter.ConvertFromString(h);
                return Color.FromRgb(c.R, c.G, c.B);
            }
            catch (FormatException) { return fallback; }
            catch (NotSupportedException) { return fallback; }
        }

        private static bool IsValidColor(string? hex)
        {
            var probe = Color.FromArgb(1, 1, 2, 3);
            return ParseColor(hex, probe) != probe;
        }

        private static SolidColorBrush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private void ApplyAppearance()
        {
            var fg = ParseColor(_s.TextColor, Color.FromRgb(0xF2, 0xF2, 0xF2));
            var accent = ParseColor(_s.AccentColor, Color.FromRgb(0x5A, 0xA9, 0xFF));
            var bg = ParseColor(_s.BackgroundColor, Color.FromRgb(0x14, 0x18, 0x1F));

            byte alpha = (byte)Math.Round(Math.Clamp(_s.BackgroundOpacity, 0, 1) * 255);
            // Keep a 1/255 floor so the window still receives mouse input when "fully transparent".
            if (alpha == 0) alpha = 1;
            Shell.Background = Frozen(Color.FromArgb(alpha, bg.R, bg.G, bg.B));
            // Settings overlay stays nearly opaque so it's always readable.
            SettingsPanel.Background = Frozen(Color.FromArgb(0xF2, bg.R, bg.G, bg.B));

            Resources["Fg"] = Frozen(fg);
            Resources["FgDim"] = Frozen(Color.FromArgb(0xB8, fg.R, fg.G, fg.B));
            Resources["Accent"] = Frozen(accent);
            Resources["TipBg"] = Frozen(Color.FromArgb(0xF7, bg.R, bg.G, bg.B));
            Resources["SelectedBg"] = Frozen(Color.FromArgb(0x40, accent.R, accent.G, accent.B));
            Article.ClickHint = _s.OpenInReader
                ? "Click to read in the side panel  ·  Ctrl+click opens your browser"
                : "Click to open in your browser";
            _reader?.ApplyTheme(fg, accent, bg, _s.FontSize, _s.AlwaysOnTop);

            Resources["FontMain"] = _s.FontSize;
            Resources["FontSmall"] = Math.Max(9, _s.FontSize - 2);
            Resources["SummaryVisibility"] = _s.ShowSummaries ? Visibility.Visible : Visibility.Collapsed;

            if (Article.ShowDate != _s.ShowDates)
            {
                Article.ShowDate = _s.ShowDates;
                foreach (var a in _all) a.RefreshTime();
            }

            Topmost = _s.AlwaysOnTop;
            ShowInTaskbar = _s.ShowInTaskbar;
            MinButton.ToolTip = _s.ShowInTaskbar ? "Minimize" : "Hide to tray (click the tray icon to bring it back)";
            UpdatePinButton();
        }

        private void UpdatePinButton()
        {
            PinButton.Content = Topmost ? "\uE718" : "\uE77A";
            PinButton.Foreground = Topmost ? (Brush)FindResource("Accent") : (Brush)FindResource("Fg");
            PinButton.ToolTip = Topmost ? "Always on top: ON (click to turn off)" : "Always on top: OFF (click to turn on)";
            if (_trayTopmost != null) _trayTopmost.Checked = Topmost;
        }

        private void BuildSwatches(Panel panel, string[] presets, TextBox target)
        {
            foreach (var hex in presets)
            {
                var b = new Button
                {
                    Style = (Style)FindResource("Swatch"),
                    Background = Frozen(ParseColor(hex, Colors.Gray)),
                    ToolTip = hex,
                    Tag = hex,
                };
                b.Click += (_, __) => target.Text = hex;
                panel.Children.Add(b);
            }
        }

        // ------------------------------------------------------------------- tray

        private void SetupTray()
        {
            _tray = new System.Windows.Forms.NotifyIcon
            {
                Text = "FloatFeed",
                Icon = LoadTrayIcon(),
                Visible = true,
            };

            var menu = new System.Windows.Forms.ContextMenuStrip();
            menu.Items.Add("Show / hide", null, (_, __) => ToggleVisible());
            menu.Items.Add("Refresh now", null, async (_, __) => await RefreshAsync());
            _trayTopmost = new System.Windows.Forms.ToolStripMenuItem("Always on top") { Checked = Topmost };
            _trayTopmost.Click += (_, __) => Pin_Click(this, new RoutedEventArgs());
            menu.Items.Add(_trayTopmost);
            menu.Items.Add("Settings…", null, (_, __) =>
            {
                ShowFromTray();
                if (SettingsPanel.Visibility != Visibility.Visible) Settings_Click(this, new RoutedEventArgs());
            });
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add("Exit", null, (_, __) => Close());
            _tray.ContextMenuStrip = menu;

            _tray.MouseClick += (_, e) =>
            {
                if (e.Button == System.Windows.Forms.MouseButtons.Left) ToggleVisible();
            };
        }

        private static System.Drawing.Icon LoadTrayIcon()
        {
            try
            {
                var res = Application.GetResourceStream(new Uri("pack://application:,,,/app.ico"));
                if (res != null)
                {
                    using var s = res.Stream;
                    var size = System.Windows.Forms.SystemInformation.SmallIconSize;
                    return new System.Drawing.Icon(s, size.Width, size.Height);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Tray icon load failed: " + ex.Message);
            }
            return System.Drawing.SystemIcons.Application;
        }

        private void ToggleVisible()
        {
            if (IsVisible && WindowState != WindowState.Minimized) HideToTray();
            else ShowFromTray();
        }

        private void HideToTray()
        {
            if (_reader?.IsVisible == true) _reader.HideReader();
            Hide();
        }

        /// <summary>Called when FloatFeed is started again while already running.</summary>
        public void BringToFront() => ShowFromTray();

        private void ShowFromTray()
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(_s.SelectedFeed) && !_s.Feeds.Any(f => f.Url == _s.SelectedFeed))
                _s.SelectedFeed = "";
            UpdateFilterText();
            RestartRefreshTimer();
            _clockTimer.Start();
            StartUpdateChecks();
            await RefreshAsync();
        }

        private void RestartRefreshTimer()
        {
            _refreshTimer.Stop();
            _refreshTimer.Interval = TimeSpan.FromMinutes(Math.Max(1, _s.RefreshMinutes));
            _refreshTimer.Start();
        }

        private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (WindowState == WindowState.Normal)
            {
                _s.Left = Left;
                _s.Top = Top;
                _s.Width = Width;
                _s.Height = Height;
            }
            if (_reader != null)
            {
                _reader.CloseForGood();
                _reader = null;
            }
            Save();

            if (_tray != null)
            {
                _tray.Visible = false;
                _tray.Dispose();
                _tray = null;
            }
        }

        private void Save()
        {
            _s.ReadLinks = _s.ReadLinks.Count > MaxReadLinks
                ? _s.ReadLinks.Skip(_s.ReadLinks.Count - MaxReadLinks).ToList()
                : _s.ReadLinks;
            SettingsStore.Save(_s);
        }

        // --------------------------------------------------------------- fetching

        private async Task RefreshAsync()
        {
            if (_refreshing) return;
            _refreshing = true;
            RefreshButton.IsEnabled = false;
            StatusText.Text = "Refreshing…";

            try
            {
                var feeds = _s.Feeds.Where(f => f.Enabled && !string.IsNullOrWhiteSpace(f.Url)).ToList();
                var tasks = feeds.Select(async f =>
                {
                    try
                    {
                        var r = await FeedService.FetchAsync(f.Url);
                        return (feed: f, result: (FeedResult?)r, error: (string?)null);
                    }
                    catch (Exception ex)
                    {
                        return (feed: f, result: (FeedResult?)null, error: (string?)ex.Message);
                    }
                }).ToList();

                var results = await Task.WhenAll(tasks);

                _errors.Clear();
                var collected = new List<Article>();
                foreach (var (feed, result, error) in results)
                {
                    if (result == null)
                    {
                        _errors[feed.Display] = error ?? "failed";
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(feed.Name) && !string.IsNullOrWhiteSpace(result.Title))
                        feed.Name = result.Title;
                    foreach (var a in result.Articles)
                    {
                        a.Source = feed.Display;
                        a.IsRead = !string.IsNullOrEmpty(a.Link) && _read.Contains(a.Link);
                        collected.Add(a);
                    }
                }

                _all = collected
                    .GroupBy(a => string.IsNullOrEmpty(a.Link) ? a.Source + "|" + a.Title : a.Link, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .OrderByDescending(a => a.Published ?? DateTimeOffset.MinValue)
                    .ToList();

                _lastUpdated = DateTime.Now;
                ShowArticles(keepScroll: true);
            }
            finally
            {
                _refreshing = false;
                RefreshButton.IsEnabled = true;
                UpdateStatus();
            }
        }

        private void ShowArticles(bool keepScroll)
        {
            var sv = FindScrollViewer(ArticleList);
            double offset = keepScroll && sv != null ? sv.VerticalOffset : 0;

            IEnumerable<Article> items = _all;
            if (!string.IsNullOrEmpty(_s.SelectedFeed))
                items = items.Where(a => a.SourceUrl == _s.SelectedFeed);
            var list = items.Take(Math.Max(10, _s.MaxArticles)).ToList();

            ArticleList.ItemsSource = list;

            // Keep the article that's open in the reader highlighted (and its prev/next working) after a refresh.
            if (_reader?.IsVisible == true && _reader.Current is Article cur && !string.IsNullOrEmpty(cur.Link))
                ArticleList.SelectedItem = list.FirstOrDefault(x => string.Equals(x.Link, cur.Link, StringComparison.OrdinalIgnoreCase));

            if (list.Count == 0)
            {
                EmptyText.Text = _s.Feeds.Count == 0
                    ? "No feeds yet.\nOpen settings (gear icon) to add one."
                    : _errors.Count > 0 ? "Couldn't load any articles.\nCheck your connection or feed URLs." : "No articles.";
                EmptyText.Visibility = Visibility.Visible;
            }
            else
            {
                EmptyText.Visibility = Visibility.Collapsed;
            }

            if (sv != null)
            {
                if (keepScroll && offset > 0)
                    Dispatcher.BeginInvoke(new Action(() => sv.ScrollToVerticalOffset(offset)), DispatcherPriority.Loaded);
                else
                    sv.ScrollToTop();
            }
        }

        private void UpdateStatus()
        {
            if (_refreshing) return;
            int unread = (ArticleList.ItemsSource as IEnumerable<Article>)?.Count(a => !a.IsRead) ?? 0;
            string text = _lastUpdated.HasValue
                ? $"Updated {_lastUpdated.Value:HH:mm}  ·  {unread} unread"
                : "Not updated yet";
            if (_errors.Count > 0)
            {
                text += $"  ·  {_errors.Count} feed(s) failed";
                StatusText.ToolTip = string.Join("\n", _errors.Select(kv => kv.Key + ": " + kv.Value));
            }
            else
            {
                StatusText.ToolTip = null;
            }
            StatusText.Text = text;

            if (_tray != null)
            {
                string tip = $"FloatFeed - {unread} unread";
                _tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            }
        }

        private static ScrollViewer? FindScrollViewer(DependencyObject root)
        {
            if (root is ScrollViewer sv) return sv;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
                if (found != null) return found;
            }
            return null;
        }

        // --------------------------------------------------------------- articles

        private void Article_Click(object sender, MouseButtonEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is not Article a) return;
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            if (_s.OpenInReader && !ctrl) OpenInReader(a);
            else OpenInBrowser(a);
        }

        private void OpenInBrowser(Article a)
        {
            if (string.IsNullOrWhiteSpace(a.Link)) return;
            try
            {
                Process.Start(new ProcessStartInfo(a.Link) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                StatusText.Text = "Couldn't open link: " + ex.Message;
                return;
            }
            SetRead(a, true);
            if (_reader?.IsVisible != true) ArticleList.SelectedItem = null;
        }

        // ------------------------------------------------------------- reader panel

        private ReaderWindow Reader()
        {
            if (_reader == null)
            {
                _reader = new ReaderWindow(_s, Neighbour, OnReaderOpened, Save) { Owner = this };
                _reader.IsVisibleChanged += (_, __) =>
                {
                    if (_reader != null && !_reader.IsVisible) ArticleList.SelectedItem = null;
                };
                ApplyAppearance();   // pushes colours, font size and topmost to the panel
            }
            return _reader;
        }

        private void OpenInReader(Article a)
        {
            var r = Reader();
            // Re-dock when opening fresh, or when the panel has ended up on top of the widget.
            if (!r.IsVisible || r.Overlaps(this)) r.Docked = true;
            r.DockTo(this);
            r.Open(a);
        }

        private void OnReaderOpened(Article a)
        {
            SetRead(a, true);
            ArticleList.SelectedItem = a;
            ArticleList.ScrollIntoView(a);
        }

        /// <summary>The article before (-1) or after (+1) this one in the list as currently shown.</summary>
        private Article? Neighbour(Article a, int dir)
        {
            if (ArticleList.ItemsSource is not List<Article> list) return null;
            int i = list.IndexOf(a);
            if (i < 0 && !string.IsNullOrEmpty(a.Link))
                i = list.FindIndex(x => string.Equals(x.Link, a.Link, StringComparison.OrdinalIgnoreCase));
            if (i < 0) return null;
            int j = i + dir;
            return j >= 0 && j < list.Count ? list[j] : null;
        }

        private void SetRead(Article a, bool read)
        {
            a.IsRead = read;
            if (string.IsNullOrEmpty(a.Link)) return;
            if (read)
            {
                if (_read.Add(a.Link)) _s.ReadLinks.Add(a.Link);
            }
            else
            {
                _read.Remove(a.Link);
                _s.ReadLinks.RemoveAll(l => string.Equals(l, a.Link, StringComparison.OrdinalIgnoreCase));
            }
            Save();
            UpdateStatus();
        }

        private static Article? MenuArticle(object sender)
        {
            if (sender is MenuItem mi && mi.Parent is ContextMenu cm && cm.PlacementTarget is FrameworkElement fe)
                return fe.DataContext as Article;
            return null;
        }

        private void MenuOpen_Click(object sender, RoutedEventArgs e)
        {
            var a = MenuArticle(sender);
            if (a != null) OpenInBrowser(a);
        }

        private void MenuRead_Click(object sender, RoutedEventArgs e)
        {
            var a = MenuArticle(sender);
            if (a != null) OpenInReader(a);
        }

        private void MenuCopy_Click(object sender, RoutedEventArgs e)
        {
            var a = MenuArticle(sender);
            if (a == null || string.IsNullOrEmpty(a.Link)) return;
            try { Clipboard.SetText(a.Link); } catch { /* clipboard busy */ }
        }

        private void MenuToggleRead_Click(object sender, RoutedEventArgs e)
        {
            var a = MenuArticle(sender);
            if (a != null) SetRead(a, !a.IsRead);
        }

        private void MenuMarkAllRead_Click(object sender, RoutedEventArgs e)
        {
            if (ArticleList.ItemsSource is not IEnumerable<Article> items) return;
            foreach (var a in items)
            {
                a.IsRead = true;
                if (!string.IsNullOrEmpty(a.Link) && _read.Add(a.Link)) _s.ReadLinks.Add(a.Link);
            }
            Save();
            UpdateStatus();
        }

        // ----------------------------------------------------------------- header

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch (InvalidOperationException) { }
            }
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

        private void Pin_Click(object sender, RoutedEventArgs e)
        {
            _s.AlwaysOnTop = !_s.AlwaysOnTop;
            Topmost = _s.AlwaysOnTop;
            if (_reader != null) _reader.Topmost = _s.AlwaysOnTop;
            TopmostBox.IsChecked = _s.AlwaysOnTop;
            UpdatePinButton();
            Save();
        }

        private void Min_Click(object sender, RoutedEventArgs e)
        {
            // Without a taskbar button a minimized window has nowhere to go, so hide to the tray instead.
            if (_s.ShowInTaskbar) WindowState = WindowState.Minimized;
            else HideToTray();
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        private async void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F5)
            {
                e.Handled = true;
                await RefreshAsync();
            }
            else if (e.Key == Key.Escape && SettingsPanel.Visibility == Visibility.Visible)
            {
                e.Handled = true;
                CloseSettings();
            }
            else if (e.Key == Key.Enter && SettingsPanel.Visibility != Visibility.Visible &&
                     ArticleList.SelectedItem is Article sel)
            {
                e.Handled = true;
                if (_s.OpenInReader && (Keyboard.Modifiers & ModifierKeys.Control) == 0) OpenInReader(sel);
                else OpenInBrowser(sel);
            }
        }

        private void Filter_Click(object sender, RoutedEventArgs e)
        {
            var menu = new ContextMenu { PlacementTarget = FilterButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };

            void AddItem(string header, string url)
            {
                var mi = new MenuItem { Header = header, IsCheckable = false, IsChecked = _s.SelectedFeed == url };
                mi.Click += (_, __) =>
                {
                    _s.SelectedFeed = url;
                    UpdateFilterText();
                    ShowArticles(keepScroll: false);
                    UpdateStatus();
                    Save();
                };
                menu.Items.Add(mi);
            }

            AddItem("All feeds", "");
            var enabled = _s.Feeds.Where(f => f.Enabled).ToList();
            if (enabled.Count > 0) menu.Items.Add(new Separator());
            foreach (var f in enabled) AddItem(f.Display, f.Url);

            menu.IsOpen = true;
        }

        private void UpdateFilterText()
        {
            var f = _s.Feeds.FirstOrDefault(x => x.Url == _s.SelectedFeed);
            FilterText.Text = f == null ? "All feeds" : f.Display;
        }

        // --------------------------------------------------------------- settings

        private string _feedSnapshot = "";
        private bool _loadingSettings;

        private void ColorBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_loadingSettings || !IsLoaded || sender is not TextBox box) return;
            string value = box.Text.Trim();
            if (!IsValidColor(value)) return;   // wait until it's a full, valid colour
            if (!value.StartsWith("#")) value = "#" + value;
            if (box == TextColorBox) _s.TextColor = value;
            else if (box == AccentColorBox) _s.AccentColor = value;
            else if (box == BgColorBox) _s.BackgroundColor = value;
            ApplyAppearance();
        }

        private void Settings_Click(object sender, RoutedEventArgs e)
        {
            if (SettingsPanel.Visibility == Visibility.Visible) { CloseSettings(); return; }

            _feedSnapshot = FeedKey();
            _feedsView.Clear();
            foreach (var f in _s.Feeds) _feedsView.Add(f);
            FeedList.ItemsSource = _feedsView;

            RefreshBox.Text = _s.RefreshMinutes.ToString(CultureInfo.InvariantCulture);
            MaxBox.Text = _s.MaxArticles.ToString(CultureInfo.InvariantCulture);
            OpacitySlider.Value = _s.BackgroundOpacity;
            FontSlider.Value = _s.FontSize;
            TopmostBox.IsChecked = _s.AlwaysOnTop;
            SummaryBox.IsChecked = _s.ShowSummaries;
            DatesBox.IsChecked = _s.ShowDates;
            ReaderBox.IsChecked = _s.OpenInReader;
            AnchorBox.IsChecked = _s.AnchorReader;
            AutoUpdateBox.IsChecked = _s.AutoCheckUpdates;
            ShowUpdateState();
            TaskbarBox.IsChecked = _s.ShowInTaskbar;
            _loadingSettings = true;
            TextColorBox.Text = _s.TextColor;
            AccentColorBox.Text = _s.AccentColor;
            BgColorBox.Text = _s.BackgroundColor;
            _loadingSettings = false;
            StartupBox.IsChecked = _s.StartWithWindows;
            AddFeedStatus.Text = "";
            NewFeedUrl.Text = "";
            SettingsPathText.Text = "Settings file: " + SettingsStore.ActivePath;
            UpdateSliderLabels();

            SettingsPanel.Visibility = Visibility.Visible;
        }

        private string FeedKey() =>
            string.Join("\n", _s.Feeds.Select(f => f.Url + "|" + f.Enabled));

        private void UpdateSliderLabels()
        {
            OpacityLabel.Text = $"Background opacity: {Math.Round(OpacitySlider.Value * 100)}%";
            FontLabel.Text = $"Text size: {FontSlider.Value:0}";
        }

        private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!IsLoaded || SettingsPanel.Visibility != Visibility.Visible) return;
            _s.BackgroundOpacity = e.NewValue;
            ApplyAppearance();
            UpdateSliderLabels();
        }

        private void FontSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!IsLoaded || SettingsPanel.Visibility != Visibility.Visible) return;
            _s.FontSize = e.NewValue;
            ApplyAppearance();
            UpdateSliderLabels();
        }

        private void NewFeedUrl_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                AddFeed_Click(sender, e);
            }
        }

        private async void AddFeed_Click(object sender, RoutedEventArgs e)
        {
            string url = NewFeedUrl.Text.Trim();
            if (url.Length == 0) return;
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                url = "https://" + url;

            if (!Uri.TryCreate(url, UriKind.Absolute, out _))
            {
                AddFeedStatus.Text = "That doesn't look like a valid URL.";
                return;
            }
            if (_s.Feeds.Any(f => string.Equals(f.Url, url, StringComparison.OrdinalIgnoreCase)))
            {
                AddFeedStatus.Text = "That feed is already in the list.";
                return;
            }

            AddFeedButton.IsEnabled = false;
            AddFeedStatus.Text = "Checking feed…";
            try
            {
                var r = await FeedService.FetchAsync(url);
                var feed = new FeedSource { Url = url, Name = r.Title };
                _s.Feeds.Add(feed);
                _feedsView.Add(feed);
                NewFeedUrl.Text = "";
                AddFeedStatus.Text = $"Added \"{feed.Display}\" ({r.Articles.Count} articles).";
                Save();
            }
            catch (Exception ex)
            {
                AddFeedStatus.Text = "Couldn't read that as an RSS/Atom feed: " + ex.Message;
            }
            finally
            {
                AddFeedButton.IsEnabled = true;
            }
        }

        private void RemoveFeed_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not FeedSource f) return;
            _s.Feeds.Remove(f);
            _feedsView.Remove(f);
            if (_s.SelectedFeed == f.Url) _s.SelectedFeed = "";
            Save();
        }

        private void SettingsDone_Click(object sender, RoutedEventArgs e) => CloseSettings();

        private async void CloseSettings()
        {
            if (int.TryParse(RefreshBox.Text.Trim(), out int mins) && mins >= 1) _s.RefreshMinutes = Math.Min(mins, 24 * 60);
            if (int.TryParse(MaxBox.Text.Trim(), out int max) && max >= 10) _s.MaxArticles = Math.Min(max, 2000);
            _s.AlwaysOnTop = TopmostBox.IsChecked == true;
            _s.ShowSummaries = SummaryBox.IsChecked == true;
            _s.ShowDates = DatesBox.IsChecked == true;
            _s.OpenInReader = ReaderBox.IsChecked == true;
            _s.AnchorReader = AnchorBox.IsChecked == true;
            if (_s.AnchorReader && _reader != null)
            {
                _reader.Docked = true;
                if (_reader.IsVisible) _reader.DockTo(this);
            }
            _s.ShowInTaskbar = TaskbarBox.IsChecked == true;
            ApplyAutoUpdateSetting(AutoUpdateBox.IsChecked == true);

            bool startup = StartupBox.IsChecked == true;
            if (startup != _s.StartWithWindows)
            {
                _s.StartWithWindows = startup;
                SettingsStore.ApplyStartWithWindows(startup);
            }
            else if (startup)
            {
                // Re-point the Run entry in case the exe was moved.
                SettingsStore.ApplyStartWithWindows(true);
            }

            if (!_s.Feeds.Any(f => f.Url == _s.SelectedFeed)) _s.SelectedFeed = "";
            var selected = _s.Feeds.FirstOrDefault(f => f.Url == _s.SelectedFeed);
            if (selected != null && !selected.Enabled) _s.SelectedFeed = "";

            SettingsPanel.Visibility = Visibility.Collapsed;
            ApplyAppearance();
            UpdateFilterText();
            RestartRefreshTimer();
            Save();

            if (FeedKey() != _feedSnapshot)
                await RefreshAsync();
            else
            {
                ShowArticles(keepScroll: true);
                UpdateStatus();
            }
        }
    }
}
