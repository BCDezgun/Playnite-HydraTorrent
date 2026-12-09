using HydraTorrent.Models;
using HydraTorrent.Scrapers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Net;

namespace HydraTorrent.Scrapers
{
    public class ScraperService
    {
        private readonly HttpClient _httpClient;
        private readonly HydraTorrentSettings _settings;
        private readonly Dictionary<string, CachedResults> _searchCache = new Dictionary<string, CachedResults>();
        private readonly TimeSpan _cacheDuration = TimeSpan.FromMinutes(5);

        // One scraper per source URL, so each source's JSON (and word index) is downloaded once
        // per hour instead of on every search.
        private readonly ConcurrentDictionary<string, JsonSourceScraper> _scrapers =
            new ConcurrentDictionary<string, JsonSourceScraper>(StringComparer.OrdinalIgnoreCase);

        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

        static ScraperService()
        {
            AppContext.SetSwitch("Switch.System.Net.DontEnableSystemDefaultTlsVersions", false);
            AppContext.SetSwitch("Switch.System.Net.DontEnableSchSendAuxRecord", true);
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            ServicePointManager.Expect100Continue = true;
            ServicePointManager.DefaultConnectionLimit = Math.Max(ServicePointManager.DefaultConnectionLimit, 100);
        }

        public ScraperService(HydraTorrentSettings settings)
        {
            _settings = settings;

            var handler = new HttpClientHandler()
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };

            _httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            _httpClient.DefaultRequestHeaders.Clear();
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36");
            _httpClient.DefaultRequestHeaders.Add("Accept", "application/json");
        }

        /// <summary>
        /// Text wrapped in slashes ("/^elden.*v1\.1\d/") is always treated as a regular expression.
        /// </summary>
        public static bool LooksLikeRegexLiteral(string query, out string pattern, out bool ignoreCase)
        {
            pattern = null;
            ignoreCase = true;
            if (string.IsNullOrEmpty(query)) return false;

            var m = Regex.Match(query.Trim(), @"^/(.+)/([a-z]*)$", RegexOptions.Singleline);
            if (!m.Success) return false;

            pattern = m.Groups[1].Value;
            // "/Pattern/" is case-insensitive like the normal search; "/Pattern/c" is case-sensitive.
            ignoreCase = !m.Groups[2].Value.Contains("c");
            return true;
        }

        /// <summary>Builds the search regex, or returns an error message for an invalid pattern.</summary>
        public static Regex BuildRegex(string query, bool regexMode, out string error)
        {
            error = null;
            string pattern;
            bool ignoreCase = true;

            if (LooksLikeRegexLiteral(query, out var literal, out var ic))
            {
                pattern = literal;
                ignoreCase = ic;
            }
            else if (regexMode)
            {
                pattern = query.Trim();
            }
            else
            {
                return null;
            }

            try
            {
                var options = RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
                return new Regex(pattern, options, RegexTimeout);
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return null;
            }
        }

        public Task<List<TorrentResult>> SearchAsync(string query) => SearchAsync(query, null);

        public async Task<List<TorrentResult>> SearchAsync(string query, Regex regex)
        {
            if ((regex == null && string.IsNullOrWhiteSpace(query)) || _settings.Sources == null || _settings.Sources.Count == 0)
                return new List<TorrentResult>();

            var cacheKey = (regex != null ? "re:" + regex + "|" + regex.Options : "q:" + query.Trim().ToLowerInvariant());

            if (_searchCache.TryGetValue(cacheKey, out var cached) && DateTime.Now - cached.Timestamp < _cacheDuration)
            {
                HydraTorrent.logger.Debug($"[SearchCache] Hit for '{cacheKey}' ({cached.Results.Count} results)");
                return cached.Results;
            }

            var scrapers = GetScrapers();

            bool anyFailed = false;
            var tasks = scrapers.Select(async s =>
            {
                try
                {
                    var found = await s.SearchAsync(query, _httpClient, regex);
                    if (!s.IsLoaded) anyFailed = true; // download/Cloudflare failure: empty, not "no matches"
                    return found;
                }
                catch (Exception ex)
                {
                    anyFailed = true;
                    HydraTorrent.logger.Warn($"Ошибка поиска в источнике: {ex.Message}");
                    return new List<TorrentResult>();
                }
            });

            var resultsArrays = await Task.WhenAll(tasks);
            var results = resultsArrays.SelectMany(r => r).ToList();

            // Don't remember failures or empty answers: a source that was briefly unreachable
            // (or still loading) would otherwise keep returning nothing for this query for an hour.
            if (anyFailed || results.Count == 0)
            {
                HydraTorrent.logger.Debug($"[SearchCache] Not caching '{cacheKey}' ({results.Count} results, failed={anyFailed})");
                return results;
            }

            _searchCache[cacheKey] = new CachedResults { Results = results, Timestamp = DateTime.Now };

            var expiredKeys = _searchCache.Where(kvp => DateTime.Now - kvp.Value.Timestamp > _cacheDuration).ToList();
            foreach (var key in expiredKeys)
            {
                _searchCache.Remove(key.Key);
            }

            HydraTorrent.logger.Debug($"[SearchCache] Miss for '{cacheKey}' ({results.Count} results, cached)");
            return results;
        }

