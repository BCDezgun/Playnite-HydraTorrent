using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HydraTorrent.Services
{
    /// <summary>
    /// The catalogue database Hydra Launcher uses: ~220k games with genres, Steam tags, developers and
    /// publishers, searchable server-side. Same public endpoints the Hydra app calls without logging in.
    /// Nothing about the user is sent: only the search filters.
    /// </summary>
    public class HydraCatalogueService
    {
        private const string Api = "https://api.hydralauncher.gg";
        public const int PageSize = 50;
        private static readonly TimeSpan NamesCacheAge = TimeSpan.FromHours(24);   // as Hydra does

        private static readonly HttpClient Http = CreateClient();
        private static readonly SemaphoreSlim MetaLock = new SemaphoreSlim(1, 1);
        private static List<string> _genres;
        private static List<KeyValuePair<int, string>> _tags;
        private static readonly Dictionary<string, List<string>> _names = new Dictionary<string, List<string>>();

        private static HttpClient CreateClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var c = new HttpClient(new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            })
            { Timeout = TimeSpan.FromSeconds(30) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            return c;
        }

        /// <summary>Genre names (Action, RPG, …).</summary>
        public async Task<List<string>> GetGenresAsync(CancellationToken ct = default)
        {
            if (_genres != null) return _genres;
            var json = await GetAsync("/catalogue/steam/genres?language=en", ct).ConfigureAwait(false);
            return _genres = JArray.Parse(json).Select(t => (string)t).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        }

        /// <summary>Steam user tags: id → name (the ids are Steam's tag ids).</summary>
        public async Task<List<KeyValuePair<int, string>>> GetTagsAsync(CancellationToken ct = default)
        {
            if (_tags != null) return _tags;
            var json = await GetAsync("/catalogue/steam/tags?language=en", ct).ConfigureAwait(false);
            return _tags = JObject.Parse(json).Properties()
                .Where(p => p.Value.Type == JTokenType.Integer)
                .Select(p => new KeyValuePair<int, string>((int)p.Value, p.Name))
                .ToList();
        }

        /// <summary>
        /// Every developer or publisher name ("developers" / "publishers"), ~130k each. Kept on disk for a
        /// day, like Hydra, since each list is a couple of MB.
        /// </summary>
        public async Task<List<string>> GetNamesAsync(string list, CancellationToken ct = default)
        {
            if (list != "developers" && list != "publishers") throw new ArgumentException(nameof(list));
            await MetaLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_names.TryGetValue(list, out var cached)) return cached;

                var file = Path.Combine(Path.GetTempPath(), "HydraTorrent", $"catalogue-{list}.json");
                string json = null;
                try
                {
                    if (File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < NamesCacheAge)
                        json = File.ReadAllText(file, Encoding.UTF8);
                }
                catch (IOException) { }

                if (json == null)
                {
                    try
                    {
                        json = await GetAsync("/catalogue/steam/" + list, ct).ConfigureAwait(false);
                        try
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(file));
                            File.WriteAllText(file, json, Encoding.UTF8);
                        }
                        catch (IOException) { }
                    }
                    catch (Exception) when (File.Exists(file))
                    {
                        json = File.ReadAllText(file, Encoding.UTF8);   // offline: an old list beats none
                    }
                }

                var names = JArray.Parse(json).Select(t => ((string)t)?.Trim().Trim('​', '‌', '‍', '﻿').Trim())
                    .Where(n => !string.IsNullOrEmpty(n) && n.Any(char.IsLetterOrDigit))   // drops "-", "--", …
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                _names[list] = names;
                return names;
            }
            finally
            {
                MetaLock.Release();
            }
        }

        public async Task<CataloguePage> SearchAsync(CatalogueQuery q, int start, CancellationToken ct = default)
        {
            string sortBy, order;
            switch (q.Sort)
            {
                case CatalogueSort.Newest: sortBy = "releaseDate"; order = "desc"; break;
                case CatalogueSort.TopRated: sortBy = "reviewScore"; order = "desc"; break;
                case CatalogueSort.Name: sortBy = "alphabetical"; order = "asc"; break;
                default: sortBy = "popularity"; order = "desc"; break;
            }

            var body = new JObject
            {
                ["title"] = q.Term?.Trim() ?? "",
                ["sortBy"] = sortBy,
                ["sortOrder"] = order,
                ["tags"] = new JArray(q.TagIds ?? new List<int>()),
                ["genres"] = new JArray(q.Genres ?? new List<string>()),
                ["developers"] = new JArray(q.Developers ?? new List<string>()),
                ["publishers"] = new JArray(q.Publishers ?? new List<string>()),
                ["downloadSourceFingerprints"] = new JArray(),
                ["downloadSourceIds"] = new JArray(),
                ["protondbSupportBadges"] = new JArray(),
                ["deckCompatibility"] = new JArray(),
                ["take"] = PageSize,
                ["skip"] = start
            };
            if (q.YearFrom.HasValue || q.YearTo.HasValue)
            {
                var range = new JObject();
                if (q.YearFrom.HasValue) range["gte"] = q.YearFrom.Value;
                if (q.YearTo.HasValue) range["lte"] = q.YearTo.Value;
                body["releaseYear"] = range;
            }

            string json;
            using (var content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json"))
            using (var resp = await Http.PostAsync(Api + "/catalogue/search", content, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            }

            var root = JObject.Parse(json);
            var edges = root["edges"] as JArray ?? new JArray();
            var page = new CataloguePage
            {
                TotalCount = (int?)root["count"] ?? 0,
                NextStart = start + PageSize
            };

            foreach (var e in edges)
            {
                // Steam games only: their app id gives the cover and matches the rest of the plugin.
                if (!string.Equals((string)e["shop"], "steam", StringComparison.OrdinalIgnoreCase)) continue;
                if (!int.TryParse((string)e["objectId"], out var appId)) continue;
                var title = ((string)e["title"])?.Trim();
                if (string.IsNullOrEmpty(title)) continue;

                page.Items.Add(new CatalogueEntry
                {
                    AppId = appId,
                    Name = title,
                    Year = (int?)e["releaseYear"],
                    Genres = (e["genres"] as JArray)?.Select(g => (string)g).Where(g => !string.IsNullOrEmpty(g)).ToList()
                             ?? new List<string>(),
                    CapsuleUrl = (string)e["libraryImageUrl"]
                });
            }

            if (edges.Count == 0) page.NextStart = page.TotalCount;
            return page;
        }

        private static async Task<string> GetAsync(string path, CancellationToken ct)
        {
            using (var resp = await Http.GetAsync(Api + path, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }
    }
}
