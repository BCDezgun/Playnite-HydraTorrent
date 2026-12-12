using HydraTorrent.Models;
using HydraTorrent.Services;
using HydraTorrent.Services.Discord;
using HydraTorrent.Services.Downloads;
using HydraTorrent.Views;
using Playnite.SDK;
using Playnite.SDK.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HydraTorrent.Services
{
    public class TorrentMonitor : ITorrentMonitor, IDisposable
    {
        private readonly IPlayniteAPI _api;
        private readonly HydraTorrent _plugin;
        private readonly DownloadManager _downloads;
        private CancellationTokenSource _cancellationTokenSource;
        private Task _monitorTask;
        private bool _isRunning;
        private GameSetupService _gameSetupService;
        private CompletedManager _completedManager;

        // Для отслеживания времени загрузки
        private Dictionary<Guid, DateTime> _downloadStartTimes = new Dictionary<Guid, DateTime>();

        // Ошибки, о которых уже сообщили (чтобы не спамить уведомлениями каждую секунду)
        private readonly HashSet<string> _reportedErrors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static readonly ILogger logger = LogManager.GetLogger();

        private StatisticsManager _statisticsManager;

        // Discord Rich Presence
        private DiscordAssetResolver _discordAssetResolver;
        private DiscordRichPresenceService _discordService;
        private DateTime _lastDiscordUpdate = DateTime.MinValue;
        private const int DISCORD_UPDATE_INTERVAL_SEC = 10;

        public TorrentMonitor(IPlayniteAPI api, HydraTorrent plugin)
        {
            _api = api;
            _plugin = plugin;
            _cancellationTokenSource = new CancellationTokenSource();
            _downloads = plugin.Downloads;
            _gameSetupService = plugin.Resolve<IGameSetupService>() as GameSetupService;
            _completedManager = null;
            _statisticsManager = null;
        }

        // ────────────────────────────────────────────────────────────────
        // Запуск и остановка мониторинга
        // ────────────────────────────────────────────────────────────────

        private int GetPollIntervalMs()
        {
            var queue = _plugin.DownloadQueue;
            if (queue != null && queue.Any(q => q.QueueStatus == "Downloading"))
                return 1000;
            return 10000;
        }

        public void Start()
        {
            if (_isRunning) return;
            _isRunning = true;

            _monitorTask = Task.Run(async () =>
            {
                try
                {
                    await _downloads.WhenStarted;

                    InitializeManagers();
                    HydraTorrent.logger.Info("Hydra Monitor: download engine ready.");

                    while (!_cancellationTokenSource.Token.IsCancellationRequested)
                    {
                        try
                        {
                            await MonitorTickAsync();
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            HydraTorrent.logger.Error(ex, "Error during download monitoring tick.");
                        }

                        try
                        {
                            await Task.Delay(GetPollIntervalMs(), _cancellationTokenSource.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    HydraTorrent.logger.Error(ex, "Hydra Monitor stopped unexpectedly");
                }
                finally
                {
                    _isRunning = false;
                }
            });
        }

        public void Stop()
        {
            if (!_isRunning) return;

            _cancellationTokenSource.Cancel();
            _isRunning = false;

            try
            {
                _monitorTask?.Wait(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // Игнорируем ошибки при остановке
            }
        }

        public void Dispose()
        {
            Stop();
            _cancellationTokenSource?.Dispose();
            _discordService?.Dispose();
        }

        // ────────────────────────────────────────────────────────────────
        // Основной цикл мониторинга
        // ────────────────────────────────────────────────────────────────

        private static DownloadStatus Find(IList<DownloadStatus> all, string id) =>
            string.IsNullOrEmpty(id) ? null : all.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

        private async Task MonitorTickAsync()
        {
            if (!_isRunning) return;

            if (_completedManager == null)
            {
                InitializeManagers();
                if (_completedManager == null) return;
            }

            var torrents = _downloads.GetAll();

            // The queue already knows which game each download belongs to: no per-game file reads.
            foreach (var item in _plugin.DownloadQueue.ToList())
            {
                if (!item.GameId.HasValue) continue;
                var torrent = Find(torrents, item.TorrentHash);
                if (torrent == null) continue;

                var game = _api.Database.Games.Get(item.GameId.Value);
                if (game != null)
                    UpdateGameProgress(game, torrent);

                ReportErrorOnce(item, torrent);
            }

            await ManageQueueAsync(torrents);
            await CheckCompletedDownloadsAsync(torrents);
            await CheckSeedRatioAsync(torrents);
            UpdateDiscordPresence();
        }

        private void ReportErrorOnce(TorrentResult item, DownloadStatus status)
        {
            if (status.State != DownloadState.Error || string.IsNullOrEmpty(status.Error))
            {
                _reportedErrors.Remove(status.Id);
                return;
            }

            if (!_reportedErrors.Add(status.Id)) return;

            _api.Notifications.Add(new NotificationMessage(
                "HydraTorrent-error-" + status.Id,
                string.Format(ResourceProvider.GetString("LOC_HydraTorrent_DownloadFailed"), item.GameName ?? item.Name, status.Error),
                NotificationType.Error));
        }

        private async Task ManageQueueAsync(IList<DownloadStatus> allTorrents)
        {
            try
            {
                var queue = _plugin.DownloadQueue;
                if (queue == null || !queue.Any()) return;

                var priorityDownload = queue
                    .Where(q => q.QueuePosition == 0 && q.QueueStatus == "Downloading")
                    .FirstOrDefault()
                    ?? queue.FirstOrDefault(q => q.QueueStatus == "Downloading");

                foreach (var item in queue.ToList())
                {
                    var torrent = Find(allTorrents, item.TorrentHash);
                    if (torrent == null) continue;

                    if (item == priorityDownload)
                    {
                        // Приоритетная загрузка — должна работать (но не перезапускаем упавшую с ошибкой)
                        if (torrent.IsPaused)
                            await _downloads.ResumeAsync(item.TorrentHash);

                        if (item.GameId.HasValue && !_downloadStartTimes.ContainsKey(item.GameId.Value))
                        {
                            _downloadStartTimes[item.GameId.Value] = DateTime.Now;
                            HydraTorrent.logger.Debug($"[Stat] Зафиксировано время начала для: {item.Name}");
                        }
                    }
                    else if (item.QueueStatus == "Queued" || item.QueueStatus == "Paused")
                    {
                        // Очередь ИЛИ ручная пауза — должна быть на паузе
                        if (!torrent.IsPaused && !torrent.IsComplete && torrent.State != DownloadState.Error)
                            await _downloads.PauseAsync(item.TorrentHash);
                    }
                }
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Error(ex, "Ошибка управления очередью");
            }
        }

        private async Task CheckCompletedDownloadsAsync(IList<DownloadStatus> allTorrents)
        {
            try
            {
                var queue = _plugin.DownloadQueue;
                if (queue == null || !queue.Any())
                    return;

                var activeItems = queue.Where(q => q.QueueStatus == "Downloading").ToList();

                foreach (var activeItem in activeItems)
                {
                    if (activeItem.GameId.HasValue && !_downloadStartTimes.ContainsKey(activeItem.GameId.Value))
                    {
                        _downloadStartTimes[activeItem.GameId.Value] = DateTime.Now;
                    }
                }

                var settings = _plugin.GetSettings().Settings;

                foreach (var item in activeItems)
                {
                    var torrent = Find(allTorrents, item.TorrentHash);
                    if (torrent == null || !torrent.IsComplete)
                        continue;

                    HydraTorrent.logger.Info($"✅ Загрузка завершена: {item.Name}");

                    SaveDownloadStatistics(item, torrent);
                    item.QueueStatus = "Completed";

                    if (item.GameId.HasValue)
                    {
                        if (torrent.Kind == DownloadKind.Steam)
                        {
                            // Aurelia installed it into a Steam library: record the folder, launch goes through Aurelia.
                            try
                            {
                                await _plugin.FinishSteamOperationAsync(item, torrent);
                            }
                            catch (Exception ex)
                            {
                                HydraTorrent.logger.Error(ex, $"Steam post-install failed: {item.Name}");
                            }
                        }
                        else if (!string.IsNullOrEmpty(item.DownloadPath))
                        {
                            try
                            {
                                await _gameSetupService.ProcessDownloadedGameAsync(
                                    item.GameId.Value,
                                    item.DownloadPath,
                                    item.TorrentHash);
                            }
                            catch (Exception ex)
                            {
                                HydraTorrent.logger.Error(ex, $"Ошибка пост-обработки: {item.Name}");
                            }
                        }

                        _completedManager.AddCompletedItem(item);

                        _statisticsManager.AddCompletedDownload(item);
                        _statisticsManager.Save();

                        _plugin.DownloadQueue.Remove(item);
                        _plugin.SaveQueue();

                        HydraTorrent.LiveStatus.Remove(item.GameId.Value);

                        if (HydraHubView.CurrentInstance != null)
                        {
                            HydraHubView.CurrentInstance.Dispatcher.Invoke(() =>
                            {
                                HydraHubView.CurrentInstance.UpdateCompletedUI();
                                HydraHubView.CurrentInstance.UpdateStatisticsUI();
                                HydraHubView.CurrentInstance.UpdateQueueUI();
                            });
                        }
                    }

                    // Direct and Steam downloads have nothing to seed; torrents follow the seeding setting.
                    if (!settings.KeepSeedingAfterDownload || torrent.Kind != DownloadKind.Torrent)
                    {
                        await RemoveTorrentFromClientAsync(item.TorrentHash);
                        item.IsRemovedFromClient = true;
                        _completedManager.UpdateItem(item);
                    }

                    _plugin.SaveQueue();

                    _api.Notifications.Add(new NotificationMessage(
                        "HydraTorrent",
                        $"✅ {ResourceProvider.GetString("LOC_HydraTorrent_DownloadCompleted")}: {item.Name}",
                        NotificationType.Info));

                    await _plugin.StartNextInQueueAsync();
                }
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Error(ex, "Ошибка проверки завершённых загрузок");
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Проверка ratio для автоудаления
        // ────────────────────────────────────────────────────────────────

        private async Task CheckSeedRatioAsync(IList<DownloadStatus> allTorrents)
        {
            try
            {
                var settings = _plugin.GetSettings().Settings;

                if (!settings.KeepSeedingAfterDownload || !settings.AutoRemoveAfterSeedRatio)
                    return;

                var completedItems = _completedManager.CompletedItems
                    .Where(c => !c.IsRemovedFromClient && !string.IsNullOrEmpty(c.TorrentHash))
                    .ToList();

                if (!completedItems.Any())
                    return;

                var ratioThreshold = settings.GetSeedRatioValue();

                foreach (var item in completedItems)
                {
                    var torrent = Find(allTorrents, item.TorrentHash);

                    if (torrent == null)
                    {
                        item.IsRemovedFromClient = true;
                        continue;
                    }

                    var currentRatio = torrent.Ratio;
                    item.SeedRatio = currentRatio;
                    item.TotalUploadedBytes = torrent.Uploaded ?? 0;

                    if (currentRatio >= ratioThreshold)
                    {
                        HydraTorrent.logger.Info($"🔄 Достигнут ratio {currentRatio:F2} для: {item.Name}");

                        await RemoveTorrentFromClientAsync(item.TorrentHash);
                        item.IsRemovedFromClient = true;

                        _completedManager.UpdateItem(item);

                        _api.Notifications.Add(new NotificationMessage(
                            "HydraTorrent",
                            string.Format(ResourceProvider.GetString("LOC_HydraTorrent_TorrentRemovedRatio"),
                                item.Name, currentRatio.ToString("F2")),
                            NotificationType.Info));
                    }
                }
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Error(ex, "Ошибка проверки seed ratio");
            }
        }

        public void InitializeManagers()
        {
            if (_completedManager == null)
            {
                _completedManager = _plugin.Resolve<ICompletedManager>() as CompletedManager;
            }
            if (_statisticsManager == null)
            {
                _statisticsManager = _plugin.Resolve<IStatisticsManager>() as StatisticsManager;
            }

            if (_discordAssetResolver == null && _plugin.GetSettings().Settings.EnableDiscordRichPresence)
            {
                _discordAssetResolver = new DiscordAssetResolver();

                if (_discordAssetResolver.LoadAssets())
                {
                    _discordService = new DiscordRichPresenceService(_discordAssetResolver, _plugin.PlayniteApi);
                    _discordService.Initialize();
                }
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Удаление загрузки из движка (файлы сохраняются)
        // ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Удаляет загрузку из встроенного клиента, сохраняя скачанные файлы.
        /// </summary>
        public async Task<bool> RemoveTorrentFromClientAsync(string hash)
        {
            try
            {
                if (string.IsNullOrEmpty(hash))
                {
                    logger.Warn("Попытка удаления торрента с пустым хешем");
                    return false;
                }

                await _downloads.RemoveAsync(hash, false);
                HydraTorrent.logger.Info($"Загрузка удалена из клиента: {hash}");
                return true;
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Error(ex, $"Ошибка удаления торрента: {hash}");
                return false;
            }
        }

        public async Task<int> RemoveTorrentsFromClientAsync(IEnumerable<string> hashes)
        {
            int removed = 0;
            foreach (var hash in hashes)
            {
                if (await RemoveTorrentFromClientAsync(hash))
                {
                    removed++;
                }
            }
            return removed;
        }

        // ────────────────────────────────────────────────────────────────
        // Сохранение статистики загрузки
        // ────────────────────────────────────────────────────────────────

        private void SaveDownloadStatistics(TorrentResult item, DownloadStatus torrent)
        {
            try
            {
                item.TotalDownloadedBytes = torrent.Downloaded ?? torrent.TotalSize ?? 0;
                item.TotalUploadedBytes = torrent.Uploaded ?? 0;
                item.SeedRatio = torrent.Ratio;

                if (item.GameId.HasValue)
                {
                    if (_downloadStartTimes.TryGetValue(item.GameId.Value, out var startTime))
                    {
                        item.DownloadDuration = DateTime.Now - startTime;
                        _downloadStartTimes.Remove(item.GameId.Value);
                    }
                    else if (torrent.DownloadSpeed > 0 && torrent.Downloaded > 0)
                    {
                        item.DownloadDuration = TimeSpan.FromSeconds(
                            (double)torrent.Downloaded / Math.Max(torrent.DownloadSpeed, 1));
                    }

                    if (item.DownloadDuration.HasValue && item.DownloadDuration.Value.TotalSeconds > 0)
                    {
                        item.AverageDownloadSpeed = (long)(item.TotalDownloadedBytes / item.DownloadDuration.Value.TotalSeconds);
                    }
                    else if (torrent.DownloadSpeed > 0)
                    {
                        item.AverageDownloadSpeed = torrent.DownloadSpeed;
                    }
                }

                HydraTorrent.logger.Info($"Статистика сохранена для {item.Name}: " +
                    $"Downloaded={FormatBytes(item.TotalDownloadedBytes)}, " +
                    $"Uploaded={FormatBytes(item.TotalUploadedBytes)}, " +
                    $"Duration={item.DownloadDuration?.ToString(@"hh\:mm\:ss") ?? "N/A"}, " +
                    $"AvgSpeed={FormatBytes(item.AverageDownloadSpeed)}/s, " +
                    $"Ratio={item.SeedRatio:F2}");
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Error(ex, "Ошибка сохранения статистики");
            }
        }

        private string FormatBytes(long bytes)
        {
            string[] sizes = { "B", "KB", "MB", "GB", "TB" };
            int order = 0;
            double size = bytes;
            while (size >= 1024 && order < sizes.Length - 1)
            {
                order++;
                size /= 1024;
            }
            return $"{size:0.##} {sizes[order]}";
        }

        // ────────────────────────────────────────────────────────────────
        // Обновление прогресса одной игры
        // ────────────────────────────────────────────────────────────────

        /// <summary>True when the download is not transferring (paused, stopped or failed).</summary>
        public static bool IsPausedState(DownloadStatus torrent) =>
            torrent.State == DownloadState.Error || (!torrent.IsActive && !torrent.IsComplete);

        /// <summary>Localized, human-readable status for LiveStatus. Display only: use IsPausedState for logic.</summary>
        public static string BuildStatusText(DownloadStatus torrent)
        {
            string L(string key) => Playnite.SDK.ResourceProvider.GetString("LOC_HydraTorrent_" + key);
            string percent = (torrent.Progress * 100).ToString("F1");

            if (torrent.State == DownloadState.Error)
                return string.Format(L("DownloadError"), torrent.Error);
            if (torrent.IsComplete)
                return L("StatusCompleted");
            if (torrent.IsActive)
                return string.Format(L("DownloadProgressText"), percent,
                    (torrent.DownloadSpeed / 1024.0 / 1024.0).ToString("F1"));
            return string.Format(L("PausedProgressText"), percent);
        }

        private void UpdateGameProgress(Game game, DownloadStatus torrent)
        {
            if (!string.IsNullOrEmpty(torrent.Id) && _completedManager.IsTorrentRemoved(torrent.Id))
                return;

            if (_completedManager.GetByGameId(game.Id) != null)
                return;

            var queueItem = _plugin.DownloadQueue.FirstOrDefault(q => q.GameId == game.Id);
            if (queueItem != null && queueItem.QueueStatus == "Completed")
                return;

            HydraTorrent.LiveStatus[game.Id] = new HydraTorrent.TorrentStatusInfo
            {
                Progress = torrent.Progress,
                Status = BuildStatusText(torrent),
                IsPaused = IsPausedState(torrent),
                DownloadSpeed = torrent.DownloadSpeed,
                UploadSpeed = torrent.UploadSpeed,
                TotalSize = torrent.TotalSize ?? 0,
                DownloadedSize = torrent.Downloaded ?? 0,
                ETA = torrent.EstimatedTime,
                Seeds = torrent.Seeds,
                Peers = torrent.Peers
            };
        }

        public CompletedManager GetCompletedManager()
        {
            return _completedManager;
        }

        // ────────────────────────────────────────────────────────────────
        // Discord Rich Presence
        // ────────────────────────────────────────────────────────────────

        private void UpdateDiscordPresence()
        {
            if (!_plugin.GetSettings().Settings.EnableDiscordRichPresence || _discordService == null)
                return;

            if (DateTime.UtcNow - _lastDiscordUpdate < TimeSpan.FromSeconds(DISCORD_UPDATE_INTERVAL_SEC))
                return;

            try
            {
                var queue = _plugin.DownloadQueue;
                if (queue == null || !queue.Any())
                {
                    _discordService.Clear();
                    return;
                }

                var activeDownload = queue.FirstOrDefault(q => q.QueueStatus == "Downloading");

                if (activeDownload != null && activeDownload.GameId.HasValue)
                {
                    if (HydraTorrent.LiveStatus.TryGetValue(activeDownload.GameId.Value, out var status))
                    {
                        _discordService.UpdateDownloading(activeDownload, status);
                        _lastDiscordUpdate = DateTime.UtcNow;
                    }
                }
                else
                {
                    var pausedDownload = queue.FirstOrDefault(q => q.QueueStatus == "Paused");

                    if (pausedDownload != null && pausedDownload.GameId.HasValue)
                    {
                        if (HydraTorrent.LiveStatus.TryGetValue(pausedDownload.GameId.Value, out var status))
                        {
                            _discordService.UpdatePaused(pausedDownload, status);
                            _lastDiscordUpdate = DateTime.UtcNow;
                        }
                    }
                    else
                    {
                        _discordService.Clear();
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Error(ex, "[Discord] Error updating Rich Presence");
            }
        }
    }
}
