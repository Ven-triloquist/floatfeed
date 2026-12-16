using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FloatFeed
{
    /// <summary>A newer release on GitHub that this exe can update itself to.</summary>
    public sealed class UpdateInfo
    {
        public Version Version { get; init; } = new Version(0, 0, 0);
        public string Tag { get; init; } = "";
        public string DownloadUrl { get; init; } = "";
        public long Size { get; init; }
        public string? Sha256 { get; init; }      // from GitHub's asset digest, when the release has one
        public string PageUrl { get; init; } = "";
    }

    /// <summary>
    /// Self-update for the portable exe, from this repo's GitHub Releases.
    ///
    /// Install: download the new exe next to the running one as FloatFeed.exe.new, check it, rename the
    /// running exe to FloatFeed.exe.old (Windows allows renaming a running exe, not deleting it), move the
    /// new one into its place and start it. The new process deletes the .old file once the old one has exited,
    /// so no installer or download is left behind.
    /// </summary>
    public static class Updater
    {
        private const string Owner = "Ven-triloquist";
        private const string Repo = "floatfeed";
        private const string AssetName = "FloatFeed.exe";
        public const string UpdatedFromArg = "--updated-from";

        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var c = new HttpClient(new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = true,           // asset downloads redirect to GitHub's file host
            })
            { Timeout = Timeout.InfiniteTimeSpan };  // per-call timeouts below
            c.DefaultRequestHeaders.UserAgent.ParseAdd("FloatFeed-updater");
            return c;
        }

        /// <summary>This exe's version, as Major.Minor.Build (CI stamps 1.0.&lt;run number&gt;).</summary>
        public static Version Current
        {
            get
            {
                var v = Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0);
                return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
            }
        }

        public static string CurrentText => "v" + Current.ToString(3);

        private static string? ExePath
        {
            get
            {
                string? p = Environment.ProcessPath;
                if (string.IsNullOrEmpty(p)) return null;
                // Running as "dotnet FloatFeed.dll" (development): there's no exe of ours to replace.
                if (!p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(p).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)) return null;
                return p;
            }
        }

        /// <summary>Returns the latest release if it's newer than this exe, otherwise null.</summary>
        public static async Task<UpdateInfo?> CheckAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Owner}/{Repo}/releases/latest");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await Http.SendAsync(req, cts.Token);
            if (resp.StatusCode == HttpStatusCode.NotFound)
                throw new InvalidOperationException("no public release was found to update from");
            if ((int)resp.StatusCode == 403 || (int)resp.StatusCode == 429)
                throw new InvalidOperationException("GitHub is limiting update checks right now; try again later");
            resp.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            var root = doc.RootElement;
            string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            if (!TryParseTag(tag, out var version) || version <= Current) return null;

            if (!root.TryGetProperty("assets", out var assets)) return null;
            var asset = assets.EnumerateArray().FirstOrDefault(a =>
                a.TryGetProperty("name", out var n) && string.Equals(n.GetString(), AssetName, StringComparison.OrdinalIgnoreCase));
            if (asset.ValueKind != JsonValueKind.Object) return null;

            string? sha = null;
            if (asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String)
            {
                string dv = d.GetString() ?? "";
                if (dv.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) sha = dv.Substring(7).ToLowerInvariant();
            }

            return new UpdateInfo
            {
                Version = version,
                Tag = tag,
                DownloadUrl = asset.GetProperty("browser_download_url").GetString() ?? "",
                Size = asset.TryGetProperty("size", out var s) ? s.GetInt64() : 0,
                Sha256 = sha,
                PageUrl = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? "" : "",
            };
        }

        private static bool TryParseTag(string tag, out Version version)
        {
            version = new Version(0, 0, 0);
            string s = tag.Trim().TrimStart('v', 'V');
            int dash = s.IndexOfAny(new[] { '-', '+' });
            if (dash >= 0) return false;                     // skip pre-releases such as v1.2.0-beta
            if (!Version.TryParse(s, out var v)) return false;
            version = new Version(v.Major, v.Minor, Math.Max(0, v.Build));
            return true;
        }

        /// <summary>
        /// Downloads the update and swaps it in for the running exe. Afterwards call <see cref="StartNewVersion"/>
        /// and close the app. If anything fails, the running exe is left as it was and the download is deleted.
        /// </summary>
        public static async Task InstallAsync(UpdateInfo update, IProgress<double> progress)
        {
            string exe = ExePath ?? throw new InvalidOperationException("this copy of FloatFeed isn't a standalone exe, so it can't update itself");
            if (string.IsNullOrEmpty(update.DownloadUrl)) throw new InvalidOperationException("the release has no download");
            string newPath = exe + ".new";
            string oldPath = exe + ".old";

            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15)))
                using (var resp = await Http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token))
                {
                    resp.EnsureSuccessStatusCode();
                    long total = resp.Content.Headers.ContentLength ?? update.Size;
                    // Creating the file here also tells us early if the exe's folder isn't writable.
                    await using var file = new FileStream(newPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                    await using var net = await resp.Content.ReadAsStreamAsync(cts.Token);
                    var buffer = new byte[1 << 16];
                    long done = 0;
                    int read;
                    while ((read = await net.ReadAsync(buffer, cts.Token)) > 0)
                    {
                        await file.WriteAsync(buffer.AsMemory(0, read), cts.Token);
                        done += read;
                        if (total > 0) progress.Report(Math.Min(1.0, (double)done / total));
                    }
                }

                var info = new FileInfo(newPath);
                if (update.Size > 0 && info.Length != update.Size)
                    throw new InvalidOperationException("the download was incomplete");
                if (update.Sha256 != null)
                {
                    await using var check = File.OpenRead(newPath);
                    string actual = Convert.ToHexString(await SHA256.HashDataAsync(check)).ToLowerInvariant();
                    if (actual != update.Sha256) throw new InvalidOperationException("the download didn't match the release's checksum");
                }

                TryDelete(oldPath);
                File.Move(exe, oldPath);
                try
                {
                    File.Move(newPath, exe);
                }
                catch
                {
                    File.Move(oldPath, exe);   // put the running version back
                    throw;
                }
            }
            catch
            {
                TryDelete(newPath);
                throw;
            }
        }

        /// <summary>Starts the freshly installed exe; it waits for this process to exit before it loads settings.</summary>
        public static void StartNewVersion()
        {
            string exe = ExePath ?? throw new InvalidOperationException("no exe to start");
            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                ArgumentList = { UpdatedFromArg, Environment.ProcessId.ToString() },
            });
        }

        /// <summary>
        /// Called at startup. If we were started by an update, wait for the old process to exit;
        /// then remove whatever an update left behind. Returns true when this start follows an update.
        /// </summary>
        public static bool FinishPendingUpdate(string[] args)
        {
            bool updated = false;
            int i = Array.IndexOf(args, UpdatedFromArg);
            if (i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out int pid))
            {
                updated = true;
                try
                {
                    using var old = Process.GetProcessById(pid);
                    old.WaitForExit(15000);
                }
                catch (ArgumentException) { /* already gone */ }
                catch (InvalidOperationException) { }
            }

            string? exe = ExePath;
            if (exe != null)
            {
                TryDelete(exe + ".new");
                // The old exe can stay locked for a moment after its process ends.
                for (int attempt = 0; attempt < 10 && File.Exists(exe + ".old"); attempt++)
                {
                    if (TryDelete(exe + ".old")) break;
                    Thread.Sleep(300);
                }
            }
            return updated;
        }

        private static bool TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
