using HydraTorrent.Models;
using HydraTorrent.Scrapers;
using HydraTorrent.Services;
using HydraTorrent.Services.Downloads;
using HydraTorrent.Views;
using Newtonsoft.Json;
using Playnite.SDK;
using Playnite.SDK.Events;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Reflection;

namespace HydraTorrent
{
    public partial class HydraTorrent : LibraryPlugin
    {
        public static readonly ILogger logger = LogManager.GetLogger();
        public static HydraTorrent Instance { get; private set; }
        private HydraTorrentSettingsViewModel settings { get; set; }

        public override Guid Id { get; } = Guid.Parse("c2177dc7-8179-4098-8b6c-d683ce415279");
        public override string Name => "HydraTorrent";
        public override LibraryClient Client { get; } = new HydraTorrentClient();

        private const string TorrentDataFolder = "HydraTorrents";

        private ServiceContainer _services;
        private ScraperService _scraperService;
        private DownloadManager _downloads;
        private TorrentMonitor _monitor;
        private Playnite_HydraTorrent.Views.DownloadProgressView downloadProgressView;

        public static Dictionary<Guid, TorrentStatusInfo> LiveStatus = new Dictionary<Guid, TorrentStatusInfo>();

        public CompletedManager GetCompletedManager() => _services.Resolve<ICompletedManager>() as CompletedManager;
        public StatisticsManager GetStatisticsManager() => _services.Resolve<IStatisticsManager>() as StatisticsManager;
        /// <summary>Built-in torrent + direct download engine.</summary>
        public DownloadManager Downloads => _downloads;
        public TorrentMonitor Monitor => _monitor;

        // ────────────────────────────────────────────────────────────────
        // Очередь загрузок
        // ────────────────────────────────────────────────────────────────

        private const string QueueFileName = "queue.json";
        public List<TorrentResult> DownloadQueue { get; set; } = new List<TorrentResult>();
        private readonly SemaphoreSlim _queueLock = new SemaphoreSlim(1, 1);

        public class TorrentStatusInfo
        {
            /// <summary>Display text only; check <see cref="IsPaused"/> for state.</summary>
            public string Status { get; set; }
            /// <summary>Not transferring: paused by the user, stopped or failed.</summary>
            public bool IsPaused { get; set; }
            public double Progress { get; set; }
            public long DownloadSpeed { get; set; }
            public long UploadSpeed { get; set; }
            public long TotalSize { get; set; }
            public long DownloadedSize { get; set; }
            public TimeSpan? ETA { get; set; }
            public int? Seeds { get; set; }
            public int? Peers { get; set; }
        }

        public HydraTorrent(IPlayniteAPI api) : base(api)
        {
            Instance = this;
            
            // Подписываемся на загрузку сборок из ресурсов
            AppDomain.CurrentDomain.AssemblyResolve += ResolveAssembly;
            
            settings = new HydraTorrentSettingsViewModel(this);
            _downloads = new DownloadManager(
                Path.Combine(GetPluginUserDataPath(), "Engine"),
                DownloadEngineOptions.From(settings.Settings),
                logger,
                GetAurelia);
            _scraperService = new ScraperService(settings.Settings);

            _services = new ServiceContainer();
            _services.RegisterInstance<IDownloadClient>(_downloads);
            _services.RegisterInstance<HydraTorrent>(this);
            _services.RegisterInstance<IPlayniteAPI>(api);

            _services.Register<ICompletedManager>(() =>
            {
                var cm = new CompletedManager(this);
                cm.LoadCompletedItems();
                return cm;
            });

            _services.Register<IStatisticsManager>(() =>
            {
                var sm = new StatisticsManager(GetPluginUserDataPath(), GetCompletedManager());
                sm.Load();
                return sm;
            });

            _services.Register<IGameSetupService>(() => new GameSetupService(this));

            _monitor = new TorrentMonitor(api, this);

            Properties = new LibraryPluginProperties { HasSettings = true };

            AddCustomElementSupport(new AddCustomElementSupportArgs
            {
                ElementList = new List<string> { "DownloadProgressControl" },
                SourceName = "HydraTorrent"
            });
        }

        public T Resolve<T>() => _services.Resolve<T>();

