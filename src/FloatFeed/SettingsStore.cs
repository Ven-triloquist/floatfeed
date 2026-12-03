using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace FloatFeed
{
    /// <summary>
    /// Portable settings: stored as FloatFeed.settings.json next to the exe.
    /// If that folder is read-only, falls back to %APPDATA%\FloatFeed.
    /// </summary>
    public static class SettingsStore
    {
        private const string FileName = "FloatFeed.settings.json";
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };

        public static string ExeDirectory
        {
            get
            {
                string? p = Environment.ProcessPath;
                return string.IsNullOrEmpty(p) ? AppContext.BaseDirectory : Path.GetDirectoryName(p)!;
            }
        }

        private static string PortablePath => Path.Combine(ExeDirectory, FileName);

        private static string AppDataPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FloatFeed", FileName);

        public static string ActivePath { get; private set; } = PortablePath;

        public static AppSettings Load()
        {
            foreach (var path in new[] { PortablePath, AppDataPath })
            {
                try
                {
                    if (File.Exists(path))
                    {
                        ActivePath = path;
                        var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOpts);
                        if (s != null) return Sanitize(s);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("Settings load failed: " + ex.Message);
                }
            }
            ActivePath = PortablePath;
            return new AppSettings();
        }

        public static void Save(AppSettings s)
        {
            string json = JsonSerializer.Serialize(s, JsonOpts);
            try
            {
                File.WriteAllText(ActivePath, json);
                return;
            }
            catch (Exception) when (ActivePath == PortablePath)
            {
                // Exe folder not writable (e.g. Program Files) - fall back to AppData.
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Settings save failed: " + ex.Message);
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AppDataPath)!);
                File.WriteAllText(AppDataPath, json);
                ActivePath = AppDataPath;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Settings save failed: " + ex.Message);
            }
        }

        private static AppSettings Sanitize(AppSettings s)
        {
            s.Feeds ??= new();
            s.ReadLinks ??= new();
            if (s.RefreshMinutes < 1) s.RefreshMinutes = 1;
            if (s.MaxArticles < 10) s.MaxArticles = 10;
            if (s.BackgroundOpacity < 0) s.BackgroundOpacity = 0;
            if (s.BackgroundOpacity > 1) s.BackgroundOpacity = 1;
            if (s.FontSize < 9 || s.FontSize > 24) s.FontSize = 13;
            if (s.Width < 220 || double.IsNaN(s.Width)) s.Width = 380;
            if (s.Height < 160 || double.IsNaN(s.Height)) s.Height = 520;
            if (s.ReaderWidth < 320 || double.IsNaN(s.ReaderWidth)) s.ReaderWidth = 640;
            if (s.ReaderHeight < 240 || double.IsNaN(s.ReaderHeight)) s.ReaderHeight = 760;
            return s;
        }

        // ---- Start with Windows (per-user Run key: no admin needed) ----

        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValue = "FloatFeed";

        public static void ApplyStartWithWindows(bool enable)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                                ?? Registry.CurrentUser.CreateSubKey(RunKey);
                if (enable)
                {
                    string? exe = Environment.ProcessPath;
                    if (!string.IsNullOrEmpty(exe)) key.SetValue(RunValue, "\"" + exe + "\"");
                }
                else if (key.GetValue(RunValue) != null)
                {
                    key.DeleteValue(RunValue, throwOnMissingValue: false);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Run key update failed: " + ex.Message);
            }
        }
    }
}
