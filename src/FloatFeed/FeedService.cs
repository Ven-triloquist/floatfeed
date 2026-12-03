using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace FloatFeed
{
    public class FeedResult
    {
        public string Title { get; set; } = "";
        public List<Article> Articles { get; } = new List<Article>();
    }

    /// <summary>
    /// Fetches and parses RSS 2.0, RSS 1.0 (RDF) and Atom feeds.
    /// Hand-rolled on XLinq so odd date formats don't break whole feeds.
    /// </summary>
    public static class FeedService
    {
        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = true,
            };
            var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) FloatFeed/1.0");
            c.DefaultRequestHeaders.Accept.ParseAdd("application/rss+xml, application/atom+xml, application/xml;q=0.9, text/xml;q=0.8, */*;q=0.5");
            return c;
        }

        public static async Task<FeedResult> FetchAsync(string url, CancellationToken ct = default)
        {
            using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                IgnoreComments = true,
                Async = true,
            };
            using var reader = XmlReader.Create(stream, settings);
            var doc = await XDocument.LoadAsync(reader, LoadOptions.None, ct).ConfigureAwait(false);
            return Parse(doc, url);
        }

        public static FeedResult Parse(XDocument doc, string feedUrl)
        {
            var result = new FeedResult();
            var root = doc.Root ?? throw new InvalidDataException("Empty feed");
            string rootName = root.Name.LocalName.ToLowerInvariant();

            if (rootName == "feed")
            {
                // Atom
                result.Title = Text(root, "title");
                foreach (var e in Children(root, "entry"))
                {
                    string summary = Markup(e, "summary");
                    string content = Markup(e, "content");
                    var a = new Article
                    {
                        Title = Clean(Text(e, "title")),
                        Link = AtomLink(e),
                        Summary = Summarize(FirstNonEmpty(summary, content)),
                        Published = ParseDate(FirstNonEmpty(Text(e, "published"), Text(e, "updated"))),
                    };
                    Enrich(a, e, Longest(content, summary));
                    Add(result, a, feedUrl);
                }
            }
            else
            {
                // RSS 2.0 (<rss><channel><item>) or RSS 1.0 (<rdf:RDF><channel/><item/>)
                var channel = Children(root, "channel").FirstOrDefault();
                result.Title = channel != null ? Text(channel, "title") : "";
                var items = channel != null && Children(channel, "item").Any()
                    ? Children(channel, "item")
                    : Children(root, "item");

                foreach (var it in items)
                {
                    string link = Text(it, "link");
                    if (string.IsNullOrWhiteSpace(link))
                    {
                        var guid = Children(it, "guid").FirstOrDefault();
                        if (guid != null && Uri.IsWellFormedUriString(guid.Value.Trim(), UriKind.Absolute))
                            link = guid.Value.Trim();
                    }
                    string description = Text(it, "description");
                    string encoded = Text(it, "encoded");
                    var a = new Article
                    {
                        Title = Clean(Text(it, "title")),
                        Link = link.Trim(),
                        Summary = Summarize(FirstNonEmpty(description, encoded, Text(it, "summary"))),
                        Published = ParseDate(FirstNonEmpty(Text(it, "pubDate"), Text(it, "date"), Text(it, "published"), Text(it, "updated"))),
                    };
                    Enrich(a, it, Longest(encoded, description));
                    Add(result, a, feedUrl);
                }
            }

            result.Title = Clean(result.Title);
            return result;
        }

        private static void Add(FeedResult r, Article a, string feedUrl)
        {
            if (string.IsNullOrWhiteSpace(a.Title) && string.IsNullOrWhiteSpace(a.Link)) return;
            if (string.IsNullOrWhiteSpace(a.Title)) a.Title = a.Link;
            if (!string.IsNullOrWhiteSpace(a.Link) && !Uri.IsWellFormedUriString(a.Link, UriKind.Absolute)
                && Uri.TryCreate(new Uri(feedUrl), a.Link, out var abs))
            {
                a.Link = abs.ToString();
            }
            a.SourceUrl = feedUrl;
            if (!string.IsNullOrWhiteSpace(a.ImageUrl))
            {
                var baseUri = Uri.TryCreate(a.Link, UriKind.Absolute, out var l) ? l : new Uri(feedUrl);
                a.ImageUrl = Uri.TryCreate(baseUri, a.ImageUrl, out var img) ? img.ToString() : "";
            }
            r.Articles.Add(a);
        }

        // ---------- full content, preview, picture ----------

        /// <summary>Feeds that carry at least this much text are shown straight from the feed in the reader.</summary>
        private const int FullContentChars = 1000;
        private const int PreviewChars = 900;

        private static void Enrich(Article a, XElement item, string html)
        {
            a.ContentHtml = html ?? "";
            string text = HtmlToText(a.ContentHtml);
            a.HasFullContent = text.Length >= FullContentChars;
            a.Preview = Truncate(text, PreviewChars);
            a.ImageUrl = FindImage(item, a.ContentHtml);
        }

        /// <summary>Element content as markup: handles Atom type="xhtml" (child elements) as well as escaped HTML.</summary>
        private static string Markup(XElement e, string localName)
        {
            var el = Children(e, localName).FirstOrDefault();
            if (el == null) return "";
            if (el.HasElements)
            {
                var inner = el.Elements().Count() == 1 && el.Elements().First().Name.LocalName == "div"
                    ? el.Elements().First().Nodes()
                    : el.Nodes();
                return string.Concat(inner.Select(n => n.ToString(SaveOptions.DisableFormatting)));
            }
            return el.Value;
        }

        private static string Longest(params string[] values) =>
            values.Where(v => !string.IsNullOrWhiteSpace(v)).OrderByDescending(v => v.Length).FirstOrDefault() ?? "";

        private static readonly Regex ImgSrc = new Regex(@"<img\b[^>]*?\bsrc\s*=\s*[""']([^""']+)[""']", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static string FindImage(XElement item, string html)
        {
            // media:thumbnail (pick the widest), then media:content / enclosure images, then the first <img> in the body.
            string best = "";
            int bestWidth = -1;
            foreach (var el in item.Descendants().Where(d => d.Name.LocalName.Equals("thumbnail", StringComparison.OrdinalIgnoreCase)))
            {
                string? url = (string?)el.Attribute("url");
                if (string.IsNullOrWhiteSpace(url)) continue;
                int.TryParse((string?)el.Attribute("width"), out int w);
                if (w > bestWidth) { best = url; bestWidth = w; }
            }
            if (best.Length > 0) return best.Trim();

            foreach (var el in item.Descendants())
            {
                string ln = el.Name.LocalName.ToLowerInvariant();
                if (ln != "content" && ln != "enclosure") continue;
                string? url = (string?)el.Attribute("url");
                if (string.IsNullOrWhiteSpace(url)) continue;
                string type = ((string?)el.Attribute("type") ?? "").ToLowerInvariant();
                string medium = ((string?)el.Attribute("medium") ?? "").ToLowerInvariant();
                if (medium == "image" || type.StartsWith("image/") ||
                    Regex.IsMatch(url, @"\.(jpe?g|png|gif|webp)(\?|$)", RegexOptions.IgnoreCase))
                    return url.Trim();
            }

            foreach (Match m in ImgSrc.Matches(html ?? ""))
            {
                // Skip 1x1 tracking pixels and feed-counter images.
                if (Regex.IsMatch(m.Value, @"\b(width|height)\s*=\s*[""']?1[""'\s/>]", RegexOptions.IgnoreCase)) continue;
                string src = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
                if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                    src.Contains("feedburner", StringComparison.OrdinalIgnoreCase) ||
                    src.Contains("/pixel", StringComparison.OrdinalIgnoreCase)) continue;
                return src;
            }
            return "";
        }

        private static readonly Regex BreakTags = new Regex(@"<\s*(br|/?p|/div|/li|/h[1-6]|/blockquote|/tr|/figcaption)\b[^>]*>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex LineSpaces = new Regex(@"[ \t\f\v ]+", RegexOptions.Compiled);

        /// <summary>HTML to readable plain text, keeping paragraph breaks.</summary>
        public static string HtmlToText(string html)
        {
            if (string.IsNullOrWhiteSpace(html)) return "";
            string s = Blocks.Replace(html, " ");
            s = BreakTags.Replace(s, "\n");
            s = Tags.Replace(s, " ");
            s = WebUtility.HtmlDecode(s);
            var lines = s.Split('\n')
                .Select(l => LineSpaces.Replace(l, " ").Trim())
                .Where(l => l.Length > 0);
            return string.Join("\n\n", lines);
        }

        private static string Truncate(string s, int max)
        {
            if (s.Length <= max) return s;
            int cut = s.LastIndexOf(' ', max);
            if (cut < max / 2) cut = max;
            return s.Substring(0, cut).TrimEnd(',', '.', ';', ':', ' ', '\n') + "…";
        }

        private static IEnumerable<XElement> Children(XElement e, string localName) =>
            e.Elements().Where(x => string.Equals(x.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase));

        private static string Text(XElement e, string localName) =>
            Children(e, localName).FirstOrDefault()?.Value ?? "";

        private static string FirstNonEmpty(params string[] values) =>
            values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";

        private static string AtomLink(XElement entry)
        {
            var links = Children(entry, "link").ToList();
            var best = links.FirstOrDefault(l => (string?)l.Attribute("rel") == "alternate")
                       ?? links.FirstOrDefault(l => l.Attribute("rel") == null)
                       ?? links.FirstOrDefault();
            return ((string?)best?.Attribute("href") ?? best?.Value ?? "").Trim();
        }

        // ---------- text helpers ----------

        private static readonly Regex Tags = new Regex("<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex Spaces = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly Regex Blocks = new Regex(@"<(script|style)[^>]*>.*?</\1>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

        private static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = Blocks.Replace(s, " ");
            s = Tags.Replace(s, " ");
            s = WebUtility.HtmlDecode(s);
            return Spaces.Replace(s, " ").Trim();
        }

        private static string Summarize(string html)
        {
            string s = Clean(html);
            const int max = 220;
            if (s.Length <= max) return s;
            int cut = s.LastIndexOf(' ', max);
            if (cut < max / 2) cut = max;
            return s.Substring(0, cut).TrimEnd(',', '.', ';', ':', ' ') + "…";
        }

        // ---------- date parsing ----------

        private static readonly Dictionary<string, string> TzAbbrev = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["UT"] = "+0000", ["UTC"] = "+0000", ["GMT"] = "+0000", ["Z"] = "+0000",
            ["EST"] = "-0500", ["EDT"] = "-0400", ["CST"] = "-0600", ["CDT"] = "-0500",
            ["MST"] = "-0700", ["MDT"] = "-0600", ["PST"] = "-0800", ["PDT"] = "-0700",
            ["BST"] = "+0100", ["CET"] = "+0100", ["CEST"] = "+0200", ["IST"] = "+0530",
            ["JST"] = "+0900", ["AEST"] = "+1000", ["AEDT"] = "+1100",
        };

        private static readonly string[] Rfc822Formats =
        {
            "d MMM yyyy HH:mm:ss zzz", "d MMM yyyy HH:mm zzz", "d MMM yy HH:mm:ss zzz", "d MMM yy HH:mm zzz",
            "d MMMM yyyy HH:mm:ss zzz", "d MMM yyyy HH:mm:ss", "d MMM yyyy",
        };

        public static DateTimeOffset? ParseDate(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Trim();

            // ISO 8601 / Atom / most well-behaved formats
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var iso))
                return iso;

            // RFC 822: "Tue, 02 Dec 2026 14:03:00 GMT" / "+0100" / "EST"
            int comma = s.IndexOf(',');
            if (comma >= 0 && comma < 10) s = s.Substring(comma + 1).Trim();
            s = Spaces.Replace(s, " ");

            var parts = s.Split(' ');
            if (parts.Length > 0)
            {
                string last = parts[^1];
                if (TzAbbrev.TryGetValue(last, out var off)) last = off;
                // "+0100" -> "+01:00" so the zzz specifier can read it
                if ((last.StartsWith("+") || last.StartsWith("-")) && last.Length == 5 && last.Skip(1).All(char.IsDigit))
                    last = last.Substring(0, 3) + ":" + last.Substring(3);
                parts[^1] = last;
                s = string.Join(" ", parts);
            }

            if (DateTimeOffset.TryParseExact(s, Rfc822Formats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var rfc))
                return rfc;

            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var loose))
                return loose;

            return null;
        }
    }
}
