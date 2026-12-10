using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HydraTorrent.Services.Downloads.Hosters
{
    /// <summary>A concrete, downloadable file produced by resolving a hoster link.</summary>
    public class ResolvedFile
    {
        public string Url { get; set; }
        public string FileName { get; set; }
        public long? Size { get; set; }
        public Dictionary<string, string> Headers { get; set; } = new Dictionary<string, string>();
    }

    public class HosterException : Exception
    {
        public HosterException(string message) : base(message) { }
    }

    public enum HosterKind
    {
        /// <summary>Not an http(s) link.</summary>
        None,
        Generic,
        PixelDrain,
        Gofile,
        MediaFire,
        Rootz,
        FileKeeper,
        FuckingFast,
        /// <summary>Known host that needs a premium/debrid account, a captcha or Hydra's own backend.</summary>
        Unsupported
    }

    /// <summary>
    /// Turns hoster share pages into direct file links. Ported from Hydra Launcher's
    /// src/main/services/hosters/* (the hosters that do not depend on Hydra's paid backend).
    /// </summary>
    public static class HosterResolver
    {
        public const string BrowserUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        // Hosts that need Hydra's backend (datanodes, vikingfile), debrid services or captchas.
        private static readonly string[] UnsupportedHosts =
        {
            "datanodes.to", "vikingfile.com", "vik1ngfile.site", "1fichier.com", "mega.nz", "mega.co.nz",
            "rapidgator.net", "rg.to", "nitroflare.com", "uploaded.net", "ul.to", "katfile.com",
            "ddownload.com", "turbobit.net", "hitfile.net", "filecrypt.cc", "filecrypt.co", "ouo.io", "ouo.press"
        };

        public static HosterKind Classify(string uri)
        {
            if (!Uri.TryCreate(uri?.Trim(), UriKind.Absolute, out var u)) return HosterKind.None;
            if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) return HosterKind.None;

            var host = u.Host.ToLowerInvariant();
            if (host.StartsWith("www.")) host = host.Substring(4);

            if (host == "pixeldrain.com" || host == "pixeldrain.net") return HosterKind.PixelDrain;
            if (host == "gofile.io") return HosterKind.Gofile;
            if (host == "mediafire.com") return HosterKind.MediaFire;
            if (host == "rootz.so") return HosterKind.Rootz;
            if (host == "filekeeper.net") return HosterKind.FileKeeper;
            if (host == "fuckingfast.co" || host == "fuckingfast.net") return HosterKind.FuckingFast;
            if (UnsupportedHosts.Any(h => host == h || host.EndsWith("." + h))) return HosterKind.Unsupported;

            return HosterKind.Generic;
        }

        public static bool IsDownloadable(string uri)
        {
            var k = Classify(uri);
            return k != HosterKind.None && k != HosterKind.Unsupported;
        }

        /// <summary>Display name used to group links ("PixelDrain", "FuckingFast", "example.com").</summary>
        public static string GetDisplayName(string uri)
        {
            var kind = Classify(uri);
            switch (kind)
            {
                case HosterKind.PixelDrain: return "PixelDrain";
                case HosterKind.Gofile: return "Gofile";
                case HosterKind.MediaFire: return "MediaFire";
                case HosterKind.Rootz: return "Rootz";
                case HosterKind.FileKeeper: return "FileKeeper";
                case HosterKind.FuckingFast: return "FuckingFast";
                default:
                    return Uri.TryCreate(uri, UriKind.Absolute, out var u)
                        ? Regex.Replace(u.Host, "^www\\.", "", RegexOptions.IgnoreCase)
                        : uri;
            }
        }

        public static async Task<List<ResolvedFile>> ResolveAsync(string uri, CancellationToken ct)
        {
            var kind = Classify(uri);
            switch (kind)
            {
                case HosterKind.PixelDrain: return await ResolvePixelDrainAsync(uri, ct).ConfigureAwait(false);
                case HosterKind.Gofile: return await GofileResolver.ResolveAsync(uri, ct).ConfigureAwait(false);
                case HosterKind.MediaFire: return One(await ResolveMediaFireAsync(uri, ct).ConfigureAwait(false));
                case HosterKind.Rootz: return One(await ResolveRootzAsync(uri, ct).ConfigureAwait(false));
                case HosterKind.FileKeeper: return One(await ResolveFileKeeperAsync(uri, ct).ConfigureAwait(false));
                case HosterKind.FuckingFast: return One(await ResolveFuckingFastAsync(uri, ct).ConfigureAwait(false));
                case HosterKind.Generic: return One(new ResolvedFile { Url = uri });
                case HosterKind.Unsupported:
                    throw new HosterException($"{GetDisplayName(uri)} links need a premium/debrid account and are not supported.");
                default:
                    throw new HosterException("Not a downloadable link: " + uri);
            }
        }

        private static List<ResolvedFile> One(ResolvedFile f) => new List<ResolvedFile> { f };

        internal static HttpClient CreateClient(CookieContainer cookies = null, bool followRedirects = true)
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = followRedirects,
                CookieContainer = cookies ?? new CookieContainer(),
                UseCookies = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
            return client;
        }

        private static async Task<string> GetStringAsync(HttpClient client, string url, CancellationToken ct)
        {
            using (var resp = await client.GetAsync(url, ct).ConfigureAwait(false))
            {
                if (resp.StatusCode == HttpStatusCode.NotFound)
                    throw new HosterException("File not found (404): " + url);
                if (!resp.IsSuccessStatusCode)
                    throw new HosterException($"{(int)resp.StatusCode} {resp.ReasonPhrase} from {new Uri(url).Host}");
                return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }

        // ────────────────────────────────────────────────────────────────
        // PixelDrain: /u/{id} (file) and /l/{id} (list)
        // ────────────────────────────────────────────────────────────────

        private static async Task<List<ResolvedFile>> ResolvePixelDrainAsync(string uri, CancellationToken ct)
        {
            var u = new Uri(uri);
            var parts = u.AbsolutePath.Trim('/').Split('/');
            if (parts.Length < 2) throw new HosterException("Unrecognised PixelDrain link: " + uri);

            var type = parts[0];
            var id = parts[1];

            using (var client = CreateClient())
            {
                if (type == "l")
                {
                    var list = JObject.Parse(await GetStringAsync(client, $"https://pixeldrain.com/api/list/{id}", ct).ConfigureAwait(false));
                    var files = list["files"] as JArray;
                    if (files == null || files.Count == 0) throw new HosterException("PixelDrain list is empty");
                    return files.Select(f => new ResolvedFile
                    {
                        Url = $"https://pixeldrain.com/api/file/{(string)f["id"]}?download",
                        FileName = (string)f["name"],
                        Size = (long?)f["size"]
                    }).ToList();
                }

                var info = JObject.Parse(await GetStringAsync(client, $"https://pixeldrain.com/api/file/{id}/info", ct).ConfigureAwait(false));
                var availability = (string)info["availability"];
                if (!string.IsNullOrEmpty(availability))
                    throw new HosterException($"PixelDrain file unavailable: {availability}");
                if (info["can_download"] != null && info["can_download"].Type == JTokenType.Boolean && !(bool)info["can_download"])
                    throw new HosterException("PixelDrain does not allow this file to be downloaded right now");

                return One(new ResolvedFile
                {
                    Url = $"https://pixeldrain.com/api/file/{id}?download",
                    FileName = (string)info["name"],
                    Size = (long?)info["size"]
                });
            }
        }

        // ────────────────────────────────────────────────────────────────
        // MediaFire (page scrape, same regexes as Hydra)
        // ────────────────────────────────────────────────────────────────

        private static readonly Regex MediaFireDirect = new Regex(
            @"(?<=['""])https?:\/\/download\d+\.mediafire\.com\/[^'""]+(?=['""])", RegexOptions.IgnoreCase);

        private static readonly Regex MediaFirePreDownload = new Regex(
            @"(?<=['""])(https?:)?(\/\/)?(www\.)?mediafire\.com\/(file|view|download)\/[^'""?]+\?dkey=[^'""]+(?=['""])",
            RegexOptions.IgnoreCase);

        private static async Task<ResolvedFile> ResolveMediaFireAsync(string uri, CancellationToken ct)
        {
            using (var client = CreateClient())
            {
                var html = await GetStringAsync(client, uri, ct).ConfigureAwait(false);

                var direct = MediaFireDirect.Match(html);
                if (!direct.Success)
                {
                    var pre = MediaFirePreDownload.Match(html);
                    if (pre.Success)
                    {
                        var preUrl = pre.Value.StartsWith("//") ? "https:" + pre.Value
                            : pre.Value.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? pre.Value
                            : "https://" + pre.Value;
                        html = await GetStringAsync(client, WebUtility.HtmlDecode(preUrl), ct).ConfigureAwait(false);
                        direct = MediaFireDirect.Match(html);
                    }
                }

                if (!direct.Success)
                    throw new HosterException("Could not find the MediaFire download link (file removed or page changed)");

                return new ResolvedFile { Url = WebUtility.HtmlDecode(direct.Value) };
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Rootz: /d/{id} → pageToken → download-by-short → proxy-download
        // ────────────────────────────────────────────────────────────────

        private static readonly Regex RootzPageToken = new Regex(@"\\?""pageToken\\?""\s*:\s*\\?""([^""\\]+)");

        private static async Task<ResolvedFile> ResolveRootzAsync(string uri, CancellationToken ct)
        {
            var parts = new Uri(uri).AbsolutePath.Trim('/').Split('/');
            var id = parts.Length >= 2 && parts[0] == "d" ? parts[1] : parts.LastOrDefault();
            if (string.IsNullOrEmpty(id)) throw new HosterException("Unrecognised Rootz link: " + uri);

            var pageUrl = $"https://www.rootz.so/d/{id}";
            using (var client = CreateClient())
            {
                var html = await GetStringAsync(client, pageUrl, ct).ConfigureAwait(false);
                var token = RootzPageToken.Match(html);
                if (!token.Success) throw new HosterException("Rootz page token not found");

                var req = new HttpRequestMessage(HttpMethod.Get, $"https://www.rootz.so/api/files/download-by-short?shortId={Uri.EscapeDataString(id)}");
                req.Headers.Add("X-Page-Token", token.Groups[1].Value);
                req.Headers.Referrer = new Uri(pageUrl);
                req.Headers.Accept.ParseAdd("application/json");

                using (var resp = await client.SendAsync(req, ct).ConfigureAwait(false))
                {
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) throw new HosterException($"Rootz: {(int)resp.StatusCode} {resp.ReasonPhrase}");

                    var json = JObject.Parse(body);
                    var data = json["data"] ?? json;
                    if (data["passwordProtected"]?.Type == JTokenType.Boolean && (bool)data["passwordProtected"])
                        throw new HosterException("Rootz file is password protected");
                    if (data["downloadAllowed"]?.Type == JTokenType.Boolean && !(bool)data["downloadAllowed"])
                        throw new HosterException("Rootz does not allow this file to be downloaded");

                    var fileId = (string)data["fileId"];
                    if (string.IsNullOrEmpty(fileId)) throw new HosterException("Rootz did not return a file id");

                    return new ResolvedFile
                    {
                        Url = $"https://www.rootz.so/api/files/proxy-download/{fileId}",
                        FileName = (string)data["fileName"] ?? (string)data["name"],
                        Size = (long?)(data["size"] ?? data["fileSize"])
                    };
                }
            }
        }

        // ────────────────────────────────────────────────────────────────
        // FileKeeper (XFileSharing "download2" form)
        // ────────────────────────────────────────────────────────────────

        private static string DataAttr(string html, string name)
        {
            var m = Regex.Match(html, $"data-{name}=\"([^\"]*)\"", RegexOptions.IgnoreCase);
            return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value) : null;
        }

        private static async Task<ResolvedFile> ResolveFileKeeperAsync(string uri, CancellationToken ct)
        {
            var cookies = new CookieContainer();
            using (var client = CreateClient(cookies, followRedirects: false))
            {
                var html = await GetStringAsync(client, uri, ct).ConfigureAwait(false);

                if (DataAttr(html, "has-captcha") == "1" || DataAttr(html, "has-captcha") == "true")
                    throw new HosterException("FileKeeper requires a captcha for this file");
                if (DataAttr(html, "has-password") == "1" || DataAttr(html, "has-password") == "true")
                    throw new HosterException("FileKeeper file is password protected");

                var code = DataAttr(html, "code");
                if (string.IsNullOrEmpty(code))
                    code = new Uri(uri).AbsolutePath.Trim('/').Split('/').FirstOrDefault();

                if (int.TryParse(DataAttr(html, "countdown"), out var countdown) && countdown > 0)
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(countdown, 30) + 1), ct).ConfigureAwait(false);

                var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    { "op", "download2" },
                    { "id", code },
                    { "rand", DataAttr(html, "rand") ?? "" },
                    { "referer", DataAttr(html, "referer") ?? "" },
                    { "method_free", "Free download" },
                    { "down_direct", "1" }
                });

                var current = new Uri(uri);
                var req = new HttpRequestMessage(HttpMethod.Post, current) { Content = form };
                req.Headers.Referrer = current;

                for (int hop = 0; hop < 6; hop++)
                {
                    using (var resp = await client.SendAsync(req, ct).ConfigureAwait(false))
                    {
                        var location = resp.Headers.Location;
                        if (location == null)
                        {
                            var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                            var link = Regex.Match(body, @"href=""(https?://[^""]+)""[^>]*>\s*(?:<[^>]+>\s*)*Download", RegexOptions.IgnoreCase);
                            if (link.Success) return new ResolvedFile { Url = WebUtility.HtmlDecode(link.Groups[1].Value) };
                            throw new HosterException("FileKeeper did not return a download link");
                        }

                        var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                        if (!next.Host.EndsWith("filekeeper.net", StringComparison.OrdinalIgnoreCase))
                            return new ResolvedFile { Url = next.AbsoluteUri };

                        current = next;
                        req = new HttpRequestMessage(HttpMethod.Get, current);
                    }
                }

                throw new HosterException("FileKeeper redirected too many times");
            }
        }

        // ────────────────────────────────────────────────────────────────
        // FuckingFast (Hydra's legacy page-scrape path)
        // ────────────────────────────────────────────────────────────────

        private static readonly Regex FuckingFastLink = new Regex(
            @"window\.open\(""(https:\/\/fuckingfast\.(?:co|net)\/dl\/[^""]*)""\)", RegexOptions.IgnoreCase);

        private static async Task<ResolvedFile> ResolveFuckingFastAsync(string uri, CancellationToken ct)
        {
            using (var client = CreateClient())
            {
                string html;
                try
                {
                    html = await GetStringAsync(client, uri, ct).ConfigureAwait(false);
                }
                catch (HosterException ex) when (ex.Message.StartsWith("403") || ex.Message.StartsWith("503"))
                {
                    throw new HosterException("FuckingFast is behind a Cloudflare check right now; try again later or use the torrent");
                }

                if (html.IndexOf("rate limit", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new HosterException("FuckingFast rate limit reached, try again later");

                var m = FuckingFastLink.Match(html);
                if (!m.Success) throw new HosterException("FuckingFast download link not found (file removed or page changed)");

                var name = new Uri(uri).Fragment.TrimStart('#');
                return new ResolvedFile
                {
                    Url = m.Groups[1].Value,
                    FileName = string.IsNullOrWhiteSpace(name) ? null : Uri.UnescapeDataString(name)
                };
            }
        }
    }
}
