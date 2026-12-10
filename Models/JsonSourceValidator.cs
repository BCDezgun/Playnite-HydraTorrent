using HydraTorrent.Services.Downloads.Hosters;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HydraTorrent.Models
{
    public class JsonSourceValidationResult
    {
        public bool IsValid { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
        public int ValidItemsCount { get; set; }
        public int InvalidItemsCount { get; set; }
    }

    public static class JsonSourceValidator
    {
        public static JsonSourceValidationResult Validate(FitGirlRoot root)
        {
            var result = new JsonSourceValidationResult();

            if (root == null)
            {
                result.Errors.Add(Msg("SourceErrNotJson", "The file is not a valid source (empty or not JSON)"));
                return result;
            }

            if (root.Downloads == null)
            {
                result.Errors.Add(Msg("SourceErrNoDownloads", "The 'downloads' field is missing; this is not a Hydra source"));
                return result;
            }

            if (root.Downloads.Count == 0)
            {
                result.Errors.Add(Msg("SourceErrEmpty", "The source has no downloads"));
                return result;
            }

            foreach (var item in root.Downloads)
            {
                if (ValidateItem(item, result.Errors))
                    result.ValidItemsCount++;
                else
                    result.InvalidItemsCount++;
            }

            result.IsValid = result.ValidItemsCount > 0;
            return result;
        }

        /// <summary>A link the plugin can download: a magnet, or an http(s) link on a supported host.</summary>
        public static bool IsUsableUri(string uri) =>
            !string.IsNullOrWhiteSpace(uri) &&
            (uri.TrimStart().StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) || HosterResolver.IsDownloadable(uri));

        /// <summary>Localized message, with an English fallback when no Playnite resources are loaded (tests, tools).</summary>
        private static string Msg(string key, string fallback)
        {
            try
            {
                var s = Playnite.SDK.ResourceProvider.GetString("LOC_HydraTorrent_" + key);
                return string.IsNullOrEmpty(s) || s.StartsWith("<!") ? fallback : s;
            }
            catch { return fallback; }
        }

        private static bool ValidateItem(HydraRepack item, List<string> errors)
        {
            var itemErrors = new List<string>();

            if (string.IsNullOrWhiteSpace(item.Title))
                itemErrors.Add(Msg("SourceErrNoTitle", "missing 'title'"));

            if (item.Uris == null || !item.Uris.Any())
                itemErrors.Add(Msg("SourceErrNoUris", "missing 'uris'"));
            else if (!item.Uris.Any(IsUsableUri))
                itemErrors.Add(Msg("SourceErrNoUsableLinks", "no supported links (magnet or direct) in 'uris'"));

            if (itemErrors.Count > 0)
            {
                errors.Add($"[{item.Title ?? "???"}]: {string.Join(", ", itemErrors)}");
                return false;
            }

            return true;
        }
    }
}
