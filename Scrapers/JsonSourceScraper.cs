using HydraTorrent.Models;
using HydraTorrent.Services;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace HydraTorrent.Scrapers
{
    public class JsonSourceScraper : IScraper
    {
        private readonly string _sourceUrl;
        private readonly string _sourceName;
        private List<HydraRepack> _repackList = new List<HydraRepack>();
        private bool _isLoaded = false;
        private DateTime _lastLoadTime = DateTime.MinValue;
        private readonly TimeSpan _cacheDuration = TimeSpan.FromHours(1);
        
        // Индекс для быстрого поиска: слово -> список репаков
        private Dictionary<string, HashSet<HydraRepack>> _searchIndex = new Dictionary<string, HashSet<HydraRepack>>();
        private bool _isIndexBuilt = false;

        /// <summary>True once the source's JSON has been downloaded and parsed.</summary>
        public bool IsLoaded => _isLoaded;

        public string SourceName => _sourceName;

        public Task EnsureLoadedAsync(HttpClient client) => LoadDataAsync(client);

        // ── "Does this source have game X?" (catalogue badges) ─────────────────────
        // Stricter than search: the release title must *start* with the whole game name, and the next
        // word must not be a sequel number. So "Elden Ring" matches "[DL] Elden Ring v1.16 + DLC" but
        // "Spider-Man" does not match "Spider-Man 2", and "Grand Theft Auto" does not match "... V".

        private Dictionary<string, List<string[]>> _titleIndex; // first word → word lists of titles
        private readonly object _titleIndexLock = new object();

        private static readonly Regex LeadingTags = new Regex(@"^\s*(?:(?:\[[^\]]*\]|\([^)]*\)|\{[^}]*\})\s*)+", RegexOptions.Compiled);
        // "v1.2.3", "v 4.630.0.0", "2.1012.0.0" → one neutral word, so versions never look like sequels.
        private static readonly Regex DottedVersion = new Regex(@"\bv?\s?\d+(?:\.\d+)+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly HashSet<string> SequelWords = new HashSet<string>(
            new[] { "ii", "iii", "iv", "v", "vi", "vii", "viii", "ix", "x", "xi", "xii" }
                .Concat(Enumerable.Range(2, 29).Select(i => i.ToString(CultureInfo.InvariantCulture))));

        internal static string[] TitleWords(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return new string[0];
            var s = LeadingTags.Replace(title, "");
            s = DottedVersion.Replace(s, " ver ");
            s = Apostrophes.Replace(s.ToLowerInvariant(), "");
            return NonWord.Split(s).Where(w => w.Length > 0).ToArray();
        }

        private Dictionary<string, List<string[]>> GetTitleIndex()
        {
            lock (_titleIndexLock)
            {
                if (_titleIndex != null) return _titleIndex;
                var idx = new Dictionary<string, List<string[]>>();
                foreach (var r in _repackList)
                {
                    var words = TitleWords(r.Title);
                    if (words.Length == 0) continue;
                    if (!idx.TryGetValue(words[0], out var list)) idx[words[0]] = list = new List<string[]>();
                    list.Add(words);
                }
                return _titleIndex = idx;
            }
        }

        /// <summary>True if this source has a release of <paramref name="gameName"/>. Loads nothing: call EnsureLoadedAsync first.</summary>
        public bool HasRelease(string gameName)
        {
            if (!_isLoaded) return false;
            // Spacing and hyphens differ between stores and release names ("Spider-Man" / "Spiderman"),
            // so compare the joined words.
            var target = string.Concat(TitleWords(gameName));
            if (target.Length == 0) return false;

            var idx = GetTitleIndex();
            for (int len = 1; len <= target.Length; len++)
            {
                if (!idx.TryGetValue(target.Substring(0, len), out var titles)) continue;
                foreach (var words in titles)
                    if (StartsWithName(words, target)) return true;
            }
            return false;
        }

        private static bool StartsWithName(string[] words, string target)
        {
            int consumed = 0, i = 0;
            while (i < words.Length && consumed < target.Length)
            {
                var w = words[i];
                if (string.CompareOrdinal(target, consumed, w, 0, w.Length) != 0 || consumed + w.Length > target.Length)
                    return false;
                consumed += w.Length;
                i++;
            }
            if (consumed != target.Length) return false;
            if (i >= words.Length) return true;

            var next = words[i];
            // "v" followed by a number is a version ("Game v 1"), not "Game V".
            if (next == "v" && i + 1 < words.Length && words[i + 1].All(char.IsDigit)) return true;
            return !SequelWords.Contains(next);
        }

        public JsonSourceScraper(string sourceName, string sourceUrl)
        {
            _sourceName = sourceName;
            _sourceUrl = sourceUrl;
            System.Diagnostics.Debug.WriteLine($"[{_sourceName}] Scraper initialized");
        }

        private async Task LoadDataAsync(HttpClient client)
        {
            // Проверяем кэш
            if (_isLoaded && DateTime.Now - _lastLoadTime < _cacheDuration)
            {
                return;
            }

            try
            {
                System.Diagnostics.Debug.WriteLine($"[{_sourceName}] Loading database...");

                // Сначала пробуем загрузить напрямую
                try
                {
                    var json = await client.GetStringAsync(_sourceUrl);
                    var root = JsonConvert.DeserializeObject<FitGirlRoot>(json);

                    var validation = JsonSourceValidator.Validate(root);
                    if (validation.IsValid)
                    {
                        _repackList = Usable(root.Downloads);
                        _isLoaded = true;
                        _lastLoadTime = DateTime.Now;
                        _isIndexBuilt = false; // Сбрасываем индекс при новой загрузке
                        _titleIndex = null;
                        System.Diagnostics.Debug.WriteLine($"[{_sourceName}] Loaded directly: {validation.ValidItemsCount} valid repacks");
                        HydraTorrent.logger.Info($"[{_sourceName}] Loaded directly: {validation.ValidItemsCount} valid repacks");

                        if (validation.InvalidItemsCount > 0)
                        {
                            HydraTorrent.logger.Warn($"[{_sourceName}] {validation.InvalidItemsCount} invalid items skipped");
                        }
                        return;
                    }
                    else
                    {
                        HydraTorrent.logger.Warn($"[{_sourceName}] Validation failed: {string.Join("; ", validation.Errors)}");
                    }
                }
                catch (HttpRequestException ex) when (ex.Message.Contains("403"))
                {
                    // Cloudflare блокирует - используем WebView2
                    System.Diagnostics.Debug.WriteLine($"[{_sourceName}] HTTP 403, trying WebView2...");
                    HydraTorrent.logger.Info($"[{_sourceName}] HTTP 403, trying WebView2...");
                }
                catch (HttpRequestException)
                {
                    // Другие HTTP ошибки - пробуем WebView2
                    System.Diagnostics.Debug.WriteLine($"[{_sourceName}] HTTP error, trying WebView2...");
                }

                // Fallback на WebView2
                if (CloudflareBypassService.IsWebView2Available())
                {
                    var cfService = CloudflareBypassService.Instance;
                    var rootCf = await cfService.FetchJsonAsync<FitGirlRoot>(_sourceUrl);

                    var validation = JsonSourceValidator.Validate(rootCf);
                    if (validation.IsValid)
                    {
                        _repackList = Usable(rootCf.Downloads);
                        _isLoaded = true;
                        _lastLoadTime = DateTime.Now;
                        _isIndexBuilt = false; // Сбрасываем индекс при новой загрузке
                        _titleIndex = null;
                        System.Diagnostics.Debug.WriteLine($"[{_sourceName}] Loaded via WebView2: {validation.ValidItemsCount} valid repacks");
                        HydraTorrent.logger.Info($"[{_sourceName}] Loaded via WebView2: {validation.ValidItemsCount} valid repacks");

                        if (validation.InvalidItemsCount > 0)
                        {
                            HydraTorrent.logger.Warn($"[{_sourceName}] {validation.InvalidItemsCount} invalid items skipped");
                        }
                        return;
                    }
                    else
                    {
                        HydraTorrent.logger.Warn($"[{_sourceName}] Validation failed (WebView2): {string.Join("; ", validation.Errors)}");
                    }
                }
                else
                {
                    HydraTorrent.logger.Warn($"[{_sourceName}] WebView2 not available, cannot bypass Cloudflare");
                }

                System.Diagnostics.Debug.WriteLine($"[{_sourceName}] Failed to load");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[{_sourceName}] Error: {ex.Message}");
                HydraTorrent.logger.Error(ex, $"[{_sourceName}] Error loading data");
            }
        }

        /// <summary>
        /// Строит поисковый индекс для быстрого поиска по словам
        /// </summary>
        private void BuildSearchIndex()
        {
            if (_isIndexBuilt || !_isLoaded)
                return;

            _searchIndex.Clear();

            foreach (var repack in _repackList)
            {
                if (string.IsNullOrEmpty(repack.Title))
                    continue;

                foreach (var word in Tokenize(repack.Title, includeCompounds: true))
                {
                    if (!_searchIndex.TryGetValue(word, out var set))
                        _searchIndex[word] = set = new HashSet<HydraRepack>();
                    set.Add(repack);
                }
            }

            _isIndexBuilt = true;
            System.Diagnostics.Debug.WriteLine($"[{_sourceName}] Search index built: {_searchIndex.Count} unique words");
            HydraTorrent.logger.Info($"[{_sourceName}] Search index built: {_searchIndex.Count} unique words");
        }

        private static readonly Regex Apostrophes = new Regex(@"['’‘`´]", RegexOptions.Compiled);
        private static readonly Regex NonWord = new Regex(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);

        /// <summary>
        /// Splits a title or query into lowercase search words. Apostrophes are dropped rather than split on,
        /// so "Marvel's", "Marvel’s" and "Marvels" all become "marvels". With <paramref name="includeCompounds"/>
        /// a hyphenated or dotted word also yields its joined form ("Spider-Man" → "spiderman"), so typing
        /// either spelling finds it.
        /// </summary>
        internal static IEnumerable<string> Tokenize(string text, bool includeCompounds)
        {
            if (string.IsNullOrWhiteSpace(text)) yield break;

            foreach (var chunk in Apostrophes.Replace(text.ToLowerInvariant(), "")
                         .Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = NonWord.Split(chunk).Where(p => p.Length > 0).ToList();
                foreach (var p in parts)
                    if (p.Length >= 2 || char.IsDigit(p[0])) // keep "2" so "Spider-Man 2" is distinct
                        yield return p;

                if (includeCompounds && parts.Count > 1)
                    yield return string.Concat(parts);
            }
        }

        private static string Compact(string s) =>
            NonWord.Replace(Apostrophes.Replace((s ?? "").ToLowerInvariant(), ""), "");

        private static List<HydraRepack> Usable(List<HydraRepack> all)
        {
            return all?
                .Where(r => !string.IsNullOrWhiteSpace(r.Title) && r.Uris != null && r.Uris.Any(JsonSourceValidator.IsUsableUri))
                .ToList() ?? new List<HydraRepack>();
        }

        private static long ParseSizeToBytes(string sizeString)
        {
            if (string.IsNullOrEmpty(sizeString)) return 0;

            var match = Regex.Match(sizeString, @"([\d\.,]+)\s*(TB|GB|MB|KB)", RegexOptions.IgnoreCase);
            if (!match.Success) return 0;

            if (!double.TryParse(match.Groups[1].Value.Replace(',', '.'), NumberStyles.Any,
                CultureInfo.InvariantCulture, out double value))
            {
                return 0;
            }

            string unit = match.Groups[2].Value.ToUpperInvariant();
            return unit switch
            {
                "TB" => (long)(value * 1024 * 1024 * 1024 * 1024),
                "GB" => (long)(value * 1024 * 1024 * 1024),
                "MB" => (long)(value * 1024 * 1024),
                "KB" => (long)(value * 1024),
                _ => 0
            };
        }

        private TorrentResult ToResult(HydraRepack r)
        {
            var uris = r.Uris.Where(JsonSourceValidator.IsUsableUri).Select(u => u.Trim()).Distinct().ToList();
            var result = new TorrentResult
            {
                Name = r.Title,
                Size = r.FileSize ?? "N/A",
                Magnet = uris.FirstOrDefault(u => u.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)) ?? "",
                Uris = uris,
                Source = _sourceName,
                Year = (r.UploadDate != null && r.UploadDate.Length >= 4) ? r.UploadDate.Substring(0, 4) : "",
                UploadDate = !string.IsNullOrEmpty(r.UploadDate) &&
                             DateTime.TryParse(r.UploadDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
                    ? date
                    : (DateTime?)null,
                SizeBytes = ParseSizeToBytes(r.FileSize),
                RepackType = TorrentResult.DetectRepackType(r.Title)
            };
            result.Version = result.VersionInfo.Display;
            return result;
        }

        /// <param name="regex">When set, titles are matched with this pattern instead of the word index.</param>
        public async Task<List<TorrentResult>> SearchAsync(string query, HttpClient client, Regex regex = null)
        {
            await LoadDataAsync(client);

            if (!_isLoaded || (regex == null && string.IsNullOrWhiteSpace(query)))
                return new List<TorrentResult>();

            if (regex != null)
                return SearchRegex(regex);

            if (!_isIndexBuilt)
                BuildSearchIndex();

            var queryWords = Tokenize(query, includeCompounds: false).Distinct().ToList();

            // Last resort: compare with all punctuation and spacing removed.
            var compactQuery = Compact(query);
            IEnumerable<HydraRepack> FullScan() => compactQuery.Length == 0
                ? Enumerable.Empty<HydraRepack>()
                : _repackList.Where(r => Compact(r.Title).Contains(compactQuery));

            if (queryWords.Count == 0)
                return FullScan().Select(ToResult).ToList();

            HashSet<HydraRepack> candidates = null;

            foreach (var word in queryWords)
            {
                // Prefix match, so "marvel" also finds "marvels" and "remaster" finds "remastered".
                // Exact hits alone are not enough: some titles are spelled "Marvel", others "Marvels".
                // Numbers must match exactly, or "Spider-Man 2" would match every "(2022)".
                HashSet<HydraRepack> matches;
                if (word.All(char.IsDigit))
                    matches = _searchIndex.TryGetValue(word, out var exact)
                        ? new HashSet<HydraRepack>(exact) : new HashSet<HydraRepack>();
                else
                    matches = new HashSet<HydraRepack>(_searchIndex
                        .Where(kvp => kvp.Key.StartsWith(word, StringComparison.Ordinal))
                        .SelectMany(kvp => kvp.Value));

                if (matches.Count == 0)
                {
                    candidates = new HashSet<HydraRepack>();
                    break;
                }

                if (candidates == null) candidates = new HashSet<HydraRepack>(matches);
                else candidates.IntersectWith(matches);
            }

            if (candidates == null || candidates.Count == 0)
                return FullScan().Select(ToResult).ToList();

            return candidates.Select(ToResult).ToList();
        }

        private List<TorrentResult> SearchRegex(Regex regex)
        {
            var results = new List<TorrentResult>();
            int timeouts = 0;

            foreach (var r in _repackList)
            {
                try
                {
                    if (regex.IsMatch(r.Title))
                        results.Add(ToResult(r));
                }
                catch (RegexMatchTimeoutException)
                {
                    // Pathological pattern: skip this title, give up if it keeps happening.
                    if (++timeouts > 20)
                    {
                        HydraTorrent.logger.Warn($"[{_sourceName}] Regex search aborted after repeated timeouts: {regex}");
                        break;
                    }
                }
            }

            return results;
        }
    }
}
