using System;
using System.Collections.Generic;
using System.ComponentModel;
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

        public string Meta
        {
            get
            {
                string when = Published.HasValue ? Ago(Published.Value) : "";
                return string.IsNullOrEmpty(when) ? Source : Source + "  ·  " + when;
            }
        }

        public string Tooltip => Published.HasValue
            ? Title + "\n" + Published.Value.ToLocalTime().ToString("ddd d MMM yyyy HH:mm")
            : Title;

        // Re-raise so the "x min ago" text stays current between refreshes.
        public void RefreshTime() => OnChanged(nameof(Meta));

        private static string Ago(DateTimeOffset t)
        {
            var span = DateTimeOffset.Now - t;
            if (span.TotalSeconds < 0) return "just now";
            if (span.TotalMinutes < 1) return "just now";
            if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m ago";
            if (span.TotalHours < 24) return $"{(int)span.TotalHours}h ago";
            if (span.TotalDays < 7) return $"{(int)span.TotalDays}d ago";
            return t.ToLocalTime().ToString("d MMM yyyy");
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
