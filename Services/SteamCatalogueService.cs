using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HtmlAgilityPack;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HydraTorrent.Services
{
    public enum CatalogueSort
    {
        Popularity,
        Newest,
        TopRated,
        Name
    }

    public class CatalogueQuery
    {
        public string Term { get; set; }
        public CatalogueSort Sort { get; set; } = CatalogueSort.Popularity;
        public IList<int> TagIds { get; set; } = new List<int>();
        /// <summary>Exact Steam developer name (Steam matches it case-sensitively and takes only one).</summary>
        public string Developer { get; set; }
    }

    public class CatalogueEntry
    {
        public int AppId { get; set; }
        public string Name { get; set; }
        public string ReleasedText { get; set; }
        public int? Year { get; set; }
        public IList<int> TagIds { get; set; } = new List<int>();
        public string ReviewSummary { get; set; }
        public string CapsuleUrl { get; set; }

        public string HeaderUrl =>
            $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{AppId}/header.jpg";
    }

    public class CataloguePage
    {
        public List<CatalogueEntry> Items { get; set; } = new List<CatalogueEntry>();
        public int TotalCount { get; set; }
        public int NextStart { get; set; }
        public bool HasMore => NextStart < TotalCount;
    }

    /// <summary>
    /// Game catalogue backed by the Steam store search (the same listing the store's own search page
    /// uses), plus Steam's tag list for genres. Steam has no public API for this, so the JSON endpoint
    /// returns rendered rows that are parsed here.
    /// </summary>
    public class SteamCatalogueService
    {
        public const int PageSize = 50;

        private static readonly HttpClient Http = CreateClient();
        private static Dictionary<int, string> _tags;
        private static List<KeyValuePair<int, string>> _tagsByPopularity;

        /// <summary>The tags in Steam's order (most used first). Call GetTagsAsync first.</summary>
        public IReadOnlyList<KeyValuePair<int, string>> TagsByPopularity =>
            _tagsByPopularity ?? new List<KeyValuePair<int, string>>();
        private static readonly SemaphoreSlim TagLock = new SemaphoreSlim(1, 1);

        private static HttpClient CreateClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var c = new HttpClient(new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            })
            { Timeout = TimeSpan.FromSeconds(30) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.8");
            return c;
        }

        /// <summary>Steam's user tags (genres, themes, features): id → English name. Cached for the session.</summary>
        public async Task<IReadOnlyDictionary<int, string>> GetTagsAsync(CancellationToken ct = default)
        {
            if (_tags != null) return _tags;
            await TagLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_tags != null) return _tags;
                var json = await GetStringAsync("https://store.steampowered.com/tagdata/populartags/english", ct)
                    .ConfigureAwait(false);
                // The endpoint lists tags most-used first; keep that order for the genre filter.
                var ordered = JArray.Parse(json)
                    .Select(t => new { Id = (int?)t["tagid"], Name = (string)t["name"] })
                    .Where(t => t.Id.HasValue && !string.IsNullOrWhiteSpace(t.Name))
                    .GroupBy(t => t.Id.Value)
                    .Select(g => new KeyValuePair<int, string>(g.Key, WebUtility.HtmlDecode(g.First().Name)))
                    .ToList();
                _tagsByPopularity = ordered;
                _tags = ordered.ToDictionary(kv => kv.Key, kv => kv.Value);
                return _tags;
            }
            finally
            {
                TagLock.Release();
            }
        }

        public async Task<CataloguePage> SearchAsync(CatalogueQuery q, int start, CancellationToken ct = default)
        {
            var url = BuildUrl(q, start);
            var json = await GetStringAsync(url, ct).ConfigureAwait(false);
            var root = JObject.Parse(json);

            var page = new CataloguePage
            {
                TotalCount = (int?)root["total_count"] ?? 0,
                NextStart = start + PageSize
            };

            var html = (string)root["results_html"];
            if (!string.IsNullOrWhiteSpace(html))
                page.Items = ParseRows(html);

            // Steam occasionally reports a larger total than it will page through.
            if (page.Items.Count == 0) page.NextStart = page.TotalCount;
            return page;
        }

        internal static string BuildUrl(CatalogueQuery q, int start)
        {
            var p = new List<string>
            {
                "query",
                "start=" + start,
                "count=" + PageSize,
                "category1=998",        // games only (no DLC, soundtracks, software)
                "infinite=1",
                "json=1",
                "cc=us",
                "l=english"
            };

            var term = q.Term?.Trim();
            if (!string.IsNullOrEmpty(term))
                p.Add("term=" + Uri.EscapeDataString(term));

            switch (q.Sort)
            {
                case CatalogueSort.Newest: p.Add("sort_by=Released_DESC"); break;
                case CatalogueSort.TopRated: p.Add("sort_by=Reviews_DESC"); break;
                case CatalogueSort.Name: p.Add("sort_by=Name_ASC"); break;
                default:
                    // With a search term, Steam's relevance order is best; otherwise list best sellers.
                    if (string.IsNullOrEmpty(term)) p.Add("filter=topsellers");
                    break;
            }

            if (q.TagIds != null && q.TagIds.Count > 0)
                p.Add("tags=" + string.Join(",", q.TagIds));

            if (!string.IsNullOrWhiteSpace(q.Developer))
                p.Add("developer=" + Uri.EscapeDataString(q.Developer));

            return "https://store.steampowered.com/search/results/?" + string.Join("&", p);
        }

        private static readonly Regex YearRx = new Regex(@"\b(19[5-9]\d|20\d\d)\b", RegexOptions.Compiled);

        internal static List<CatalogueEntry> ParseRows(string html)
        {
            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var rows = doc.DocumentNode.SelectNodes("//a[contains(concat(' ', normalize-space(@class), ' '), ' search_result_row ')]");
            var list = new List<CatalogueEntry>();
            if (rows == null) return list;

            foreach (var row in rows)
            {
                // Bundles and packages have no single app id: skip them.
                if (!int.TryParse(row.GetAttributeValue("data-ds-appid", ""), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var appId))
                    continue;

                var title = row.SelectSingleNode(".//span[@class='title']")?.InnerText;
                if (string.IsNullOrWhiteSpace(title)) continue;

                var released = WebUtility.HtmlDecode(
                    row.SelectSingleNode(".//div[contains(@class,'search_released')]")?.InnerText ?? "").Trim();
                var yearMatch = YearRx.Match(released);

                var entry = new CatalogueEntry
                {
                    AppId = appId,
                    Name = WebUtility.HtmlDecode(title).Trim(),
                    ReleasedText = released,
                    Year = yearMatch.Success ? int.Parse(yearMatch.Value, CultureInfo.InvariantCulture) : (int?)null,
                    CapsuleUrl = row.SelectSingleNode(".//div[@class='search_capsule']/img")?.GetAttributeValue("src", null)
                };

                var tagJson = WebUtility.HtmlDecode(row.GetAttributeValue("data-ds-tagids", ""));
                if (!string.IsNullOrWhiteSpace(tagJson))
                {
                    try { entry.TagIds = JsonConvert.DeserializeObject<List<int>>(tagJson) ?? new List<int>(); }
                    catch (JsonException) { }
                }

                var review = row.SelectSingleNode(".//span[contains(@class,'search_review_summary')]")
                    ?.GetAttributeValue("data-tooltip-html", null);
                if (!string.IsNullOrEmpty(review))
                {
                    // "Very Positive<br>91% of the 305,631 user reviews ..." → "Very Positive · 91%"
                    var parts = WebUtility.HtmlDecode(review).Split(new[] { "<br>" }, StringSplitOptions.None);
                    var pct = Regex.Match(parts.Length > 1 ? parts[1] : "", @"\d+%");
                    entry.ReviewSummary = parts[0].Trim() + (pct.Success ? " · " + pct.Value : "");
                }

                list.Add(entry);
            }

            return list;
        }

        /// <summary>Steam's main game genres. They are also tags, so they filter the same way.</summary>
        public static readonly string[] GenreNames =
        {
            "Action", "Adventure", "Casual", "Early Access", "Free to Play", "Indie", "Massively Multiplayer",
            "Racing", "RPG", "Simulation", "Sports", "Strategy"
        };

        private static readonly Dictionary<int, List<string>> DeveloperCache = new Dictionary<int, List<string>>();

        /// <summary>
        /// Developer names per app, from Steam's store browse API (no key needed, 100 apps per request).
        /// Cached for the session; apps Steam doesn't return get an empty list.
        /// </summary>
        public async Task<Dictionary<int, List<string>>> GetDevelopersAsync(IEnumerable<int> appIds, CancellationToken ct = default)
        {
            var result = new Dictionary<int, List<string>>();
            var missing = new List<int>();
            lock (DeveloperCache)
            {
                foreach (var id in appIds.Distinct())
                {
                    if (DeveloperCache.TryGetValue(id, out var d)) result[id] = d;
                    else missing.Add(id);
                }
            }

            for (int i = 0; i < missing.Count; i += 100)
            {
                var batch = missing.Skip(i).Take(100).ToList();
                var input = new JObject
                {
                    ["ids"] = new JArray(batch.Select(id => new JObject { ["appid"] = id })),
                    ["context"] = new JObject { ["language"] = "english", ["country_code"] = "US" },
                    ["data_request"] = new JObject { ["include_basic_info"] = true }
                };
                var url = "https://api.steampowered.com/IStoreBrowseService/GetItems/v1?input_json="
                          + Uri.EscapeDataString(input.ToString(Formatting.None));
                var json = await GetStringAsync(url, ct).ConfigureAwait(false);
                var items = JObject.Parse(json)["response"]?["store_items"] as JArray;

                var found = new Dictionary<int, List<string>>();
                if (items != null)
                {
                    foreach (var it in items)
                    {
                        var id = (int?)it["appid"] ?? (int?)it["id"];
                        if (!id.HasValue) continue;
                        found[id.Value] = (it["basic_info"]?["developers"] as JArray)?
                            .Select(d => (string)d["name"])
                            .Where(n => !string.IsNullOrWhiteSpace(n))
                            .Select(n => n.Trim())
                            .Distinct()
                            .ToList() ?? new List<string>();
                    }
                }

                lock (DeveloperCache)
                {
                    foreach (var id in batch)
                    {
                        var devs = found.TryGetValue(id, out var d) ? d : new List<string>();
                        DeveloperCache[id] = devs;
                        result[id] = devs;
                    }
                }
            }
            return result;
        }

        private static async Task<string> GetStringAsync(string url, CancellationToken ct)
        {
            using (var resp = await Http.GetAsync(url, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }
    }
}
