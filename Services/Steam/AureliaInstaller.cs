using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace HydraTorrent.Services.Steam
{
    /// <summary>
    /// Fetches the unmodified Aurelia release binary the plugin is tested with. The version and the
    /// SHA-256 of each Windows build are pinned here; a download whose hash differs is thrown away, so a
    /// replaced or corrupted release asset is never run.
    /// </summary>
    public static class AureliaInstaller
    {
        public const string PinnedVersion = "0.5.8";
        public const string X64Asset = "aurelia_windows_x86_64.exe";
        public const string Arm64Asset = "aurelia_windows_arm64.exe";
        public const string X64Sha256 = "225334fb396029bad52bec5eeaaf562e90ad382c16823028ac4aa2376aacc9eb";
        public const string Arm64Sha256 = "c62edaf122ee59c95e4e52c4f16592e28ee21aa37fc16834d987ea9a47ee9a72";
        public const string ProjectUrl = "https://github.com/Drackrath/Aurelia";

        public static string AssetName =>
            RuntimeInformation.OSArchitecture == Architecture.Arm64 ? Arm64Asset : X64Asset;

        public static string ExpectedSha256 =>
            RuntimeInformation.OSArchitecture == Architecture.Arm64 ? Arm64Sha256 : X64Sha256;

        public static string DownloadUrl =>
            $"{ProjectUrl}/releases/download/v{PinnedVersion}/{AssetName}";

        /// <summary>Where the plugin keeps its own copy.</summary>
        public static string ManagedPath(string pluginDataDir) =>
            Path.Combine(pluginDataDir, "Aurelia", "aurelia.exe");

        public static string ComputeSha256(string file)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(file))
            {
                var hash = sha.ComputeHash(fs);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        public static bool HashMatches(string file, string expectedSha256) =>
            File.Exists(file) && string.Equals(ComputeSha256(file), expectedSha256, StringComparison.OrdinalIgnoreCase);

        /// <summary>True if the managed copy is the pinned build.</summary>
        public static bool IsManagedCopyCurrent(string pluginDataDir) =>
            HashMatches(ManagedPath(pluginDataDir), ExpectedSha256);

        /// <summary>
        /// Downloads the pinned build to <see cref="ManagedPath"/> and checks its hash.
        /// <paramref name="progress"/> gets 0..1.
        /// </summary>
        public static async Task<string> DownloadAsync(string pluginDataDir, IProgress<double> progress = null, CancellationToken ct = default)
        {
            var target = ManagedPath(pluginDataDir);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            var part = target + ".part";

            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("HydraTorrent-Playnite-Plugin");
                using (var resp = await http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    long? total = resp.Content.Headers.ContentLength;
                    using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        var buffer = new byte[81920];
                        long done = 0;
                        int read;
                        while ((read = await src.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                        {
                            await dst.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                            done += read;
                            if (total > 0) progress?.Report((double)done / total.Value);
                        }
                    }
                }
            }

            var actual = ComputeSha256(part);
            if (!string.Equals(actual, ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(part);
                throw new InvalidDataException(
                    $"The downloaded Aurelia build does not match the pinned SHA-256 (expected {ExpectedSha256}, got {actual}). It was deleted.");
            }

            TryDelete(target);
            File.Move(part, target);
            progress?.Report(1);
            return target;
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