        private List<JsonSourceScraper> GetScrapers()
        {
            var scrapers = new List<JsonSourceScraper>();
            if (_settings.Sources == null) return scrapers;

            foreach (var source in _settings.Sources)
            {
                if (string.IsNullOrWhiteSpace(source.Url)) continue;
                string displayName = string.IsNullOrWhiteSpace(source.Name) ? "Source" : source.Name;
                var key = displayName + "|" + source.Url.Trim();
                scrapers.Add(_scrapers.GetOrAdd(key, _ => new JsonSourceScraper(displayName, source.Url.Trim())));
            }
            return scrapers;
        }

        /// <summary>Downloads every configured source (each is cached for an hour). Failures are logged, not thrown.</summary>
        public async Task EnsureSourcesLoadedAsync()
        {
            await Task.WhenAll(GetScrapers().Select(async s =>
            {
                try { await s.EnsureLoadedAsync(_httpClient).ConfigureAwait(false); }
                catch (Exception ex) { HydraTorrent.logger.Warn($"[{s.SourceName}] load failed: {ex.Message}"); }
            })).ConfigureAwait(false);
        }

        /// <summary>Names of the configured sources, in settings order.</summary>
        public List<string> SourceNames()
        {
            return GetScrapers()
                .Select(s => s.SourceName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// Names of the loaded sources that have a release of this game (whole-title match, see
        /// JsonSourceScraper.HasRelease). Call EnsureSourcesLoadedAsync first.
        /// </summary>
        public List<string> SourcesWithGame(string gameName)
        {
            return GetScrapers()
                .Where(s => s.IsLoaded && s.HasRelease(gameName))
                .Select(s => s.SourceName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public void ClearCache()
        {
            _searchCache.Clear();
            _scrapers.Clear();
        }

        /// <summary>
        /// Orders results newest-version first (then newest upload), and optionally keeps only
        /// the releases at the latest version of each game.
        /// </summary>
        public static List<TorrentResult> OrderByLatestVersion(IEnumerable<TorrentResult> results, bool latestOnly)
        {
            var ordered = results
                .OrderByDescending(r => r.VersionInfo)
                .ThenByDescending(r => r.UploadDate ?? DateTime.MinValue)
                .ToList();

            if (!latestOnly) return ordered;

            var keep = new HashSet<TorrentResult>();
            foreach (var group in ordered.GroupBy(r => string.IsNullOrEmpty(r.BaseTitle) ? r.Name : r.BaseTitle))
            {
                var best = group.First();
                if (best.VersionInfo.HasValue)
                {
                    // Keep every release at the top version (e.g. two repackers of the same build).
                    foreach (var r in group.Where(r => r.VersionInfo.CompareTo(best.VersionInfo) == 0))
                        keep.Add(r);
                }
                else
                {
                    keep.Add(best);
                }
            }

            return ordered.Where(keep.Contains).ToList();
        }

        private class CachedResults
        {
            public List<TorrentResult> Results { get; set; }
            public DateTime Timestamp { get; set; }
        }
    }

    public interface IScraper
    {
        Task<List<TorrentResult>> SearchAsync(string query, HttpClient client, Regex regex = null);
    }
}
