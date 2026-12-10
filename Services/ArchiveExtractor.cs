using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace HydraTorrent.Services
{
    /// <summary>
    /// Extracts downloaded archives (direct downloads usually arrive as .zip/.rar/.7z, often split).
    /// .zip is handled natively; .rar/.7z/split archives use 7-Zip or WinRAR when installed.
    /// </summary>
    public static class ArchiveExtractor
    {
        private static readonly ILogger Logger = LogManager.GetLogger();

        private static readonly Regex RarPart = new Regex(@"\.part(\d+)\.rar$", RegexOptions.IgnoreCase);
        private static readonly Regex NumberedVolume = new Regex(@"\.(\d{3})$", RegexOptions.IgnoreCase);

        public class Result
        {
            public int Extracted { get; set; }
            public List<string> Failed { get; } = new List<string>();
            public List<string> Archives { get; } = new List<string>();
            public bool ToolMissing { get; set; }
        }

        /// <summary>First volume of every archive directly inside <paramref name="folder"/>.</summary>
        public static List<string> FindArchives(string folder)
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return new List<string>();

            var firsts = new List<string>();
            foreach (var file in Directory.GetFiles(folder))
            {
                var name = Path.GetFileName(file);
                var lower = name.ToLowerInvariant();

                var part = RarPart.Match(lower);
                if (part.Success)
                {
                    if (int.Parse(part.Groups[1].Value) == 1) firsts.Add(file);
                    continue;
                }

                var vol = NumberedVolume.Match(lower);
                if (vol.Success)
                {
                    // archive.zip.001 / archive.7z.001 / archive.001
                    if (vol.Groups[1].Value == "001") firsts.Add(file);
                    continue;
                }

                if (lower.EndsWith(".zip") || lower.EndsWith(".rar") || lower.EndsWith(".7z"))
                    firsts.Add(file);
            }
            return firsts;
        }

        /// <summary>
        /// True when the folder looks like "just archives" (no executables at the top level),
        /// i.e. it needs extracting before the game can be detected.
        /// </summary>
        public static bool NeedsExtraction(string folder)
        {
            if (!Directory.Exists(folder)) return false;
            if (Directory.GetFiles(folder, "*.exe", SearchOption.TopDirectoryOnly).Any()) return false;
            return FindArchives(folder).Any();
        }

        public static async Task<Result> ExtractAllAsync(string folder, bool deleteArchives)
        {
            var result = new Result();
            var archives = FindArchives(folder);
            result.Archives.AddRange(archives);

            foreach (var archive in archives)
            {
                try
                {
                    bool ok = await Task.Run(() => ExtractOne(archive, folder, result)).ConfigureAwait(false);
                    if (ok)
                    {
                        result.Extracted++;
                        if (deleteArchives) DeleteVolumes(archive);
                    }
                    else
                    {
                        result.Failed.Add(Path.GetFileName(archive));
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, $"[Extract] {archive}");
                    result.Failed.Add(Path.GetFileName(archive));
                }
            }

            return result;
        }

        private static bool ExtractOne(string archive, string destination, Result result)
        {
            var lower = archive.ToLowerInvariant();
            Logger.Info($"[Extract] {archive} → {destination}");

            if (lower.EndsWith(".zip"))
            {
                try
                {
                    ExtractZip(archive, destination);
                    return true;
                }
                catch (InvalidDataException) when (FindSevenZip() != null)
                {
                    // Deflate64 / encrypted zips: let 7-Zip try.
                }
            }

            var sevenZip = FindSevenZip();
            if (sevenZip != null)
                return RunTool(sevenZip, $"x \"{archive}\" -o\"{destination}\" -y -aoa -bd");

            if (lower.EndsWith(".rar"))
            {
                var unrar = FindUnrar();
                if (unrar != null)
                    return RunTool(unrar, $"x -o+ -y \"{archive}\" \"{destination.TrimEnd('\\')}\\\"");
            }

            result.ToolMissing = true;
            Logger.Warn($"[Extract] No tool for {Path.GetFileName(archive)}: install 7-Zip to extract .rar/.7z archives");
            return false;
        }

        private static void ExtractZip(string archive, string destination)
        {
            var root = Path.GetFullPath(destination).TrimEnd('\\') + "\\";
            using (var zip = ZipFile.OpenRead(archive))
            {
                foreach (var entry in zip.Entries)
                {
                    var target = Path.GetFullPath(Path.Combine(destination, entry.FullName));
                    // Zip-slip guard: never write outside the destination folder.
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(target);
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    entry.ExtractToFile(target, true);
                }
            }
        }

        private static bool RunTool(string exe, string args)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using (var p = Process.Start(psi))
            {
                // Drain output so the child never blocks on a full pipe.
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                p.WaitForExit();
                if (p.ExitCode != 0)
                {
                    Logger.Warn($"[Extract] {Path.GetFileName(exe)} exited with {p.ExitCode}: {stderr.Result.Trim()}");
                    return false;
                }
                return true;
            }
        }

        private static void DeleteVolumes(string firstVolume)
        {
            var dir = Path.GetDirectoryName(firstVolume);
            var name = Path.GetFileName(firstVolume);
            string prefix;

            var part = RarPart.Match(name);
            if (part.Success) prefix = name.Substring(0, part.Index) + ".part";
            else if (NumberedVolume.IsMatch(name)) prefix = name.Substring(0, name.Length - 3);
            else prefix = null;

            var files = prefix == null
                ? new[] { firstVolume }
                : Directory.GetFiles(dir).Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();

            // Old-style RAR volumes: name.rar + name.r00, name.r01, …
            if (prefix == null && name.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))
            {
                var stem = Path.GetFileNameWithoutExtension(name);
                files = files.Concat(Directory.GetFiles(dir, stem + ".r??")
                    .Where(f => Regex.IsMatch(Path.GetExtension(f), @"^\.r\d\d$", RegexOptions.IgnoreCase))).ToArray();
            }

            foreach (var f in files)
            {
                try { File.Delete(f); }
                catch (Exception ex) { Logger.Warn($"[Extract] Could not delete {f}: {ex.Message}"); }
            }
        }

        public static string FindSevenZip()
        {
            return FirstExisting(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"),
                Path.Combine(Environment.GetEnvironmentVariable("ProgramW6432") ?? "", "7-Zip", "7z.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe"),
                FindOnPath("7z.exe"));
        }

        private static string FindUnrar()
        {
            return FirstExisting(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinRAR", "UnRAR.exe"),
                Path.Combine(Environment.GetEnvironmentVariable("ProgramW6432") ?? "", "WinRAR", "UnRAR.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "WinRAR", "UnRAR.exe"),
                FindOnPath("UnRAR.exe"));
        }

        private static string FindOnPath(string exe)
        {
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in path.Split(';'))
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(dir)) continue;
                    var candidate = Path.Combine(dir.Trim(), exe);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
            return null;
        }

        private static string FirstExisting(params string[] paths) =>
            paths.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
    }
}
