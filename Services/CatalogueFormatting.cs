using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace HydraTorrent.Services
{
    /// <summary>How a game's user reviews lean, for the coloured review marker in the catalogue.</summary>
    public enum ReviewTone
    {
        None,
        Positive,
        Mixed,
        Negative
    }

    /// <summary>Text helpers for the catalogue (pure, so they are unit-tested).</summary>
    public static class CatalogueFormatting
    {
        private static readonly Regex PercentRx = new Regex(@"(\d{1,3})\s*%", RegexOptions.Compiled);
        private static readonly Regex TagRx = new Regex(@"<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex SpaceRx = new Regex(@"[ \t\f\v]+", RegexOptions.Compiled);

        /// <summary>"Very Positive · 91%" → Positive. Unknown or empty → None.</summary>
        public static ReviewTone ToneOf(string reviewSummary)
        {
            var label = ReviewLabel(reviewSummary).ToLowerInvariant();
            if (label.Length == 0) return ReviewTone.None;
            if (label.Contains("mixed")) return ReviewTone.Mixed;
            if (label.Contains("negative")) return ReviewTone.Negative;
            if (label.Contains("positive")) return ReviewTone.Positive;

            // No wording (some sources give only a score): judge by the percentage.
            var pct = ReviewPercent(reviewSummary);
            if (!pct.HasValue) return ReviewTone.None;
            return pct >= 70 ? ReviewTone.Positive : pct >= 40 ? ReviewTone.Mixed : ReviewTone.Negative;
        }

        /// <summary>The wording part: "Very Positive · 91%" → "Very Positive".</summary>
        public static string ReviewLabel(string reviewSummary)
        {
            if (string.IsNullOrWhiteSpace(reviewSummary)) return "";
            var label = reviewSummary.Split('·')[0].Trim();
            return PercentRx.IsMatch(label) && label.Length <= 5 ? "" : label;
        }

        public static int? ReviewPercent(string reviewSummary)
        {
            if (string.IsNullOrEmpty(reviewSummary)) return null;
            var m = PercentRx.Match(reviewSummary);
            return m.Success && int.TryParse(m.Groups[1].Value, out var v) && v <= 100 ? v : (int?)null;
        }

        /// <summary>"1995 – 2005", "From 2010", "Up to 1999".</summary>
        public static string YearRangeLabel(int? from, int? to)
        {
            if (from.HasValue && to.HasValue) return from == to ? from.ToString() : $"{from} – {to}";
            if (from.HasValue) return $"{from}+";
            if (to.HasValue) return $"≤ {to}";
            return "";
        }

        /// <summary>Store HTML (short descriptions) to plain text.</summary>
        public static string StripHtml(string html)
        {
            if (string.IsNullOrEmpty(html)) return "";
            var text = Regex.Replace(html, @"<\s*br\s*/?\s*>", "\n", RegexOptions.IgnoreCase);
            text = TagRx.Replace(text, "");
            text = WebUtility.HtmlDecode(text);
            text = SpaceRx.Replace(text, " ");
            var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);
            return string.Join("\n", lines);
        }

        /// <summary>1234 → "1.2K", 2_500_000 → "2.5M".</summary>
        public static string CompactCount(long n)
        {
            if (n < 1000) return n.ToString(CultureInfo.InvariantCulture);
            if (n < 1_000_000) return (n / 1000.0).ToString(n < 10_000 ? "0.#" : "0", CultureInfo.InvariantCulture) + "K";
            return (n / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M";
        }

        /// <summary>The search terms of a query, lower-cased, for matching names locally.</summary>
        public static bool NameMatches(string name, string term)
        {
            if (string.IsNullOrWhiteSpace(term)) return true;
            if (string.IsNullOrEmpty(name)) return false;
            return term.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .All(w => name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
        }
    }
}
