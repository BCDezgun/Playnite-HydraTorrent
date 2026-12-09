using HydraTorrent.Services.Downloads.Hosters;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace HydraTorrent.Models
{
    public enum DownloadMethod
    {
        Torrent,
        Direct
    }

    /// <summary>
    /// One way to download a release: a magnet link, or every link of one hoster
    /// (multi-part releases list each part as a separate URI).
    /// </summary>
    public class DownloadOption
    {
        public DownloadMethod Method { get; set; }
        public string Hoster { get; set; }
        public List<string> Uris { get; set; } = new List<string>();

        public string Label =>
            Method == DownloadMethod.Torrent
                ? "Torrent" + (string.IsNullOrEmpty(Hoster) ? "" : $" ({Hoster})")
                : $"{Hoster} — {Uris.Count} {(Uris.Count == 1 ? "file" : "files")}";

        public static List<DownloadOption> FromUris(IEnumerable<string> uris)
        {
            var result = new List<DownloadOption>();
            if (uris == null) return result;

            var list = uris.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).Distinct().ToList();
            var magnets = list.Where(u => u.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)).ToList();

            foreach (var m in magnets)
            {
                result.Add(new DownloadOption
                {
                    Method = DownloadMethod.Torrent,
                    Hoster = magnets.Count > 1 ? MagnetName(m) : null,
                    Uris = new List<string> { m }
                });
            }

            foreach (var group in list.Where(HosterResolver.IsDownloadable)
                         .GroupBy(HosterResolver.GetDisplayName, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(new DownloadOption
                {
                    Method = DownloadMethod.Direct,
                    Hoster = group.Key,
                    Uris = group.ToList()
                });
            }

            return result;
        }

        private static string MagnetName(string magnet)
        {
            var m = Regex.Match(magnet, @"[?&]dn=([^&]+)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var name = WebUtility.UrlDecode(m.Groups[1].Value);
                return name.Length > 60 ? name.Substring(0, 57) + "…" : name;
            }
            var hash = Regex.Match(magnet, @"btih:([a-z0-9]+)", RegexOptions.IgnoreCase);
            return hash.Success ? hash.Groups[1].Value.Substring(0, Math.Min(8, hash.Groups[1].Value.Length)) : null;
        }

        /// <summary>"Torrent", "Direct" or "Torrent + Direct" for the results list.</summary>
        public static string DescribeLinkTypes(IEnumerable<string> uris)
        {
            var options = FromUris(uris);
            bool torrent = options.Any(o => o.Method == DownloadMethod.Torrent);
            bool direct = options.Any(o => o.Method == DownloadMethod.Direct);
            if (torrent && direct) return "Torrent + Direct";
            if (torrent) return "Torrent";
            if (direct) return "Direct";
            return "—";
        }
    }
}
