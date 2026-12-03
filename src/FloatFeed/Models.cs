using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace FloatFeed
{
    public class FeedSource
    {
        public string Name { get; set; } = "";
        public string Url { get; set; } = "";
        public bool Enabled { get; set; } = true;

        public string Display => string.IsNullOrWhiteSpace(Name) ? Url : Name;
    }

    public class AppSettings
    {
        public List<FeedSource> Feeds { get; set; } = new List<FeedSource>
        {
            new FeedSource { Name = "BBC News - World", Url = "https://feeds.bbci.co.uk/news/world/rss.xml" },
            new FeedSource { Name = "Hacker News", Url = "https://hnrss.org/frontpage" },
            new FeedSource { Name = "The Verge", Url = "https://www.theverge.com/rss/index.xml" },
        };

        public int RefreshMinutes { get; set; } = 15;
        public int MaxArticles { get; set; } = 100;
        public double BackgroundOpacity { get; set; } = 0.55;
        public double FontSize { get; set; } = 13;
        public bool AlwaysOnTop { get; set; } = true;
        public bool ShowInTaskbar { get; set; } = true;
        public bool ShowSummaries { get; set; } = true;
        public bool StartWithWindows { get; set; } = false;
        public bool ShowDates { get; set; } = true;

        // Colours as #RRGGBB
        public string TextColor { get; set; } = "#F2F2F2";
        public string AccentColor { get; set; } = "#5AA9FF";
        public string BackgroundColor { get; set; } = "#14181F";

        // Window placement (NaN = let the app pick a default spot)
        public double Left { get; set; } = double.NaN;
        public double Top { get; set; } = double.NaN;
        public double Width { get; set; } = 380;
        public double Height { get; set; } = 520;

        public string SelectedFeed { get; set; } = "";
        public List<string> ReadLinks { get; set; } = new List<string>();
    }

    public class Article : INotifyPropertyChanged
    {
        public string Title { get; set; } = "";
        public string Link { get; set; } = "";
        public string Summary { get; set; } = "";
        public string Source { get; set; } = "";
        public string SourceUrl { get; set; } = "";
        public DateTimeOffset? Published { get; set; }

        private bool _isRead;
        public bool IsRead
        {
            get => _isRead;
            set { if (_isRead != value) { _isRead = value; OnChanged(); OnChanged(nameof(TitleOpacity)); } }
        }

        public double TitleOpacity => IsRead ? 0.55 : 1.0;

        public bool HasSummary => !string.IsNullOrWhiteSpace(Summary);

        /// <summary>Set from settings: also show the publish date/time, not just "3h ago".</summary>
        public static bool ShowDate { get; set; } = true;

        private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en-GB");

        public string Meta
        {
            get
            {
                var parts = new List<string> { Source };
                if (Published.HasValue)
                {
                    if (ShowDate) parts.Add(DateText(Published.Value));
                    string ago = Ago(Published.Value);
                    if (!string.IsNullOrEmpty(ago)) parts.Add(ago);
                }
                return string.Join("  ·  ", parts);
            }
        }

        public string Tooltip => Published.HasValue
            ? Title + "\n" + Published.Value.ToLocalTime().ToString("dddd d MMMM yyyy, HH:mm", En)
            : Title;

        // Re-raise so the "x min ago" text stays current between refreshes.
        public void RefreshTime() => OnChanged(nameof(Meta));

        private static string DateText(DateTimeOffset t)
        {
            var local = t.ToLocalTime().DateTime;
            var today = DateTime.Today;
            string day;
            if (local.Date == today) day = "Today";
            else if (local.Date == today.AddDays(-1)) day = "Yesterday";
            else if (local.Year == today.Year) day = local.ToString("ddd d MMM", En);
            else day = local.ToString("d MMM yyyy", En);
            return day + " " + local.ToString("HH:mm", En);
        }

        private static string Ago(DateTimeOffset t)
        {
            var span = DateTimeOffset.Now - t;
            if (span.TotalMinutes < 1) return "just now";
            if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m ago";
            if (span.TotalHours < 24) return $"{(int)span.TotalHours}h ago";
            if (span.TotalDays < 7) return $"{(int)span.TotalDays}d ago";
            // Older than a week: the date alone says enough.
            return ShowDate ? "" : t.ToLocalTime().ToString("d MMM yyyy", En);
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
