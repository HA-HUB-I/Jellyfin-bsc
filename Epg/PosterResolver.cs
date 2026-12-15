using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.BulsatcomChannel.Epg
{
    /// <summary>A cached poster lookup result (a hit has a Url, a miss has none).</summary>
    public class PosterEntry
    {
        public string? Url { get; set; }
        public string? Source { get; set; }
        public DateTime Checked { get; set; }
    }

    /// <summary>
    /// Finds a poster for a programme title through a cascade: Jellyfin metadata providers (TMDb etc.),
    /// TVmaze and Wikipedia. Results (including misses) are cached on disk. Lookups are throttled and
    /// time-boxed so they never block EPG generation or streaming.
    /// </summary>
    public class PosterResolver
    {
        private static readonly TimeSpan HitTtl = TimeSpan.FromDays(30);
        private static readonly TimeSpan MissTtl = TimeSpan.FromDays(7);
        private static readonly TimeSpan RequestGap = TimeSpan.FromMilliseconds(1000);

        private static readonly HttpClient Http = CreateClient();

        private readonly ILogger _logger;
        private readonly IProviderManager? _providerManager;
        private readonly string _cachePath;
        private readonly object _lock = new object();
        private ConcurrentDictionary<string, PosterEntry> _cache = new ConcurrentDictionary<string, PosterEntry>();
        private bool _loaded;

        public PosterResolver(ILogger logger, IProviderManager? providerManager, string dataFolder)
        {
            _logger = logger;
            _providerManager = providerManager;
            _cachePath = Path.Combine(dataFolder, "posters_cache.json");
        }

        private static HttpClient CreateClient()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Jellyfin-BulsatcomPlugin/1.3 (EPG poster lookup)");
            return c;
        }

        // ---------------------------------------------------------------- title handling

        private static readonly Regex SeasonEpisode = new Regex(
            @"[,\s\-–]*\b(сез(?:он)?\.?\s*\d+|еп(?:изод)?\.?\s*\d+|ep(?:isode)?\.?\s*\d+|s\d+\s*e\d+|част\s*\d+|\d+\s*-?\s*(?:а|та)?\s*част)\b.*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>"/п./", "/пр./" (repeat) markers.</summary>
        private static readonly Regex RepeatMarker = new Regex(@"\s*/\s*п(?:р)?\.?\s*/\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>" – най-доброто от седмицата": a spaced dash starts an episode/edition subtitle.</summary>
        private static readonly Regex SubtitleAfterDash = new Regex(@"\s+[–—-]\s+.+$", RegexOptions.CultureInvariant);

        private static readonly Regex Parenthetical = new Regex(@"\s*[\(\[][^\)\]]*[\)\]]\s*", RegexOptions.CultureInvariant);

        /// <summary>Titles that never have a meaningful poster (they get the generated card).</summary>
        private static readonly string[] SkipPrefixes =
        {
            "новини", "времето", "метео", "тв магазин", "телепазар", "телемагазин", "реклама", "спортни новини",
            "централна емисия", "емисия", "денят", "студио", "програма", "край на", "началo", "начало на програмата",
            "news", "weather", "teleshop", "shop tv", "мързел"
        };

        /// <summary>Strips season/episode noise, brackets and punctuation; lower-cases the result.</summary>
        public static string BaseTitle(string? title)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return string.Empty;
            }

            var t = RepeatMarker.Replace(title, " ");
            t = SubtitleAfterDash.Replace(t, string.Empty);
            t = SeasonEpisode.Replace(t, string.Empty);
            t = Parenthetical.Replace(t, " ");
            t = t.Trim(' ', ',', '.', '-', '–', ':', '!', '?', '"', '\'');
            return Regex.Replace(t, @"\s+", " ").Trim();
        }

        public static string Key(string? title) => BaseTitle(title).ToLower(new CultureInfo("bg-BG"));

        public static bool IsEligible(string? title, IEnumerable<string>? categories)
        {
            var key = Key(title);
            if (key.Length < 3)
            {
                return false;
            }

            if (SkipPrefixes.Any(p => key.StartsWith(p, StringComparison.Ordinal)))
            {
                return false;
            }

            if (categories != null)
            {
                foreach (var c in categories)
                {
                    if (c.Equals("News", StringComparison.OrdinalIgnoreCase) ||
                        c.Equals("Sports", StringComparison.OrdinalIgnoreCase) ||
                        c.Equals("Новини", StringComparison.OrdinalIgnoreCase) ||
                        c.Equals("Спорт", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        /// <summary>Loose similarity of two normalized titles (0..1), based on word overlap.</summary>
        private static double Similarity(string a, string b)
        {
            a = Norm(a);
            b = Norm(b);
            if (a.Length == 0 || b.Length == 0)
            {
                return 0;
            }

            if (a == b)
            {
                return 1;
            }

            var wa = a.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            var wb = b.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            var inter = wa.Intersect(wb).Count();
            var union = wa.Union(wb).Count();
            return union == 0 ? 0 : (double)inter / union;
        }

        private static string Norm(string s)
        {
            var sb = new StringBuilder();
            foreach (var ch in s.ToLower(new CultureInfo("bg-BG")))
            {
                sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
            }

            return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        }

        // ---------------------------------------------------------------- cache

        private void EnsureLoaded()
        {
            lock (_lock)
            {
                if (_loaded)
                {
                    return;
                }

                _loaded = true;
                try
                {
                    if (File.Exists(_cachePath))
                    {
                        var map = JsonSerializer.Deserialize<Dictionary<string, PosterEntry>>(File.ReadAllText(_cachePath));
                        if (map != null)
                        {
                            _cache = new ConcurrentDictionary<string, PosterEntry>(map);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not read poster cache, starting empty");
                }
            }
        }

        private void Save()
        {
            try
            {
                var tmp = _cachePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_cache.ToDictionary(k => k.Key, v => v.Value)));
                File.Move(tmp, _cachePath, true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not save poster cache");
            }
        }

        /// <summary>Reads (entries, hits) from the cache file without needing a resolver instance.</summary>
        public static (int Entries, int Hits) ReadStats(string dataFolder)
        {
            try
            {
                var path = Path.Combine(dataFolder, "posters_cache.json");
                if (!File.Exists(path))
                {
                    return (0, 0);
                }

                var map = JsonSerializer.Deserialize<Dictionary<string, PosterEntry>>(File.ReadAllText(path));
                return map == null ? (0, 0) : (map.Count, map.Values.Count(v => !string.IsNullOrEmpty(v.Url)));
            }
            catch
            {
                return (0, 0);
            }
        }

        /// <summary>Returns the poster URL for a title if the cache has a fresh hit, otherwise null.</summary>
        public string? GetCachedUrl(string? title)
        {
            EnsureLoaded();
            var key = Key(title);
            if (key.Length == 0 || !_cache.TryGetValue(key, out var e) || string.IsNullOrEmpty(e.Url))
            {
                return null;
            }

            // TMDb "original" images are several MB; a guide card never needs more than w342.
            return e.Url.Replace("/t/p/original/", "/t/p/w342/", StringComparison.Ordinal);
        }

        public bool NeedsLookup(string key)
        {
            EnsureLoaded();
            if (!_cache.TryGetValue(key, out var e))
            {
                return true;
            }

            return DateTime.UtcNow - e.Checked > (string.IsNullOrEmpty(e.Url) ? MissTtl : HitTtl);
        }

        public int CachedHits
        {
            get
            {
                EnsureLoaded();
                return _cache.Values.Count(v => !string.IsNullOrEmpty(v.Url));
            }
        }

        // ---------------------------------------------------------------- lookups

        /// <summary>
        /// Resolves the given (key, title) pairs one by one until the time budget is used up.
        /// Returns the number of new poster hits and of titles checked.
        /// </summary>
        public async Task<(int Hits, int Done)> ResolveBatchAsync(
            IReadOnlyList<KeyValuePair<string, string>> pending,
            TimeSpan budget,
            Func<bool> shouldPause,
            CancellationToken ct)
        {
            EnsureLoaded();
            var started = DateTime.UtcNow;
            int hits = 0, done = 0;

            foreach (var kv in pending)
            {
                if (ct.IsCancellationRequested || DateTime.UtcNow - started > budget)
                {
                    break;
                }

                if (shouldPause())
                {
                    _logger.LogInformation("Poster lookup paused: playback is active");
                    break;
                }

                string? url = null;
                string? source = null;
                try
                {
                    (url, source) = await LookupAsync(kv.Value, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Poster lookup failed for '{Title}'", kv.Value);
                }

                _cache[kv.Key] = new PosterEntry { Url = url, Source = source, Checked = DateTime.UtcNow };
                done++;
                if (url != null)
                {
                    hits++;
                }

                if (done % 25 == 0)
                {
                    Save();
                }

                await Task.Delay(RequestGap, ct).ConfigureAwait(false);
            }

            Save();
            _logger.LogInformation("Poster lookup: {Done} titles checked, {Hits} new posters, {Left} left, cache has {Total} posters",
                done, hits, Math.Max(0, pending.Count - done), CachedHits);
            return (hits, done);
        }

        private async Task<(string? Url, string? Source)> LookupAsync(string title, CancellationToken ct)
        {
            var q = BaseTitle(title);

            var url = await SafeAsync(() => TryProvidersAsync(q, ct), q, "providers").ConfigureAwait(false);
            if (url != null)
            {
                return (url, "jellyfin-providers");
            }

            url = await SafeAsync(() => TryTvMazeAsync(q, ct), q, "tvmaze").ConfigureAwait(false);
            if (url != null)
            {
                return (url, "tvmaze");
            }

            url = await SafeAsync(() => TryWikipediaAsync(q, ct), q, "wikipedia").ConfigureAwait(false);
            if (url != null)
            {
                return (url, "wikipedia");
            }

            return (null, null);
        }

        private async Task<string?> SafeAsync(Func<Task<string?>> lookup, string title, string source)
        {
            try
            {
                return await lookup().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "{Source} lookup failed for '{Title}'", source, title);
                return null;
            }
        }

        /// <summary>Series and movie search through whatever metadata providers Jellyfin has (TMDb, OMDb, TVDB).</summary>
        private async Task<string?> TryProvidersAsync(string q, CancellationToken ct)
        {
            if (_providerManager == null)
            {
                return null;
            }

            try
            {
                var series = await _providerManager.GetRemoteSearchResults<Series, SeriesInfo>(
                    new RemoteSearchQuery<SeriesInfo> { SearchInfo = new SeriesInfo { Name = q, MetadataLanguage = "bg" } }, ct).ConfigureAwait(false);
                var s = series.Where(r => !string.IsNullOrEmpty(r.ImageUrl) && Similarity(r.Name ?? string.Empty, q) >= 0.8)
                              .OrderByDescending(r => Similarity(r.Name ?? string.Empty, q)).FirstOrDefault();
                if (s != null)
                {
                    return s.ImageUrl;
                }

                var movies = await _providerManager.GetRemoteSearchResults<Movie, MovieInfo>(
                    new RemoteSearchQuery<MovieInfo> { SearchInfo = new MovieInfo { Name = q, MetadataLanguage = "bg" } }, ct).ConfigureAwait(false);
                var m = movies.Where(r => !string.IsNullOrEmpty(r.ImageUrl) && Similarity(r.Name ?? string.Empty, q) >= 0.8)
                              .OrderByDescending(r => Similarity(r.Name ?? string.Empty, q)).FirstOrDefault();
                return m?.ImageUrl;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Provider search failed for '{Title}'", q);
                return null;
            }
        }

        private async Task<string?> TryTvMazeAsync(string q, CancellationToken ct)
        {
            using var resp = await Http.GetAsync("https://api.tvmaze.com/singlesearch/shows?q=" + Uri.EscapeDataString(q), ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = doc.RootElement;
            var name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (name == null || Similarity(name, q) < 0.8)
            {
                return null;
            }

            if (root.TryGetProperty("image", out var img) && img.ValueKind == JsonValueKind.Object &&
                (img.TryGetProperty("original", out var o) || img.TryGetProperty("medium", out o)))
            {
                return o.GetString();
            }

            return null;
        }

        private async Task<string?> TryWikipediaAsync(string q, CancellationToken ct)
        {
            var api = "https://bg.wikipedia.org/w/api.php?action=query&format=json&generator=search&gsrlimit=5&gsrnamespace=0" +
                      "&gsrsearch=" + Uri.EscapeDataString(q) + "&prop=pageimages&piprop=thumbnail&pithumbsize=500";
            using var resp = await Http.GetAsync(api, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("query", out var query) || !query.TryGetProperty("pages", out var pages))
            {
                return null;
            }

            string? best = null;
            double bestScore = 0;
            foreach (var page in pages.EnumerateObject())
            {
                var p = page.Value;
                var pageTitle = p.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                // Strip a trailing disambiguation like "(телевизионно предаване)" before comparing.
                var score = Similarity(Parenthetical.Replace(pageTitle, " ").Trim(), q);
                if (score >= 0.9 && score > bestScore &&
                    p.TryGetProperty("thumbnail", out var th) && th.TryGetProperty("source", out var src))
                {
                    best = src.GetString();
                    bestScore = score;
                }
            }

            return best;
        }
    }
}
