using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HydraTorrent.Services.Steam
{
    /// <summary>One <c>{"event":"progress",…}</c> line of an install, update or verify (Aurelia writes them to stderr).</summary>
    public class AureliaProgress
    {
        /// <summary>queued, downloading, verifying or moving.</summary>
        public string State { get; set; }
        public long BytesDownloaded { get; set; }
        public long ReusedBytes { get; set; }
        public long TotalBytes { get; set; }
        /// <summary>0..1, computed from the byte counts when Aurelia gives them.</summary>
        public double Fraction { get; set; }
        public long SpeedBytesPerSecond { get; set; }
        public long? EtaSeconds { get; set; }
        public string File { get; set; }
    }

    /// <summary>One game from <c>aurelia list --json</c>.</summary>
    public class AureliaLibraryEntry
    {
        public int AppId { get; set; }
        public string Name { get; set; }
        public bool IsInstalled { get; set; }
        public string InstallPath { get; set; }
        /// <summary>False for Family-Shared games; null when Aurelia doesn't say.</summary>
        public bool? IsOwned { get; set; }
        public bool IsFamilyShared { get; set; }
        public long? SizeOnDisk { get; set; }
        public bool UpdateAvailable { get; set; }
        public string Type { get; set; }
        public string HeaderUrl { get; set; }
    }

    /// <summary><c>aurelia login --health --json</c>.</summary>
    public class AureliaHealth
    {
        public bool LoggedIn { get; set; }
        public string Account { get; set; }
        public string SteamId { get; set; }
        public bool Daemon { get; set; }
    }

    /// <summary>An install still in Aurelia's backlog (<c>aurelia install list --json</c>).</summary>
    public class AureliaBacklogEntry
    {
        public int AppId { get; set; }
        public string Name { get; set; }
        /// <summary>running, paused, aborted, interrupted…</summary>
        public string State { get; set; }
        public double Fraction { get; set; }
        public bool IsDownloading { get; set; }
    }

    /// <summary>The <c>{"error":…,"type":…}</c> object Aurelia prints on failure with --json.</summary>
    public class AureliaError
    {
        public string Type { get; set; }
        public string Message { get; set; }
        public string Hint { get; set; }
        public int? RetryAfterSeconds { get; set; }

        public override string ToString() =>
            string.IsNullOrEmpty(Hint) ? Message : $"{Message} ({Hint})";
    }

    /// <summary>
    /// Parsing for Aurelia's --json output (schema 1). Pure functions, so they are unit-tested without
    /// running Aurelia. Unknown fields are ignored and missing ones get defaults, so newer Aurelia
    /// versions that add fields keep working.
    /// </summary>
    public static class AureliaJson
    {
        /// <summary>Exit codes Aurelia documents (see <c>aurelia --json capabilities</c>).</summary>
        public const int ExitRateLimited = 75;
        public const int ExitAuthRequired = 77;
        public const int ExitLoginDenied = 80;
        public const int ExitLoginExpired = 81;
        public const int ExitTimeout = 82;
        public const int ExitCancelled = 83;
        public const int ExitInputClosed = 84;
        public const int ExitDiskFull = 85;
        public const int ExitOffline = 86;
        public const int ExitSteamRunning = 89;

        /// <summary>A single JSON object line, or null for anything else (plain log text, arrays, blanks).</summary>
        public static JObject TryParseObject(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;
            var t = line.Trim();
            if (!t.StartsWith("{") || !t.EndsWith("}")) return null;
            try { return JObject.Parse(t); }
            catch (JsonException) { return null; }
        }

        /// <summary>Parses a whole stdout (pretty-printed or not) into a token, or null.</summary>
        public static JToken TryParseDocument(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            try { return JToken.Parse(text.Trim()); }
            catch (JsonException)
            {
                // Some commands print a result line after progress lines: take the last JSON line.
                foreach (var line in text.Split('\n').Reverse())
                {
                    var o = TryParseObject(line);
                    if (o != null) return o;
                }
                return null;
            }
        }

        public static string EventName(JObject o) => (string)o?["event"];

        public static AureliaProgress ParseProgress(JObject o)
        {
            if (o == null || EventName(o) != "progress") return null;
            long downloaded = Long(o["bytes_downloaded"]);
            long total = Long(o["total_bytes"]);
            double fraction;
            if (total > 0) fraction = (double)downloaded / total;
            else fraction = Double(o["percent"]) / 100.0;
            return new AureliaProgress
            {
                State = (string)o["state"] ?? "downloading",
                BytesDownloaded = downloaded,
                ReusedBytes = Long(o["reused_bytes"]),
                TotalBytes = total,
                Fraction = Math.Max(0, Math.Min(1, fraction)),
                SpeedBytesPerSecond = Long(o["speed_bps"]),
                EtaSeconds = o["eta_seconds"]?.Type == JTokenType.Integer ? (long?)o["eta_seconds"] : null,
                File = (string)o["file"]
            };
        }

        /// <summary>The error object, or null if this isn't one.</summary>
        public static AureliaError ParseError(JObject o)
        {
            if (o == null) return null;
            // Plain error line, or a {"event":"result","ok":false,…} terminal line.
            bool isError = o["error"] != null && o["error"].Type != JTokenType.Null;
            bool failedResult = EventName(o) == "result" && o["ok"]?.Type == JTokenType.Boolean && !(bool)o["ok"];
            if (!isError && !failedResult) return null;
            return new AureliaError
            {
                Type = (string)o["type"] ?? "unknown",
                Message = (string)o["error"] ?? (string)o["message"] ?? (string)o["type"] ?? "unknown error",
                Hint = (string)o["hint"],
                RetryAfterSeconds = o["retry_after_seconds"]?.Type == JTokenType.Integer ? (int?)o["retry_after_seconds"] : null
            };
        }

        public static AureliaHealth ParseHealth(JToken t)
        {
            var o = t as JObject;
            if (o == null) return new AureliaHealth();
            return new AureliaHealth
            {
                LoggedIn = o["logged_in"]?.Type == JTokenType.Boolean && (bool)o["logged_in"],
                Account = NullIfEmpty((string)o["account"]),
                SteamId = NullIfEmpty(o["steam_id"]?.Type == JTokenType.Null ? null : o["steam_id"]?.ToString()),
                Daemon = o["daemon"]?.Type == JTokenType.Boolean && (bool)o["daemon"]
            };
        }

        public static List<AureliaLibraryEntry> ParseLibrary(JToken t)
        {
            // `list --json` prints a bare array; tolerate a wrapping {"games":[…]} too.
            var arr = t as JArray ?? (t as JObject)?["games"] as JArray;
            var list = new List<AureliaLibraryEntry>();
            if (arr == null) return list;

            foreach (var g in arr.OfType<JObject>())
            {
                int appId = Int(g["app_id"] ?? g["appid"] ?? g["id"]);
                if (appId <= 0) continue;
                list.Add(new AureliaLibraryEntry
                {
                    AppId = appId,
                    Name = (string)g["name"] ?? appId.ToString(),
                    IsInstalled = g["is_installed"]?.Type == JTokenType.Boolean && (bool)g["is_installed"],
                    InstallPath = NullIfEmpty((string)g["install_path"]),
                    IsOwned = g["is_owned"]?.Type == JTokenType.Boolean ? (bool?)g["is_owned"] : null,
                    IsFamilyShared = g["is_family_shared"]?.Type == JTokenType.Boolean && (bool)g["is_family_shared"],
                    SizeOnDisk = g["size_on_disk"]?.Type == JTokenType.Integer ? (long?)g["size_on_disk"] : null,
                    UpdateAvailable = g["update_available"]?.Type == JTokenType.Boolean && (bool)g["update_available"],
                    Type = (string)g["type"],
                    HeaderUrl = (string)g["assets"]?["header"]
                });
            }
            return list;
        }

        public static List<AureliaBacklogEntry> ParseBacklog(JToken t)
        {
            var arr = t as JArray ?? (t as JObject)?["installs"] as JArray;
            var list = new List<AureliaBacklogEntry>();
            if (arr == null) return list;
            foreach (var g in arr.OfType<JObject>())
            {
                int appId = Int(g["app_id"]);
                if (appId <= 0) continue;
                long done = Long(g["downloaded_bytes"]);
                long total = Long(g["total_bytes"]);
                list.Add(new AureliaBacklogEntry
                {
                    AppId = appId,
                    Name = (string)g["name"],
                    State = (string)g["state"],
                    Fraction = total > 0 ? Math.Min(1, (double)done / total) : Double(g["percent"]) / 100.0,
                    IsDownloading = g["is_downloading"]?.Type == JTokenType.Boolean && (bool)g["is_downloading"]
                });
            }
            return list;
        }

        /// <summary>install_path from <c>aurelia available &lt;id&gt; --json</c>, if the game is installed.</summary>
        public static string ParseAvailablePath(JToken t)
        {
            var o = t as JObject;
            if (o == null) return null;
            bool available = o["available"]?.Type == JTokenType.Boolean && (bool)o["available"];
            return available ? NullIfEmpty((string)o["install_path"]) : null;
        }

        /// <summary>The error type for an exit code, when Aurelia printed nothing parseable.</summary>
        public static string ErrorTypeForExitCode(int code)
        {
            switch (code)
            {
                case 0: return null;
                case 2: return "invalid_input";
                case ExitRateLimited: return "rate_limited";
                case ExitAuthRequired: return "auth_required";
                case ExitLoginDenied: return "login_denied";
                case ExitLoginExpired: return "login_expired";
                case ExitTimeout: return "timeout";
                case ExitCancelled: return "cancelled";
                case ExitInputClosed: return "input_closed";
                case ExitDiskFull: return "disk_full";
                case ExitOffline: return "offline";
                case 87: return "steam_config_mismatch";
                case 88: return "build_not_installed";
                case ExitSteamRunning: return "steam_running";
                case 90: return "already_installed";
                default: return "unknown";
            }
        }

        private static long Long(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null) return 0;
            if (t.Type == JTokenType.Integer) return (long)t;
            if (t.Type == JTokenType.Float) return (long)(double)t;
            return long.TryParse((string)t, out var v) ? v : 0;
        }

        private static int Int(JToken t) => (int)Math.Min(int.MaxValue, Math.Max(0, Long(t)));

        private static double Double(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null) return 0;
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) return (double)t;
            return double.TryParse((string)t, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
        }

        private static string NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;
    }
}