        // ────────────────────────────────────────────────────────────────
        // Assembly Resolver (Загрузка DLL из ресурсов)
        // ────────────────────────────────────────────────────────────────

        private Assembly ResolveAssembly(object sender, ResolveEventArgs args)
        {
            var assemblyName = new AssemblyName(args.Name).Name;
            
            // Определяем имя ресурса по имени запрашиваемой сборки
            string resourceName = null;
            
            if (assemblyName == "DiscordRPC")
                resourceName = "HydraTorrent.DiscordRPC.dll";
            else if (assemblyName == "Newtonsoft.Json")
                resourceName = "HydraTorrent.Newtonsoft.Json.dll";

            if (string.IsNullOrEmpty(resourceName))
            {
                // Dependencies shipped next to the plugin (MonoTorrent, ReusableTasks, …) can be
                // requested with an older version than the copy we ship; load ours regardless.
                try
                {
                    var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                    var candidate = Path.Combine(dir, assemblyName + ".dll");
                    if (File.Exists(candidate))
                        return Assembly.LoadFrom(candidate);
                }
                catch (Exception ex)
                {
                    logger.Warn($"Could not resolve {args.Name}: {ex.Message}");
                }
                return null;
            }

            // Загружаем сборку из ресурсов
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
            {
                if (stream == null)
                    return null;
                    
                byte[] bytes = new byte[stream.Length];
                stream.Read(bytes, 0, bytes.Length);
                return Assembly.Load(bytes);
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Хранение данных торрента
        // ────────────────────────────────────────────────────────────────

        private string GetTorrentDataPath(Guid gameId)
        {
            var dataDir = Path.Combine(GetPluginUserDataPath(), TorrentDataFolder);
            Directory.CreateDirectory(dataDir);
            return Path.Combine(dataDir, $"{gameId}.json");
        }

        public TorrentResult GetHydraData(Game game)
        {
            if (game == null) return null;

            var filePath = GetTorrentDataPath(game.Id);
            if (!File.Exists(filePath)) return null;

            try
            {
                var json = File.ReadAllText(filePath);
                return JsonConvert.DeserializeObject<TorrentResult>(json);
            }
            catch (Exception ex)
            {
                logger.Error(ex, $"Ошибка загрузки данных торрента для {game.Name}");
                return null;
            }
        }

        public void SaveHydraData(Game game, TorrentResult torrent)
        {
            if (game == null || torrent == null) return;

            var filePath = GetTorrentDataPath(game.Id);

            try
            {
                var json = JsonConvert.SerializeObject(torrent, Formatting.Indented);
                File.WriteAllText(filePath, json);
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Ошибка сохранения данных торрента");
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Хранение очереди загрузок
        // ────────────────────────────────────────────────────────────────

        private string GetQueueFilePath()
        {
            var dataDir = Path.Combine(GetPluginUserDataPath(), TorrentDataFolder);
            Directory.CreateDirectory(dataDir);
            return Path.Combine(dataDir, QueueFileName);
        }

        public void LoadQueue()
        {
            var filePath = GetQueueFilePath();
            if (!File.Exists(filePath))
            {
                DownloadQueue = new List<TorrentResult>();
                return;
            }

            try
            {
                var json = File.ReadAllText(filePath);
                DownloadQueue = JsonConvert.DeserializeObject<List<TorrentResult>>(json) ?? new List<TorrentResult>();
                logger.Info($"Очередь: загружено {DownloadQueue.Count} элементов");
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Ошибка загрузки очереди");
                DownloadQueue = new List<TorrentResult>();
            }
        }

        public void SaveQueue()
        {
            var filePath = GetQueueFilePath();
            try
            {
                var json = JsonConvert.SerializeObject(DownloadQueue, Formatting.Indented);
                File.WriteAllText(filePath, json);
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Ошибка сохранения очереди");
            }
        }

        public TorrentResult GetActiveDownload()
        {
            return DownloadQueue.FirstOrDefault(t => t.QueueStatus == "Downloading");
        }

        public async Task StartNextInQueueAsync()
        {
            await _queueLock.WaitAsync();
            try
            {
                RecalculateQueuePositions();

                // ПРИОРИТЕТ 1: Ищем игру со статусом "Paused" (была активна)
                var pausedGame = DownloadQueue
                    .FirstOrDefault(q => q.QueueStatus == "Paused");

                if (pausedGame != null && pausedGame.GameId.HasValue)
                {
                    logger.Info($"Найдена игра на паузе: {pausedGame.Name} — возобновляем");

                    pausedGame.QueueStatus = "Downloading";
                    SaveQueue();

                    var pausedId = await EnsureInEngineAsync(pausedGame);
                    await _downloads.ResumeAsync(pausedId);

                    var game = PlayniteApi.Database.Games.Get(pausedGame.GameId.Value);
                    if (game != null)
                    {
                        game.IsInstalling = true;
                        if (string.IsNullOrEmpty(pausedGame.GameName))
                        {
                            pausedGame.GameName = game.Name;
                            SaveQueue();
                        }
                        PlayniteApi.Database.Games.Update(game);
                    }

                    PlayniteApi.Notifications.Add(new NotificationMessage(
                        "HydraTorrent",
                        string.Format(ResourceProvider.GetString("LOC_HydraTorrent_ResumedDownload"), pausedGame.Name),
                        NotificationType.Info));

                    if (HydraHubView.CurrentInstance != null)
                    {
                        HydraHubView.CurrentInstance.RefreshQueueUI();
                    }

                    return;
                }

                // ПРИОРИТЕТ 2: Если нет paused, ищем следующую "Queued"
                var nextQueued = DownloadQueue
                    .Where(q => q.QueueStatus == "Queued")
                    .OrderBy(q => q.QueuePosition)
                    .FirstOrDefault();

                if (nextQueued == null)
                {
                    logger.Info("Очередь пуста, нечего запускать");
                    return;
                }

                if (!nextQueued.GameId.HasValue)
                {
                    logger.Warn($"Игра в очереди без GameId: {nextQueued.Name}");
                    return;
                }

                logger.Info($"Авто-старт из очереди: {nextQueued.Name} (позиция {nextQueued.QueuePosition})");

                nextQueued.QueueStatus = "Downloading";
                RecalculateQueuePositions();
                SaveQueue();

                var nextId = await EnsureInEngineAsync(nextQueued);
                await _downloads.ResumeAsync(nextId);

                var game2 = PlayniteApi.Database.Games.Get(nextQueued.GameId.Value);
                if (game2 != null)
                {
                    game2.IsInstalling = true;
                    if (string.IsNullOrEmpty(nextQueued.GameName))
                    {
                        nextQueued.GameName = game2.Name;
                        SaveQueue();
                    }
                    PlayniteApi.Database.Games.Update(game2);
                }

                PlayniteApi.Notifications.Add(new NotificationMessage(
                    "HydraTorrent",
                    string.Format(ResourceProvider.GetString("LOC_HydraTorrent_DownloadStarted"), nextQueued.Name),
                    NotificationType.Info));

                if (HydraHubView.CurrentInstance != null)
                {
                    HydraHubView.CurrentInstance.RefreshQueueUI();
                }
            }
            finally
            {
                _queueLock.Release();
            }
        }

        public void RecalculateQueuePositions()
        {
            int pos = 0;

            foreach (var item in DownloadQueue)
            {
                if (item.QueueStatus == "Downloading")
                {
                    item.QueuePosition = 0;
                }
                else if (item.QueueStatus == "Queued" || item.QueueStatus == "Paused")
                {
                    item.QueuePosition = ++pos;
                }
            }

            SaveQueue();
            logger.Info($"Пересчитаны позиции очереди: {DownloadQueue.Count} элементов");
        }

        // ────────────────────────────────────────────────────────────────
        // Установка игры
        // ────────────────────────────────────────────────────────────────

        public override IEnumerable<InstallController> GetInstallActions(GetInstallActionsArgs args)
        {
            if (args.Game.PluginId != Id) yield break;

            var torrentData = GetHydraData(args.Game);
            if (torrentData == null) yield break;

            if (torrentData.IsSteamBacked)
                yield return new SteamInstallController(args.Game, this, torrentData.SteamAppId.Value);
            else
                yield return new HydraInstallController(args.Game, this, torrentData);
        }

        public async void InstallGame(Game game, TorrentResult torrentData, Action<bool> onResult = null)
        {
            await _queueLock.WaitAsync();
            try
            {
                if (game == null || torrentData == null) return;

                var existingInQueue = DownloadQueue.FirstOrDefault(q => q.GameId == game.Id);
                if (existingInQueue != null)
                {
                    string statusText = existingInQueue.QueueStatus switch
                    {
                        "Downloading" => ResourceProvider.GetString("LOC_HydraTorrent_DuplicateWarning_Downloading"),
                        "Queued" => string.Format(ResourceProvider.GetString("LOC_HydraTorrent_DuplicateWarning_Queued"), existingInQueue.QueuePosition),
                        "Completed" => ResourceProvider.GetString("LOC_HydraTorrent_DuplicateWarning_Completed"),
                        _ => ResourceProvider.GetString("LOC_HydraTorrent_DuplicateWarning_Generic")
                    };

                    PlayniteApi.Dialogs.ShowMessage(statusText, ResourceProvider.GetString("LOC_HydraTorrent_Attention"));
                    logger.Warn($"Попытка добавить дубликат: {game.Name}");
                    return;
                }

                var activeDownload = GetActiveDownload();

                var option = ChooseDownloadOption(torrentData);
                if (option == null) return;

                var hash = DownloadManager.PredictId(option.Uris);
                if (string.IsNullOrEmpty(hash))
                {
                    PlayniteApi.Dialogs.ShowErrorMessage(
                        ResourceProvider.GetString("LOC_HydraTorrent_FailedExtractHash"),
                        ResourceProvider.GetString("LOC_HydraTorrent_Error"));
                    return;
                }

                torrentData.DownloadUris = option.Uris;
                torrentData.ChosenMethod = option.Method.ToString();
                torrentData.TorrentHash = hash;
                var completedMgr = Resolve<ICompletedManager>();
                var removedHashesMgr = completedMgr?.GetRemovedHashesManager();
                if (removedHashesMgr != null && removedHashesMgr.IsRemoved(hash))
                {
                    removedHashesMgr.RemoveRemovedHash(hash);
                    logger.Info($"Хеш очищен из RemovedHashesManager для повторной загрузки: {hash}");
                }
                torrentData.GameId = game.Id;
                torrentData.AddedToQueueAt = DateTime.Now;
                torrentData.GameName = game.Name;

                var qb = settings.Settings;
                string finalPath;
                if (option.Method == DownloadMethod.Steam)
                {
                    // Steam games go into a Steam library (Aurelia's default when none is set): no folder prompt.
                    finalPath = qb.SteamLibraryPath ?? "";
                }
                else
                {
                    finalPath = (qb.UseDefaultDownloadPath == false || string.IsNullOrEmpty(qb.DefaultDownloadPath))
                        ? ShowCustomInstallPathDialog(game.Name)
                        : qb.DefaultDownloadPath;

                    if (string.IsNullOrEmpty(finalPath))
                    {
                        logger.Warn($"Путь установки не выбран для: {game.Name}");
                        return;
                    }
                }

                torrentData.DownloadPath = finalPath;
                logger.Info($"[DEBUG] DownloadPath сохранён: {finalPath}");

                try
                {
                        bool shouldBePaused = activeDownload != null;

                        torrentData.TorrentHash = await _downloads.AddAsync(new DownloadRequest
                        {
                            Uris = option.Uris,
                            SavePath = finalPath,
                            DisplayName = game.Name,
                            StartPaused = shouldBePaused
                        });

                        if (shouldBePaused)
                        {
                            torrentData.QueueStatus = "Queued";
                            DownloadQueue.Add(torrentData);
                            RecalculateQueuePositions();
                            SaveQueue();
                            SaveHydraData(game, torrentData);
                            logger.Info($"[DEBUG] Очередь и данные сохранены");

                            int position = torrentData.QueuePosition;

                            PlayniteApi.Notifications.Add(new NotificationMessage(
                                "HydraTorrent",
                                string.Format(ResourceProvider.GetString("LOC_HydraTorrent_AddedToQueue"), game.Name, position),
                                NotificationType.Info));

                            logger.Info($"Добавлено в очередь: {game.Name} (позиция {position})");
                            _ = Task.Run(async () =>
                            {
                                await Task.Delay(500);
                                if (HydraHubView.CurrentInstance != null)
                                {
                                    HydraHubView.CurrentInstance.RefreshQueueUI();
                                }
                            });
                        }
                        else
                        {
                            torrentData.QueueStatus = "Downloading";
                            torrentData.QueuePosition = 0;
                            DownloadQueue.Add(torrentData);
                            SaveQueue();
                            SaveHydraData(game, torrentData);

                            PlayniteApi.Notifications.Add(new NotificationMessage(
                                "HydraTorrent",
                                string.Format(ResourceProvider.GetString("LOC_HydraTorrent_DownloadStarted"), game.Name),
                                NotificationType.Info));

                            logger.Info($"Начата загрузка: {game.Name}");
                            _ = Task.Run(async () =>
                            {
                                await Task.Delay(500);
                                if (HydraHubView.CurrentInstance != null)
                                {
                                    HydraHubView.CurrentInstance.RefreshQueueUI();
                                }
                            });
                        }

                        game.IsInstalling = true;
                        PlayniteApi.Database.Games.Update(game);
                        onResult?.Invoke(true);
                }
                catch (Exception ex)
                {
                    logger.Error(ex, "Download engine error");
                    PlayniteApi.Dialogs.ShowErrorMessage(
                        string.Format(ResourceProvider.GetString("LOC_HydraTorrent_DownloadError"), ex.Message),
                        ResourceProvider.GetString("LOC_HydraTorrent_Error"));
                    onResult?.Invoke(false);
                }
            }
            finally
            {
                _queueLock.Release();
            }
        }

        private string ShowCustomInstallPathDialog(string gameName)
        {
            var windowView = new DownloadPathWindow();
            var window = PlayniteApi.Dialogs.CreateWindow(new WindowCreationOptions { ShowMaximizeButton = false, ShowMinimizeButton = false });

            string titleTemplate = ResourceProvider.GetString("LOC_HydraTorrent_InstallTitle");
            window.Title = string.Format(titleTemplate, gameName);

            window.Content = windowView;
            window.SizeToContent = SizeToContent.WidthAndHeight;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            return (window.ShowDialog() == true) ? windowView.SelectedPath : null;
        }

        /// <summary>
        /// Picks the torrent or a direct-download hoster for a release, following the
        /// "preferred download method" setting and asking when there is a real choice.
        /// Returns null if the user cancels or nothing is downloadable.
        /// </summary>
        private DownloadOption ChooseDownloadOption(TorrentResult data)
        {
            var options = DownloadOption.FromUris(data.AllUris);
            if (options.Count == 0)
            {
                PlayniteApi.Dialogs.ShowErrorMessage(
                    ResourceProvider.GetString("LOC_HydraTorrent_NoSupportedLinks"),
                    ResourceProvider.GetString("LOC_HydraTorrent_Error"));
                return null;
            }

            if (options.Count == 1) return options[0];

            switch (settings.Settings.PreferredMethod)
            {
                case PreferredDownloadMethod.Torrent:
                    var torrent = options.FirstOrDefault(o => o.Method == DownloadMethod.Torrent);
                    if (torrent != null) return torrent;
                    break;
                case PreferredDownloadMethod.Direct:
                    var direct = options.FirstOrDefault(o => o.Method == DownloadMethod.Direct);
                    if (direct != null) return direct;
                    break;
            }

            var items = options.Select(o => new GenericItemOption(
                o.Label,
                o.Method == DownloadMethod.Torrent
                    ? ResourceProvider.GetString("LOC_HydraTorrent_OptionTorrentDesc")
                    : string.Join(Environment.NewLine, o.Uris.Take(3)) + (o.Uris.Count > 3 ? Environment.NewLine + "…" : "")))
                .ToList();

            var chosen = PlayniteApi.Dialogs.ChooseItemWithSearch(
                items,
                q => string.IsNullOrWhiteSpace(q)
                    ? items
                    : items.Where(i => i.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList(),
                null,
                string.Format(ResourceProvider.GetString("LOC_HydraTorrent_ChooseDownloadSource"), data.Name));

            return chosen == null ? null : options[items.IndexOf(chosen)];
        }

        /// <summary>
        /// Makes sure a queue item exists in the built-in engine (re-adding it, paused, if it was
        /// queued by an older version that used qBittorrent). Returns the engine id.
        /// </summary>
        public async Task<string> EnsureInEngineAsync(TorrentResult item)
        {
            await _downloads.WhenStarted;

            if (!string.IsNullOrEmpty(item.TorrentHash) && _downloads.Contains(item.TorrentHash))
                return item.TorrentHash;

            var uris = item.EffectiveDownloadUris;
            bool steam = uris.Count > 0 && SteamDownloader.IsSteamUri(uris[0]);   // an empty path = Aurelia's library
            if (uris.Count == 0 || (!steam && string.IsNullOrEmpty(item.DownloadPath)))
                return item.TorrentHash;

            try
            {
                var id = await _downloads.AddAsync(new DownloadRequest
                {
                    Uris = uris,
                    SavePath = item.DownloadPath,
                    DisplayName = item.GameName ?? item.Name,
                    StartPaused = true
                });

                if (!string.Equals(id, item.TorrentHash, StringComparison.OrdinalIgnoreCase))
                {
                    // Base32 magnets / qBittorrent-era hashes: switch everything to the engine id.
                    logger.Info($"Engine id for {item.Name}: {item.TorrentHash} → {id}");
                    item.TorrentHash = id;
                    SaveQueue();
                    if (item.GameId.HasValue)
                    {
                        var game = PlayniteApi.Database.Games.Get(item.GameId.Value);
                        var data = GetHydraData(game);
                        if (data != null)
                        {
                            data.TorrentHash = id;
                            SaveHydraData(game, data);
                        }
                    }
                }

                logger.Info($"Re-attached to engine: {item.Name} ({id})");
                return id;
            }
            catch (Exception ex)
            {
                logger.Error(ex, $"Could not add {item.Name} to the download engine");
                return item.TorrentHash;
            }
        }

        public void ApplyDownloadSettings()
        {
            var options = DownloadEngineOptions.From(settings.Settings);
            _ = Task.Run(async () =>
            {
                try { await _downloads.ApplyOptionsAsync(options); }
                catch (Exception ex) { logger.Error(ex, "Failed to apply download settings"); }
            });
        }

        private class HydraInstallController : InstallController
        {
            private readonly HydraTorrent _plugin;
            private readonly TorrentResult _torrentData;
            private System.Timers.Timer _watcherTimer;

            public HydraInstallController(Game game, HydraTorrent plugin, TorrentResult torrentData) : base(game)
            {
                _plugin = plugin;
                _torrentData = torrentData;
            }

    public override void Install(InstallActionArgs args)
    {
        if (!string.IsNullOrEmpty(_torrentData.DownloadPath) &&
            Directory.Exists(_torrentData.DownloadPath))
        {
            var setupPath = FindSetupExe(_torrentData.DownloadPath);
            if (setupPath != null)
            {
                StartSetupExe(setupPath);
                return;
            }
        }

        bool installCompleted = false;
        _plugin.InstallGame(Game, _torrentData, (success) =>
        {
            installCompleted = success;
            if (!success)
            {
                Game.IsInstalling = false;
                _plugin.PlayniteApi.Database.Games.Update(Game);
            }
        });

        _watcherTimer = new System.Timers.Timer(5000);
        _watcherTimer.Elapsed += WatcherTimer_Elapsed;
        _watcherTimer.Start();
    }

            private string FindSetupExe(string downloadPath)
            {
                try
                {
                    var rootSetup = Path.Combine(downloadPath, "setup.exe");
                    if (File.Exists(rootSetup))
                        return rootSetup;

                    foreach (var dir in Directory.GetDirectories(downloadPath))
                    {
                        var nestedSetup = Path.Combine(dir, "setup.exe");
                        if (File.Exists(nestedSetup))
                            return nestedSetup;
                    }
                }
                catch { }
                return null;
            }

            private void StartSetupExe(string setupPath)
            {
                try
                {
                    logger.Info($"Запуск setup.exe: {setupPath}");

                    Process.Start(new ProcessStartInfo
                    {
                        FileName = setupPath,
                        WorkingDirectory = Path.GetDirectoryName(setupPath),
                        UseShellExecute = true
                    });

                    Game.IsInstalling = true;
                    _plugin.PlayniteApi.Database.Games.Update(Game);

                    StartInstallationWatcher();
                }
                catch (Exception ex)
                {
                    logger.Error(ex, $"Ошибка запуска setup.exe: {setupPath}");
                }
            }

            private void StartInstallationWatcher()
            {
                _watcherTimer = new System.Timers.Timer(10000);
                _watcherTimer.Elapsed += (s, e) =>
                {
                    CheckInstallationComplete();
                };
                _watcherTimer.Start();
            }

            private void CheckInstallationComplete()
            {
                if (!string.IsNullOrEmpty(Game.InstallDirectory) &&
                    Directory.Exists(Game.InstallDirectory))
                {
                    var executables = Directory.GetFiles(Game.InstallDirectory, "*.exe", SearchOption.TopDirectoryOnly);
                    if (executables.Length > 0)
                    {
                        _watcherTimer?.Stop();
                        Game.IsInstalling = false;
                        Game.IsInstalled = true;
                        _plugin.PlayniteApi.Database.Games.Update(Game);
                        InvokeOnInstalled(new GameInstalledEventArgs());
                    }
                }
            }

            private void WatcherTimer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
            {
                CheckCompletion();
            }

            private void CheckCompletion()
            {
                if (HydraTorrent.LiveStatus.TryGetValue(Game.Id, out var status))
                {
                    if (status.Progress >= 100)
                    {
                        _watcherTimer.Stop();
                        InvokeOnInstalled(new GameInstalledEventArgs());
                    }
                }
            }

            public override void Dispose()
            {
                _watcherTimer?.Stop();
                _watcherTimer?.Dispose();
                base.Dispose();
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Theme Integration - Download Progress Button
        // ────────────────────────────────────────────────────────────────

        public override Control GetGameViewControl(GetGameViewControlArgs args)
        {
            if (args.Name == "DownloadProgressControl")
            {
                if (downloadProgressView == null)
                {
                    downloadProgressView = new Playnite_HydraTorrent.Views.DownloadProgressView(this);
                }
                return downloadProgressView;
            }
            return null;
        }

        // ────────────────────────────────────────────────────────────────
        // Sidebar и жизненный цикл
        // ────────────────────────────────────────────────────────────────

        public override IEnumerable<SidebarItem> GetSidebarItems()
        {
            yield return new SidebarItem
            {
                Title = ResourceProvider.GetString("LOC_HydraTorrent_HubTitle"),
                Type = SiderbarItemType.View,
                Icon = new TextBlock
                {
                    Text = "🐉",
                    FontSize = 22,
                    FontFamily = ResourceProvider.GetResource("FontIcoFont") as FontFamily
                                 ?? new FontFamily("Segoe UI Emoji")
                },
                Opened = () => new HydraHubView(PlayniteApi, this)
            };
        }

        public override void OnApplicationStarted(OnApplicationStartedEventArgs args)
        {
            var migrated = DataMigration.Migrate(GetPluginUserDataPath());
            if (migrated > 0)
            {
                logger.Info($"DataMigration: {migrated} file(s) migrated");
            }

            LoadQueue();

            _ = Task.Run(async () =>
            {
                try { await _downloads.StartAsync(); }
                catch (Exception ex) { logger.Error(ex, "Download engine failed to start"); }
            });

            _monitor.Start();

            _ = Resolve<ICompletedManager>();
            _ = Resolve<IStatisticsManager>();

            _ = Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                await Task.Delay(2000);
                try
                {
                    if (CloudflareBypassService.IsWebView2Available())
                    {
                        logger.Info($"WebView2 Runtime available: {CloudflareBypassService.GetWebView2Version()}");
                        await CloudflareBypassService.Instance.InitializeAsync();
                        logger.Info("CloudflareBypassService initialized");
                    }
                    else
                    {
                        logger.Warn("WebView2 Runtime not found. Cloudflare bypass will not be available.");
                    }
                }
                catch (Exception ex)
                {
                    logger.Error(ex, "Failed to initialize WebView2");
                }
            });

            _ = RestoreQueueStateAsync();
        }

        public async Task RestoreQueueStateAsync()
        {
            await _downloads.WhenStarted;

            try
            {
                var client = _downloads;
                {
                    bool hasActiveDownload = false;

                    foreach (var item in DownloadQueue.ToList())
                    {
                        if (item.QueueStatus == "Completed") continue;

                        var id = await EnsureInEngineAsync(item);
                        if (string.IsNullOrEmpty(id)) continue;

                        var torrent = client.Get(id);
                        if (torrent == null) continue;

                        bool isPaused = torrent.IsPaused;
                        bool isComplete = torrent.IsComplete;

                        if (isComplete)
                        {
                            // Finished just before Playnite closed: the monitor runs post-processing
                            // for "Downloading" items, so just leave it to that.
                            logger.Info($"Восстановление: обнаружена завершённая загрузка {item.Name}");
                            if (item.QueueStatus == "Downloading") hasActiveDownload = true;
                            continue;
                        }

                        if (item.QueueStatus == "Downloading")
                        {
                            if (isPaused)
                            {
                                logger.Info($"Восстановление: возобновляем прерванную загрузку {item.Name}");
                                await client.ResumeAsync(item.TorrentHash);
                                hasActiveDownload = true;
                            }
                            else
                            {
                                hasActiveDownload = true;
                            }
                        }
                        else if (item.QueueStatus == "Queued" && !isPaused)
                        {
                            await client.PauseAsync(item.TorrentHash);
                            logger.Info($"Восстановление: поставлен на паузу {item.Name}");
                        }
                    }

                    if (!hasActiveDownload)
                    {
                        var nextQueued = DownloadQueue
                            .Where(q => q.QueueStatus == "Queued")
                            .OrderBy(q => q.QueuePosition)
                            .FirstOrDefault();

                        if (nextQueued != null)
                        {
                            logger.Info($"Восстановление: авто-старт следующей загрузки {nextQueued.Name}");
                            nextQueued.QueueStatus = "Downloading";
                            RecalculateQueuePositions();
                            SaveQueue();
                            await client.ResumeAsync(nextQueued.TorrentHash);

                            if (nextQueued.GameId.HasValue)
                            {
                                var game = PlayniteApi.Database.Games.Get(nextQueued.GameId.Value);
                                if (game != null)
                                {
                                    game.IsInstalling = true;
                                    PlayniteApi.Database.Games.Update(game);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Ошибка восстановления состояния очереди");
            }
        }

        public override IEnumerable<GameMetadata> GetGames(LibraryGetGamesArgs args)
        {
            return new List<GameMetadata>();
        }

        public override ISettings GetSettings(bool firstRunSettings)
        {
            return settings;
        }

        public override UserControl GetSettingsView(bool firstRunSettings)
        {
            return new HydraTorrentSettingsView(settings);
        }

        public override void OnApplicationStopped(OnApplicationStoppedEventArgs args)
        {
            _monitor?.Stop();
            try
            {
                // Stopping cleanly writes fast-resume data and the download registries.
                Task.Run(() => _downloads.StopAsync()).Wait(TimeSpan.FromSeconds(20));
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Error stopping download engine");
            }
        }

        public override void Dispose()
        {
            _monitor?.Dispose();
            _downloads?.Dispose();
            base.Dispose();
        }

        public HydraTorrentSettingsViewModel GetSettings()
        {
            return settings;
        }

        public ScraperService GetScraperService()
        {
            return _scraperService;
        }

        public void PauseDownload(Guid gameId)
        {
            var queueItem = DownloadQueue.FirstOrDefault(q => q.GameId == gameId);
            if (queueItem == null) return;

            queueItem.QueueStatus = "Paused";
            SaveQueue();

            var id = queueItem.TorrentHash;
            _ = Task.Run(async () =>
            {
                try { await _downloads.PauseAsync(id); }
                catch (Exception ex) { logger.Error(ex, "[PauseDownload] Failed"); }
            });
        }

        public void ResumeDownload(Guid gameId)
        {
            var queueItem = DownloadQueue.FirstOrDefault(q => q.GameId == gameId);
            if (queueItem == null) return;

            queueItem.QueueStatus = "Downloading";
            SaveQueue();

            _ = Task.Run(async () =>
            {
                try
                {
                    var id = await EnsureInEngineAsync(queueItem);
                    await _downloads.ResumeAsync(id);
                }
                catch (Exception ex) { logger.Error(ex, "[ResumeDownload] Failed"); }
            });
        }
    }
}
