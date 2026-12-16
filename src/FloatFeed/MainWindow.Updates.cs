using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace FloatFeed
{
    // In-app updates: a banner when a new version is out, and a section in settings to install it.
    public partial class MainWindow
    {
        private readonly DispatcherTimer _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(12) };
        private UpdateInfo? _update;
        private bool _updateChecked;
        private bool _installing;
        private string? _updateError;

        private void StartUpdateChecks()
        {
            _updateTimer.Tick += async (_, __) => await CheckForUpdateAsync(manual: false);

            if (App.JustUpdated)
            {
                // Confirm the update worked, briefly.
                UpdateBannerText.Text = $"FloatFeed was updated to {Updater.CurrentText}";
                UpdateBannerClose.Visibility = Visibility.Collapsed;
                UpdateBanner.Cursor = null;
                UpdateBanner.ToolTip = null;
                UpdateBanner.Visibility = Visibility.Visible;
                var hide = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
                hide.Tick += (_, __) => { hide.Stop(); RestoreBanner(); ShowUpdateState(); };
                hide.Start();
            }

            if (_s.AutoCheckUpdates)
            {
                _updateTimer.Start();
                // Give feeds a head start before the first check.
                var first = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
                first.Tick += async (_, __) => { first.Stop(); await CheckForUpdateAsync(manual: false); };
                first.Start();
            }
            ShowUpdateState();
        }

        private void ApplyAutoUpdateSetting(bool on)
        {
            if (on == _s.AutoCheckUpdates) return;
            _s.AutoCheckUpdates = on;
            if (on) { _updateTimer.Start(); _ = CheckForUpdateAsync(manual: false); }
            else _updateTimer.Stop();
        }

        private async Task CheckForUpdateAsync(bool manual)
        {
            if (_installing) return;
            if (manual)
            {
                CheckUpdateButton.IsEnabled = false;
                UpdateStatusText.Text = "Checking for updates…";
            }
            try
            {
                _update = await Updater.CheckAsync();
                _updateChecked = true;
                _updateError = null;
            }
            catch (Exception ex)
            {
                // Automatic checks fail quietly (offline, GitHub busy); a manual check says why.
                if (manual) _updateError = "Couldn't check for updates: " + ex.Message + ".";
            }
            finally
            {
                CheckUpdateButton.IsEnabled = true;
            }
            ShowUpdateState();
        }

        /// <summary>Brings the banner and the settings section in line with what we know.</summary>
        private void ShowUpdateState()
        {
            if (_installing) return;
            bool justUpdatedBannerShowing = UpdateBannerClose.Visibility == Visibility.Collapsed
                                            && UpdateBanner.Visibility == Visibility.Visible;

            if (_update != null)
            {
                if (!justUpdatedBannerShowing)
                {
                    UpdateBannerText.Text = $"FloatFeed {_update.Tag} is available. Click to install.";
                    UpdateBanner.Visibility = _s.DismissedUpdate == _update.Tag ? Visibility.Collapsed : Visibility.Visible;
                }
                UpdateStatusText.Text = $"Version {_update.Tag} is available. You have {Updater.CurrentText}.";
                InstallUpdateButton.Content = $"Download and install {_update.Tag}";
                InstallUpdateButton.Visibility = Visibility.Visible;
            }
            else
            {
                if (!justUpdatedBannerShowing) UpdateBanner.Visibility = Visibility.Collapsed;
                UpdateStatusText.Text = _updateChecked
                    ? $"You have the latest version ({Updater.CurrentText})."
                    : $"You have version {Updater.CurrentText}.";
                InstallUpdateButton.Visibility = Visibility.Collapsed;
            }
            if (_updateError != null) UpdateStatusText.Text = _updateError;
        }

        private void RestoreBanner()
        {
            UpdateBannerClose.Visibility = Visibility.Visible;
            UpdateBanner.Cursor = Cursors.Hand;
            UpdateBanner.ToolTip = "Open settings to download and install it";
            UpdateBanner.Visibility = Visibility.Collapsed;
        }

        private void UpdateBanner_Click(object sender, MouseButtonEventArgs e)
        {
            if (_update == null) return;
            if (SettingsPanel.Visibility != Visibility.Visible) Settings_Click(this, new RoutedEventArgs());
            // Scroll the settings to the Updates section once it has been laid out.
            Dispatcher.BeginInvoke(new Action(() => UpdatesHeader.BringIntoView()), DispatcherPriority.Loaded);
        }

        private void UpdateBannerClose_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (_update != null)
            {
                _s.DismissedUpdate = _update.Tag;
                Save();
            }
            UpdateBanner.Visibility = Visibility.Collapsed;
        }

        private async void CheckUpdate_Click(object sender, RoutedEventArgs e) => await CheckForUpdateAsync(manual: true);

        private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
        {
            var update = _update;
            if (update == null || _installing) return;
            _installing = true;
            InstallUpdateButton.IsEnabled = false;
            CheckUpdateButton.IsEnabled = false;
            UpdateBanner.Visibility = Visibility.Collapsed;
            UpdateProgress.Value = 0;
            UpdateProgress.Visibility = Visibility.Visible;
            UpdateStatusText.Text = $"Downloading {update.Tag}…";

            var progress = new Progress<double>(p =>
            {
                UpdateProgress.Value = p;
                UpdateStatusText.Text = $"Downloading {update.Tag}… {p:P0}";
            });

            try
            {
                await Updater.InstallAsync(update, progress);
            }
            catch (Exception ex)
            {
                _installing = false;
                InstallUpdateButton.IsEnabled = true;
                CheckUpdateButton.IsEnabled = true;
                UpdateProgress.Visibility = Visibility.Collapsed;
                string why = ex is UnauthorizedAccessException
                    ? "FloatFeed can't write to its own folder. Move FloatFeed.exe to a folder you own (such as Documents\\FloatFeed) and try again"
                    : ex.Message;
                UpdateStatusText.Text = $"The update didn't install: {why}. Nothing was changed.";
                return;
            }

            UpdateStatusText.Text = $"Installed {update.Tag}. Restarting FloatFeed…";
            try
            {
                Updater.StartNewVersion();
            }
            catch (Exception ex)
            {
                // The new exe is in place; it just needs starting by hand.
                _installing = false;
                UpdateProgress.Visibility = Visibility.Collapsed;
                UpdateStatusText.Text = $"Installed {update.Tag}, but it couldn't restart itself ({ex.Message}). Close and reopen FloatFeed.";
                return;
            }

            // Keep any settings changed on this screen, then exit so the new version can take over.
            if (SettingsPanel.Visibility == Visibility.Visible) CloseSettings();
            Close();
        }
    }
}
