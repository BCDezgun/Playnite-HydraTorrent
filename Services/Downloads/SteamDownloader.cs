using HydraTorrent.Services.Steam;
using Newtonsoft.Json;
using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HydraTorrent.Services.Downloads
{
    public enum SteamOperation
    {
        Install,
        Update,
        Verify
    }

    /// <summary>
    /// Steam installs, updates and verifies run through Aurelia, shown in the same queue as torrents and
    /// direct downloads. Ids are "steam_&lt;appid&gt;"; requests use "aurelia:&lt;operation&gt;/&lt;appid&gt;" links
    /// so they travel through the existing queue code like any other download link.
    /// SavePath is the Steam library root (empty = Aurelia's configured library).
    /// </summary>
    public sealed class SteamDownloader : IDownloadClient
    {
        public const string IdPrefix = "steam_";
        public const string UriScheme = "aurelia:";

        private static readonly Regex UriRx = new Regex(@"^aurelia:(install|update|verify)/(\d+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsSteamId(string id) =>
            id != null && id.StartsWith(IdPrefix, StringComparison.OrdinalIgnoreCase);

        public static string GetId(int appId) => IdPrefix + appId.ToString(CultureInfo.InvariantCulture);

        public static bool TryGetAppId(string id, out int appId)
        {
            appId = 0;
            return IsSteamId(id) && int.TryParse(id.Substring(IdPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out appId) && appId > 0;
        }

        public static bool IsSteamUri(string uri) => uri != null && uri.TrimStart().StartsWith(UriScheme, StringComparison.OrdinalIgnoreCase);

        public static string BuildUri(SteamOperation op, int appId) =>
            $"{UriScheme}{op.ToString().ToLowerInvariant()}/{appId.ToString(CultureInfo.InvariantCulture)}";

        public static bool TryParseUri(string uri, out SteamOperation op, out int appId)
        {
            op = SteamOperation.Install;
            appId = 0;
            var m = UriRx.Match(uri?.Trim() ?? "");
            if (!m.Success) return false;
            op = (SteamOperation)Enum.Parse(typeof(SteamOperation), m.Groups[1].Value, true);
            return int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out appId) && appId > 0;
        }

        private class Job
        {
            public string Id { get; set; }
            public int AppId { get; set; }
            public string Name { get; set; }
            public string Library { get; set; }
            public SteamOperation Operation { get; set; }
            public DownloadState State { get; set; }
            public double Progress { get; set; }
            public long TotalBytes { get; set; }
            public long Downloaded { get; set; }
            public string Error { get; set; }
            public string InstallPath { get; set; }
            /// <summary>An install was started once, so Aurelia has it in its backlog: resume, don't restart.</summary>
            public bool StartedOnce { get; set; }

            [JsonIgnore] public Task Running;
            [JsonIgnore] public CancellationTokenSource Cts;
            [JsonIgnore] public long Speed;
            [JsonIgnore] public long? EtaSeconds;
            [JsonIgnore] public bool PauseRequested;
            [JsonIgnore] public bool RemoveRequested;
        }

        private readonly Func<AureliaCli> _cli;
        private readonly ILogger _logger;
        private readonly string _registryPath;
        private readonly object _lock = new object();
        private readonly object _saveLock = new object();
        private readonly Dictionary<string, Job> _jobs = new Dictionary<string, Job>(StringComparer.OrdinalIgnoreCase);
        private bool _running;

        /// <param name="cli">Returns the Aurelia to use right now (follows the settings), or null when Steam support is off.</param>
        public SteamDownloader(string dataDir, Func<AureliaCli> cli, ILogger logger)
        {
            _cli = cli;
            _logger = logger;
            _registryPath = Path.Combine(dataDir, "steam", "steam-downloads.json");
        }

        public bool IsRunning => _running;

        /// <summary>How long a paused install may take to stop by itself before its process is ended.</summary>
        public TimeSpan PauseGracePeriod { get; set; } = TimeSpan.FromSeconds(8);

        public Task StartAsync()
        {
            lock (_lock)
            {
                _jobs.Clear();
                try
                {
                    if (File.Exists(_registryPath))
                    {
                        var saved = JsonConvert.DeserializeObject<List<Job>>(File.ReadAllText(_registryPath)) ?? new List<Job>();
                        foreach (var j in saved.Where(j => j != null && IsSteamId(j.Id)))
                        {
                            // Nothing runs across a restart: the queue resumes whichever item is active.
                            if (j.State != DownloadState.Completed && j.State != DownloadState.Error)
                                j.State = DownloadState.Paused;
                            _jobs[j.Id] = j;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger?.Error(ex, "[Steam] Could not read the Steam download registry");
                }
                _running = true;
            }
            return Task.CompletedTask;
        }

        public async Task StopAsync()
        {
            List<Job> active;
            lock (_lock)
            {
                active = _jobs.Values.Where(j => j.Running != null).ToList();
                _running = false;
            }
            // Pause in Aurelia too, so its session daemon doesn't keep downloading after Playnite closes.
            await Task.WhenAll(active.Select(j => PauseJobAsync(j))).ConfigureAwait(false);
            Save();
        }

        public Task<string> AddAsync(DownloadRequest request)
        {
            var uri = request?.Uris?.FirstOrDefault(IsSteamUri);
            if (uri == null || !TryParseUri(uri, out var op, out var appId))
                throw new ArgumentException("Not a Steam (Aurelia) download link");

            var cli = _cli();
            if (cli == null || !cli.IsAvailable)
                throw new InvalidOperationException("Steam support is off or Aurelia is missing. Turn it on and download Aurelia in the plugin settings.");

            var id = GetId(appId);
            Job job;
            lock (_lock)
            {
                if (!_jobs.TryGetValue(id, out job) || job.Running == null)
                {
                    bool resumeBacklog = job != null && job.Operation == SteamOperation.Install
                                         && op == SteamOperation.Install && job.State != DownloadState.Completed && job.StartedOnce;
                    job = new Job
                    {
                        Id = id,
                        AppId = appId,
                        StartedOnce = resumeBacklog
                    };
                    _jobs[id] = job;
                }
                job.Operation = op;
                job.Name = string.IsNullOrWhiteSpace(request.DisplayName) ? $"Steam app {appId}" : request.DisplayName;
                job.Library = string.IsNullOrWhiteSpace(request.SavePath) ? null : request.SavePath;
                job.Error = null;
                if (job.Running == null)
                {
                    job.Progress = 0;
                    job.State = DownloadState.Paused;
                }
            }

            if (!request.StartPaused) StartJob(job);
            Save();
            return Task.FromResult(id);
        }

        public bool Contains(string id)
        {
            lock (_lock) return id != null && _jobs.ContainsKey(id);
        }

        public IList<DownloadStatus> GetAll()
        {
            lock (_lock) return _jobs.Values.Select(ToStatus).ToList();
        }

        public DownloadStatus Get(string id)
        {
            lock (_lock) return id != null && _jobs.TryGetValue(id, out var j) ? ToStatus(j) : null;
        }

        /// <summary>Aurelia doesn't expose a file list; the content is the install folder.</summary>
        public IList<DownloadFile> GetFiles(string id) => new List<DownloadFile>();

        public async Task PauseAsync(string id)
        {
            Job job;
            lock (_lock)
            {
                if (id == null || !_jobs.TryGetValue(id, out job)) return;
                if (job.State == DownloadState.Completed) return;
                if (job.Running == null)
                {
                    if (job.State != DownloadState.Error) job.State = DownloadState.Paused;
                    return;
                }
            }
            await PauseJobAsync(job).ConfigureAwait(false);
            Save();
        }

        public Task ResumeAsync(string id)
        {
            Job job;
            lock (_lock)
            {
                if (id == null || !_jobs.TryGetValue(id, out job)) return Task.CompletedTask;
                if (job.State == DownloadState.Completed || job.Running != null) return Task.CompletedTask;
            }
            StartJob(job);
            return Task.CompletedTask;
        }

        public async Task RemoveAsync(string id, bool deleteFiles)
        {
            Job job;
            lock (_lock)
            {
                if (id == null || !_jobs.TryGetValue(id, out job)) return;
                job.RemoveRequested = true;
            }

            var cli = _cli();
            if (job.Running != null)
            {
                if (cli != null && job.Operation == SteamOperation.Install)
                    await SafeAsync(() => cli.StopInstallAsync(job.AppId)).ConfigureAwait(false);
                job.Cts?.Cancel();
                await Task.WhenAny(job.Running ?? Task.CompletedTask, Task.Delay(10000)).ConfigureAwait(false);
            }

            // An unfinished install leaves a backlog entry (and partial files) in Aurelia.
            if (cli != null && job.Operation == SteamOperation.Install && job.State != DownloadState.Completed && job.StartedOnce)
                await SafeAsync(() => cli.ForgetInstallAsync(job.AppId, deleteFiles)).ConfigureAwait(false);

            lock (_lock) _jobs.Remove(id);
            Save();
        }

        public void Dispose()
        {
            lock (_lock)
            {
                foreach (var j in _jobs.Values) j.Cts?.Cancel();
            }
        }

        // ── Running ────────────────────────────────────────────────────────

        private void StartJob(Job job)
        {
            var cli = _cli();
            lock (_lock)
            {
                if (job.Running != null) return;
                if (cli == null || !cli.IsAvailable)
                {
                    job.State = DownloadState.Error;
                    job.Error = "Aurelia is missing: download it in the plugin settings (Steam section).";
                    return;
                }
                job.State = DownloadState.Resolving;   // until the first progress event
                job.Error = null;
                job.PauseRequested = false;
                job.RemoveRequested = false;
                job.Cts = new CancellationTokenSource();
                var ct = job.Cts.Token;
                job.Running = Task.Run(() => RunJobAsync(job, cli, ct));
            }
        }

        private async Task RunJobAsync(Job job, AureliaCli cli, CancellationToken ct)
        {
            void OnProgress(AureliaProgress p)
            {
                lock (_lock)
                {
                    if (job.PauseRequested) return;
                    job.State = p.State == "verifying" || p.State == "moving" ? DownloadState.Checking
                        : p.State == "queued" ? DownloadState.Resolving
                        : p.SpeedBytesPerSecond > 0 ? DownloadState.Downloading
                        : DownloadState.Stalled;
                    // 1.0 only once Aurelia reports success: the last bytes still have to be applied.
                    job.Progress = Math.Min(p.Fraction, 0.999);
                    job.TotalBytes = p.TotalBytes;
                    job.Downloaded = p.BytesDownloaded;
                    job.Speed = p.SpeedBytesPerSecond;
                    job.EtaSeconds = p.EtaSeconds;
                }
            }

            AureliaRunResult r = null;
            try
            {
                switch (job.Operation)
                {
                    case SteamOperation.Update:
                        r = await cli.UpdateAsync(job.AppId, OnProgress, ct).ConfigureAwait(false);
                        break;
                    case SteamOperation.Verify:
                        r = await cli.VerifyAsync(job.AppId, OnProgress, ct).ConfigureAwait(false);
                        break;
                    default:
                        if (job.StartedOnce)
                        {
                            r = await cli.ResumeInstallAsync(job.AppId, OnProgress, ct).ConfigureAwait(false);
                            // Nothing in Aurelia's backlog to resume (finished, forgotten or never recorded): install afresh.
                            if (!r.Ok && !r.Cancelled && !job.PauseRequested &&
                                (r.Error?.Type == "not_found" || r.Error?.Type == "invalid_input"))
                                r = await cli.InstallAsync(job.AppId, job.Library, OnProgress, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            lock (_lock) job.StartedOnce = true;
                            Save();
                            r = await cli.InstallAsync(job.AppId, job.Library, OnProgress, ct).ConfigureAwait(false);
                        }
                        break;
                }

                string installPath = null;
                if (r.Ok) installPath = await cli.GetInstallPathAsync(job.AppId).ConfigureAwait(false);

                lock (_lock)
                {
                    if (r.Ok)
                    {
                        job.State = DownloadState.Completed;
                        job.Progress = 1;
                        job.InstallPath = installPath ?? job.InstallPath;
                        if (job.TotalBytes > 0) job.Downloaded = job.TotalBytes;
                        _logger?.Info($"[Steam] {job.Operation} finished: {job.Name} ({job.AppId}) → {job.InstallPath}");
                    }
                    else if (job.PauseRequested || job.RemoveRequested || r.Cancelled || r.ExitCode == AureliaJson.ExitCancelled)
                    {
                        job.State = DownloadState.Paused;
                    }
                    else
                    {
                        job.State = DownloadState.Error;
                        job.Error = DescribeError(r);
                        _logger?.Warn($"[Steam] {job.Operation} of {job.Name} ({job.AppId}) failed: {job.Error}");
                    }
                }
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    job.State = DownloadState.Error;
                    job.Error = ex.Message;
                }
                _logger?.Error(ex, $"[Steam] {job.Operation} of {job.Name} crashed");
            }
            finally
            {
                lock (_lock)
                {
                    job.Running = null;
                    job.Speed = 0;
                    job.EtaSeconds = null;
                    job.Cts?.Dispose();
                    job.Cts = null;
                }
                if (!job.RemoveRequested) Save();
            }
        }

        private async Task PauseJobAsync(Job job)
        {
            var running = job.Running;
            lock (_lock) job.PauseRequested = true;
            if (running == null) return;

            var cli = _cli();
            if (cli != null)
                await SafeAsync(() => cli.PauseInstallAsync(job.AppId)).ConfigureAwait(false);

            // `install pause` ends the running command with "cancelled"; give it a moment, then end it ourselves.
            await Task.WhenAny(running, Task.Delay(PauseGracePeriod)).ConfigureAwait(false);
            if (!running.IsCompleted)
            {
                job.Cts?.Cancel();
                await Task.WhenAny(running, Task.Delay(5000)).ConfigureAwait(false);
            }
            lock (_lock)
            {
                if (job.State != DownloadState.Completed && job.State != DownloadState.Error)
                    job.State = DownloadState.Paused;
            }
        }

        /// <summary>A short, user-facing message for a failed run.</summary>
        public static string DescribeError(AureliaRunResult r)
        {
            switch (r?.Error?.Type)
            {
                case "auth_required": return "Not signed in to Steam. Sign in under Settings → HydraTorrent → Steam.";
                case "disk_full": return "Not enough free space in the Steam library folder.";
                case "offline": return "No network connection.";
                case "rate_limited": return "Steam is throttling requests; try again in a few minutes.";
                case "steam_running": return "Close the Steam client first, then resume.";
                case "access_denied": return "This Steam account doesn't own this game.";
            }
            return r?.Error?.ToString() ?? $"Aurelia exited with code {r?.ExitCode}";
        }

        private DownloadStatus ToStatus(Job j) => new DownloadStatus
        {
            Id = j.Id,
            Kind = DownloadKind.Steam,
            Name = j.Name,
            SavePath = j.Library,
            ContentPath = j.InstallPath,
            State = j.State,
            Progress = j.Progress,
            DownloadSpeed = j.Speed,
            TotalSize = j.TotalBytes > 0 ? (long?)j.TotalBytes : null,
            Downloaded = j.Downloaded,
            EstimatedTime = j.EtaSeconds.HasValue ? TimeSpan.FromSeconds(j.EtaSeconds.Value) : (TimeSpan?)null,
            Error = j.Error
        };

        private void Save()
        {
            try
            {
                lock (_saveLock)
                {
                    string json;
                    lock (_lock) json = JsonConvert.SerializeObject(_jobs.Values.ToList(), Formatting.Indented);
                    Directory.CreateDirectory(Path.GetDirectoryName(_registryPath));
                    var tmp = _registryPath + ".tmp";
                    File.WriteAllText(tmp, json);
                    if (File.Exists(_registryPath)) File.Delete(_registryPath);
                    File.Move(tmp, _registryPath);
                }
            }
            catch (Exception ex)
            {
                _logger?.Warn($"[Steam] Could not save the Steam download registry: {ex.Message}");
            }
        }

        private async Task SafeAsync(Func<Task<AureliaRunResult>> action)
        {
            try
            {
                var r = await action().ConfigureAwait(false);
                if (!r.Ok && r.Error != null) _logger?.Debug($"[Steam] {r.Error}");
            }
            catch (Exception ex)
            {
                _logger?.Warn($"[Steam] {ex.Message}");
            }
        }
    }
}
