using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace HydraTorrent.Models
{
    /// <summary>
    /// Version information parsed from a release title, e.g.
    /// "Elden Ring (v1.12.3 + DLC)", "Satisfactory (Build 365306)", "Baldur's Gate 3 (v4.1.1.6072089 Hotfix 34)".
    /// Comparable, so search results can be ordered "latest version first".
    /// </summary>
    public sealed class ReleaseVersion : IComparable<ReleaseVersion>
    {
        private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        // v1.2.3, v 1.0.5a, v.2.12, v20240101 — not part of a longer word ("dev1", "rev2" are excluded).
        private static readonly Regex VPrefixed = new Regex(
            @"(?<![\p{L}\d])v\.?\s?(\d+(?:[._]\d+)*)([a-z])?(?![\p{L}\d])", Opts);

        private static readonly Regex VersionWord = new Regex(
            @"\bversion\s+(\d+(?:\.\d+)*)([a-z])?(?![\p{L}\d])", Opts);

        private static readonly Regex BuildNumber = new Regex(
            @"\bbuild\s*[#.:]?\s*(\d+(?:\.\d+)*)", Opts);

        private static readonly Regex UpdateNumber = new Regex(
            @"\b(?:update|hotfix|patch)\s*#?\s*(\d+(?:\.\d+)*)", Opts);

        // 1.0.3095.0 — three or more numeric parts without a "v".
        private static readonly Regex BareVersion = new Regex(
            @"(?<![\p{L}\d.])(\d+\.\d+\.\d+(?:\.\d+)*)(?![\d.])", Opts);

        public IReadOnlyList<long> Main { get; }
        public IReadOnlyList<long> Build { get; }
        public IReadOnlyList<long> Update { get; }
        public string Display { get; }

        public bool HasValue => Main.Count > 0 || Build.Count > 0 || Update.Count > 0;

        public static readonly ReleaseVersion None = new ReleaseVersion(new long[0], new long[0], new long[0], "");

        private ReleaseVersion(IReadOnlyList<long> main, IReadOnlyList<long> build, IReadOnlyList<long> update, string display)
        {
            Main = main;
            Build = build;
            Update = update;
            Display = display;
        }

        public static ReleaseVersion Parse(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return None;

            var display = new List<string>();
            var main = new List<long>();

            var v = VPrefixed.Match(title);
            if (!v.Success) v = VersionWord.Match(title);
            if (v.Success)
            {
                main.AddRange(Numbers(v.Groups[1].Value));
                var suffix = v.Groups[2].Value;
                if (suffix.Length == 1) main.Add(char.ToLowerInvariant(suffix[0]) - 'a' + 1);
                display.Add("v" + v.Groups[1].Value.Replace('_', '.') + suffix);
            }
            else
            {
                var bare = BareVersion.Match(title);
                if (bare.Success)
                {
                    main.AddRange(Numbers(bare.Groups[1].Value));
                    display.Add("v" + bare.Groups[1].Value);
                }
            }

            var build = new List<long>();
            var b = BuildNumber.Match(title);
            if (b.Success)
            {
                build.AddRange(Numbers(b.Groups[1].Value));
                display.Add("Build " + b.Groups[1].Value);
            }

            var update = new List<long>();
            var u = UpdateNumber.Match(title);
            if (u.Success)
            {
                update.AddRange(Numbers(u.Groups[1].Value));
                display.Add(CultureInfo.InvariantCulture.TextInfo.ToTitleCase(u.Value.Trim().ToLowerInvariant()));
            }

            if (main.Count == 0 && build.Count == 0 && update.Count == 0) return None;
            return new ReleaseVersion(main, build, update, string.Join(" · ", display));
        }

        private static IEnumerable<long> Numbers(string s)
        {
            foreach (var part in s.Split('.', '_'))
            {
                if (part.Length == 0) continue;
                // Very long digit runs (dates, hashes) still compare sensibly when clamped.
                yield return long.TryParse(part.Length > 18 ? part.Substring(0, 18) : part, out var n) ? n : 0;
            }
        }

        public int CompareTo(ReleaseVersion other)
        {
            if (other == null) return 1;
            if (HasValue != other.HasValue) return HasValue ? 1 : -1;

            int c = CompareLists(Main, other.Main);
            if (c != 0) return c;
            c = CompareLists(Build, other.Build);
            if (c != 0) return c;
            return CompareLists(Update, other.Update);
        }

        private static int CompareLists(IReadOnlyList<long> a, IReadOnlyList<long> b)
        {
            int n = Math.Max(a.Count, b.Count);
            for (int i = 0; i < n; i++)
            {
                // "1.2" == "1.2.0", but a missing list sorts below a present one.
                long x = i < a.Count ? a[i] : (a.Count == 0 ? -1 : 0);
                long y = i < b.Count ? b[i] : (b.Count == 0 ? -1 : 0);
                if (x != y) return x.CompareTo(y);
            }
            return 0;
        }

        public override string ToString() => Display;

        // ────────────────────────────────────────────────────────────────
        // Base title (for "latest version only" grouping)
        // ────────────────────────────────────────────────────────────────

        private static readonly Regex Brackets = new Regex(@"\[[^\]]*\]|\([^)]*\)|\{[^}]*\}", Opts);
        private static readonly Regex AfterPlus = new Regex(@"\s\+\s.*$", Opts);
        private static readonly Regex SceneGroupSuffix = new Regex(@"-[A-Z0-9]{2,}$", RegexOptions.CultureInvariant);
        private static readonly Regex ReleaseWords = new Regex(
            @"\b(repack|fitgirl|dodi|xatab|elamigos|kaos|kapitalsin|cpym|darkumbra|skidrow|codex|plaza|hoodlum|razor1911|flt|rune|tenoke|empress|gog|portable|multi\d*|dlcs?|bonus content|all dlc|crack(ed)?|incl\w*|by \w+)\b",
            Opts);
        // Hydra's removeSpecialEditionFromName
        private static readonly Regex SpecialEdition = new Regex(
            @"(The |Digital )?(GOTY|Deluxe|Standard|Ultimate|Definitive|Enhanced|Collector's|Premium|Digital|Limited|Game of the Year|Reloaded|[0-9]{4}) Edition",
            Opts);

        /// <summary>
        /// Normalised game title without version, edition, brackets or release-group tags.
        /// Based on Hydra Launcher's formatName pipeline.
        /// </summary>
        public static string GetBaseTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return string.Empty;

            var s = SceneGroupSuffix.Replace(title.Trim(), "");
            s = Brackets.Replace(s, " ");
            s = AfterPlus.Replace(s, " ");
            s = VPrefixed.Replace(s, " ");
            s = VersionWord.Replace(s, " ");
            s = BuildNumber.Replace(s, " ");
            s = UpdateNumber.Replace(s, " ");
            s = BareVersion.Replace(s, " ");
            s = SpecialEdition.Replace(s, " ");
            s = ReleaseWords.Replace(s, " ");
            s = RemoveDiacritics(s).ToLowerInvariant().Replace('_', ' ').Replace('.', ' ');

            var sb = new StringBuilder(s.Length);
            foreach (var ch in s)
                sb.Append(char.IsLetterOrDigit(ch) || ch == ' ' ? ch : ' ');

            return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        }

        private static string RemoveDiacritics(string s)
        {
            var normalized = s.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(normalized.Length);
            foreach (var c in normalized)
                if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                    sb.Append(c);
            return sb.ToString().Normalize(NormalizationForm.FormC);
        }
    }
}
