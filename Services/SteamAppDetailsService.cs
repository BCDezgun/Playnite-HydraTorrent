using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace HydraTorrent.Services
{
    public class SteamScreenshot
    {
        public string Thumbnail { get; set; }
        public string Full { get; set; }
    }

    /// <summary>What the catalogue's details pane shows about one game.</summary>
    public class SteamAppDetails
    {
        public int AppId { get; set; }
        public string Name { get; set; }
        public string ShortDescription { get; set; }
        public string HeaderImage { get; set; }
        public List<SteamScreenshot> Screenshots { get; set; } = new List<SteamScreenshot>();
        public List<string> Developers { get; set; } = new List<string>();
        public List<string> Publishers { get; set; } = new List<string>();
        public List<string> Genres { get; set; } = new List<string>();
        public string ReleaseDate { get; set; }
        public bool ComingSoon { get; set; }
        public int? Metacritic { get; set; }
        public bool Windows { get; set; }
        public bool Mac { get; set; }
        public bool Linux { get; set; }
        public bool IsFree { get; set; }
        public string Price { get; set; }
    }

    /// <summary>
    /// Store details (description, screenshots, developers…) from Steam's public appdetails endpoint,
    /// fetched only when the user opens a game and cached for the session.
    /// </summary>
    public class SteamAppDetailsService
    {
        private static readonly HttpClient Http = CreateClient();
        private static readonly ConcurrentDictionary<int, Task<SteamAppDetails>> Cache =
            new ConcurrentDictionary<int, Task<SteamAppDetails>>();

        private static HttpClient CreateClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var c = new HttpClient(new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            })
            { Timeout = TimeSpan.FromSeconds(20) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            return c;
        }

        public Task<SteamAppDetails> GetAsync(int appId)
        {
            var task = Cache.GetOrAdd(appId, FetchAsync);
            // Don't keep failures: the next look retries.
            task.ContinueWith(t => Cache.TryRemove(appId, out _),
                CancellationToken.None, TaskContinuationOptions.NotOnRanToCompletion, TaskScheduler.Default);
            return task;
        }

        private static async Task<SteamAppDetails> FetchAsync(int appId)
        {
            var url = $"https://store.steampowered.com/api/appdetails?appids={appId}&l=english&cc=us";
            var json = await Http.GetStringAsync(url).ConfigureAwait(false);
            return Parse(appId, json);
        }

        /// <summary>Parses the appdetails response; null when Steam has no data for the app.</summary>
        public static SteamAppDetails Parse(int appId, string json)
        {
            var root = JObject.Parse(json);
            var entry = root[appId.ToString()] as JObject;
            if (entry == null || entry["success"]?.Type != JTokenType.Boolean || !(bool)entry["success"]) return null;
            var d = entry["data"] as JObject;
            if (d == null) return null;

            List<string> Strings(JToken t) =>
                (t as JArray)?.Select(x => (string)x).Where(s => !string.IsNullOrWhiteSpace(s)).ToList() ?? new List<string>();

            return new SteamAppDetails
            {
                AppId = appId,
                Name = (string)d["name"],
                ShortDescription = CatalogueFormatting.StripHtml((string)d["short_description"]),
                HeaderImage = (string)d["header_image"],
                Screenshots = (d["screenshots"] as JArray)?.OfType<JObject>()
                    .Select(s => new SteamScreenshot { Thumbnail = (string)s["path_thumbnail"], Full = (string)s["path_full"] })
                    .Where(s => !string.IsNullOrEmpty(s.Thumbnail))
                    .ToList() ?? new List<SteamScreenshot>(),
                Developers = Strings(d["developers"]),
                Publishers = Strings(d["publishers"]),
                Genres = (d["genres"] as JArray)?.Select(g => (string)g["description"]).Where(s => !string.IsNullOrEmpty(s)).ToList()
                         ?? new List<string>(),
                ReleaseDate = (string)d["release_date"]?["date"],
                ComingSoon = d["release_date"]?["coming_soon"]?.Type == JTokenType.Boolean && (bool)d["release_date"]["coming_soon"],
                Metacritic = d["metacritic"]?["score"]?.Type == JTokenType.Integer ? (int?)d["metacritic"]["score"] : null,
                Windows = d["platforms"]?["windows"]?.Type == JTokenType.Boolean && (bool)d["platforms"]["windows"],
                Mac = d["platforms"]?["mac"]?.Type == JTokenType.Boolean && (bool)d["platforms"]["mac"],
                Linux = d["platforms"]?["linux"]?.Type == JTokenType.Boolean && (bool)d["platforms"]["linux"],
                IsFree = d["is_free"]?.Type == JTokenType.Boolean && (bool)d["is_free"],
                Price = (string)d["price_overview"]?["final_formatted"]
            };
        }
    }
}
