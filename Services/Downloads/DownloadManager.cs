using HydraTorrent.Services.Steam;
using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace HydraTorrent.Services.Downloads
{
    /// <summary>
    /// In-process download manager: one entry point for torrents (MonoTorrent), direct HTTP downloads
    /// and Steam installs through Aurelia. Ids are the lower-case info-hash for torrents, "dl_…" for
    /// direct downloads and "steam_&lt;appid&gt;" for Steam, so they slot into the existing
    /// TorrentResult.TorrentHash field.
    /// </summary>
    public sealed class DownloadManager : IDownloadClient
    {
        private readonly ILogger _logger;
        private readonly TorrentDownloader _torrents;
        private readonly HttpDownloader _direct;
        private readonly SteamDownloader _steam;
        private readonly TaskCompletionSource<bool> _started =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <param name="aurelia">The Aurelia to run Steam downloads with, or null while Steam support is off.</param>
        public DownloadManager(string dataDir, DownloadEngineOptions options, ILogger logger, Func<AureliaCli> aurelia = null)
        {
            _logger = logger;
            _torrents = new TorrentDownloader(dataDir, options, logger);
            _direct = new HttpDownloader(dataDir, options, logger);
            _steam = new SteamDownloader(dataDir, aurelia ?? (() => null), logger);
        }

        public bool IsRunning => _torrents.IsRunning;

        public int? TorrentListenPort => _torrents.ListeningPort;
        public int DhtNodeCount => _torrents.DhtNodeCount;

        /// <summary>Completes once the engines are up (callers that start early can await this).</summary>
        public Task WhenStarted => _started.Task;

        public async Task StartAsync()
        {
            try
            {
                await _torrents.StartAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "[Downloads] Torrent engine failed to start");
            }

            try
            {
                await _direct.StartAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "[Downloads] Direct downloader failed to start");
            }

            try
            {
                await _steam.StartAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "[Downloads] Steam downloader failed to start");
            }

            _started.TrySetResult(true);
        }

        public async Task StopAsync()
        {
            await Task.WhenAll(_torrents.StopAsync(), _direct.StopAsync(), _steam.StopAsync()).ConfigureAwait(false);
        }

        public async Task ApplyOptionsAsync(DownloadEngineOptions options)
        {
            _direct.ApplyOptions(options);
            await _torrents.ApplyOptionsAsync(options).ConfigureAwait(false);
        }

        public static bool IsMagnet(string uri) =>
            uri != null && uri.TrimStart().StartsWith("magnet:", StringComparison.OrdinalIgnoreCase);

        /// <summary>Id the request would get, without adding it.</summary>
        public static string PredictId(IEnumerable<string> uris)
        {
            var list = uris?.Where(u => !string.IsNullOrWhiteSpace(u)).ToList() ?? new List<string>();
            if (list.Count == 0) return null;
            if (SteamDownloader.IsSteamUri(list[0]))
                return SteamDownloader.TryParseUri(list[0], out _, out var appId) ? SteamDownloader.GetId(appId) : null;
            return IsMagnet(list[0]) ? TorrentDownloader.GetId(list[0]) : HttpDownloader.GetId(list);
        }

        public async Task<string> AddAsync(DownloadRequest request)
        {
            await WhenStarted.ConfigureAwait(false);

            var uris = request?.Uris?.Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
            if (uris == null || uris.Count == 0) throw new ArgumentException("No download links");

            if (SteamDownloader.IsSteamUri(uris[0]))
                return await _steam.AddAsync(request).ConfigureAwait(false);

            if (IsMagnet(uris[0]))
                return await _torrents.AddAsync(uris[0], request.SavePath, request.StartPaused).ConfigureAwait(false);

            return await _direct.AddAsync(request).ConfigureAwait(false);
        }

        public bool Contains(string id) =>
            SteamDownloader.IsSteamId(id) ? _steam.Contains(id)
            : HttpDownloader.IsDirectId(id) ? _direct.Contains(id)
            : _torrents.Contains(id);

        public IList<DownloadStatus> GetAll() => _torrents.GetAll().Concat(_direct.GetAll()).Concat(_steam.GetAll()).ToList();

        public DownloadStatus Get(string id) =>
            SteamDownloader.IsSteamId(id) ? _steam.Get(id)
            : HttpDownloader.IsDirectId(id) ? _direct.Get(id)
            : _torrents.Get(id);

        public IList<DownloadFile> GetFiles(string id) =>
            SteamDownloader.IsSteamId(id) ? _steam.GetFiles(id)
            : HttpDownloader.IsDirectId(id) ? _direct.GetFiles(id)
            : _torrents.GetFiles(id);

        public Task PauseAsync(string id)
        {
            if (string.IsNullOrEmpty(id)) return Task.CompletedTask;
            if (SteamDownloader.IsSteamId(id)) return _steam.PauseAsync(id);
            return HttpDownloader.IsDirectId(id) ? _direct.PauseAsync(id) : _torrents.PauseAsync(id);
        }

        public Task ResumeAsync(string id)
        {
            if (string.IsNullOrEmpty(id)) return Task.CompletedTask;
            if (SteamDownloader.IsSteamId(id)) return _steam.ResumeAsync(id);
            return HttpDownloader.IsDirectId(id) ? _direct.ResumeAsync(id) : _torrents.ResumeAsync(id);
        }

        public Task RemoveAsync(string id, bool deleteFiles)
        {
            if (string.IsNullOrEmpty(id)) return Task.CompletedTask;
            if (SteamDownloader.IsSteamId(id)) return _steam.RemoveAsync(id, deleteFiles);
            return HttpDownloader.IsDirectId(id) ? _direct.RemoveAsync(id, deleteFiles) : _torrents.RemoveAsync(id, deleteFiles);
        }

        public void Dispose()
        {
            try { StopAsync().Wait(TimeSpan.FromSeconds(20)); } catch { }
            _direct.Dispose();
            _steam.Dispose();
        }
    }
}
