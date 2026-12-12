using HydraTorrent.Models;
using HydraTorrent.Scrapers;
using HydraTorrent.Services;
using Playnite.SDK;
using Playnite.SDK.Models;
using HydraTorrent.Services.Downloads;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace HydraTorrent.Views
{
    public partial class HydraHubView : UserControl, INotifyPropertyChanged
    {
        private readonly IPlayniteAPI PlayniteApi;
        private readonly HydraTorrent _plugin;
        private readonly ScraperService _scraperService;
        private CatalogueView catalogueView;

        private DispatcherTimer _uiRefreshTimer;
        private long _maxSpeedSeen = 0;
        private long _maxUploadSpeedSeen = 0;
        private bool _maxSpeedIsInKbps = false;
        private bool _maxUploadSpeedIsInKbps = false;
        private Guid _activeGameId = Guid.Empty;
        private string _currentTorrentHash = null;
        private bool _isPaused = false;
        private Guid _lastActiveGameId = Guid.Empty;

        private readonly Queue<long> _speedHistory = new Queue<long>();
        private long _graphMaxSpeed = 1;
        private readonly Queue<long> _uploadHistory = new Queue<long>();
        private long _uploadMaxSpeed = 1;

        private readonly LruCache<Guid, BitmapImage> _coverCache = new LruCache<Guid, BitmapImage>(50);

        private List<TorrentResult> _allResults = new List<TorrentResult>();
        private List<TorrentResult> _filteredResults = new List<TorrentResult>();
        private int _currentPage = 1;
        private const int _itemsPerPage = 10;

        private GamePreviewInfo _currentPreviewInfo = null;
        private BitmapImage _currentPreviewCover = null;

        private GameSearchSuggestionsService _suggestionsService;
        private DispatcherTimer _debounceTimer;
        private CancellationTokenSource _debounceCts;
        private bool _isSelectingSuggestion = false;
        private bool _suppressSuggestions = false;

        private string _sortByColumn = null;
        private bool _sortAscending = false;

        private CompletedManager _completedManager;
        private StatisticsManager _statisticsManager;

        public static HydraHubView CurrentInstance { get; private set; }

        // ────────────────────────────────────────────────────────────────
        // Фильтры источников
        // ────────────────────────────────────────────────────────────────

        public ObservableCollection<SourceFilterItem> FilterSources { get; set; } = new ObservableCollection<SourceFilterItem>();

        private bool _isAllSourcesSelected = true;
        public bool IsAllSourcesSelected
        {
            get => _isAllSourcesSelected;
            set
            {
                if (_isAllSourcesSelected != value)
                {
                    _isAllSourcesSelected = value;
                    OnPropertyChanged();
                    UpdateSourceButtonText();
                    ApplyLocalFilters();
                }
            }
        }

        private string _sourceButtonText = ResourceProvider.GetString("LOC_HydraTorrent_AllSources");
        public string SourceButtonText
        {
            get => _sourceButtonText;
            set { _sourceButtonText = value; OnPropertyChanged(); }
        }

        public HydraHubView(IPlayniteAPI api, HydraTorrent plugin)
        {
            InitializeComponent();
            CurrentInstance = this;

            PlayniteApi = api;
            _plugin = plugin;
            _scraperService = plugin.GetScraperService();

            var settings = _plugin.GetSettings().Settings;
            btnRegex.IsChecked = settings.SearchUseRegex;
            chkLatestOnly.IsChecked = settings.LatestVersionOnly;

            if (settings.Sources != null)
            {
                foreach (var source in settings.Sources)
                {
                    var item = new SourceFilterItem { Name = source.Name, IsSelected = true };
                    item.PropertyChanged += (s, e) =>
                    {
                        if (e.PropertyName == nameof(SourceFilterItem.IsSelected))
                        {
                            UpdateSourceButtonText();
                            ApplyLocalFilters();
                        }
                    };
                    FilterSources.Add(item);
                }
            }

            DataContext = this;
            catalogueView = new CatalogueView();
            if (_plugin.IsSteamBackendReady)
                catalogueView.Initialize(_scraperService, OpenInSearch, InstallFromCatalogueAsync,
                    () => _plugin.GetOwnedSteamLibraryAsync());
            else
                catalogueView.Initialize(_scraperService, OpenInSearch);
            catalogueHost.Content = catalogueView;
            InitDownloadManager();
            UpdateQueueUI();
            UpdateDownloadUI(null, null);
            InitCompletedAndStatistics();
            InitSearchSuggestions();
        }

        private void InitSearchSuggestions()
        {
            _suggestionsService = new GameSearchSuggestionsService();

            _debounceTimer = new DispatcherTimer();
            _debounceTimer.Interval = TimeSpan.FromMilliseconds(200);
            _debounceTimer.Tick += DebounceTimer_Tick;

            // Предзагрузка токена IGDB в фоне
            _ = _suggestionsService.PreloadTokenAsync();
        }

        private void DebounceTimer_Tick(object sender, EventArgs e)
        {
            _debounceTimer.Stop();
            _ = FetchSuggestionsAsync();
        }

        private async Task FetchSuggestionsAsync()
        {
            if (_suggestionsService == null) return;

            _debounceCts?.Cancel();
            _debounceCts = new CancellationTokenSource();
            var token = _debounceCts.Token;

            var query = txtSearch.Text.Trim();
            if (query.Length < 2)
            {
                SuggestionsPopup.IsOpen = false;
                lstSuggestions.ItemsSource = null;
                return;
            }

            var suggestions = await _suggestionsService.GetSuggestionsAsync(query);
            if (token.IsCancellationRequested) return;

            // Обновляем содержимое БЕЗ закрытия/открытия попапа
            lstSuggestions.ItemsSource = suggestions;
            lstSuggestions.SelectedIndex = -1;

            // Открываем попап только если он закрыт И есть результаты
            if (suggestions.Any() && !SuggestionsPopup.IsOpen)
            {
                SuggestionsPopup.IsOpen = true;
            }
            // Закрываем только если нет результатов
            else if (!suggestions.Any())
            {
                SuggestionsPopup.IsOpen = false;
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Таймер обновления UI загрузок
        // ────────────────────────────────────────────────────────────────

        private void InitDownloadManager()
        {
            _uiRefreshTimer = new DispatcherTimer();
            _uiRefreshTimer.Interval = TimeSpan.FromSeconds(1);
            _uiRefreshTimer.Tick += UIUpdateTimer_Tick;
            _uiRefreshTimer.Start();
        }

        private void InitCompletedAndStatistics()
        {
            try
            {
                // Получаем менеджеры из плагина
                var monitorField = _plugin.GetType().GetField("_monitor",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

                if (monitorField != null)
                {
                    var monitor = monitorField.GetValue(_plugin) as TorrentMonitor;
                    if (monitor != null)
                    {
                        _completedManager = monitor.GetCompletedManager();
                    }
                }

                // Создаём StatisticsManager
                if (_completedManager != null)
                {
                    _statisticsManager = new StatisticsManager(
                        _plugin.GetPluginUserDataPath(),
                        _completedManager);
                    _statisticsManager.Load();
                }

                // Инициализируем UI
                UpdateCompletedUI();
                UpdateStatisticsUI();
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Error(ex, "Ошибка инициализации Completed/Statistics");
            }
        }

        public void UpdateCompletedUI()
        {
            if (_completedManager == null)
            {
                HydraTorrent.logger.Info("[Completed] _completedManager is null");
                return;
            }

            HydraTorrent.logger.Info("[Completed] UpdateCompletedUI called");

            Dispatcher.Invoke(() =>
            {
                var items = _completedManager.CompletedItems
                    .OrderByDescending(c => c.CompletedAt)
                    .ToList();

                HydraTorrent.logger.Info($"[Completed] Items count: {items.Count}");

                if (lstCompleted != null)
                {
                    lstCompleted.ItemsSource = items;
                }

                if (txtCompletedEmpty != null)
                {
                    txtCompletedEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                }

                if (items.Count > 0)
                {
                    LoadCompletedCoversWithRetry(items, 0);
                }
            });
        }

        private async void LoadCompletedCoversWithRetry(List<TorrentResult> items, int attempt)
        {
            if (attempt >= 3 || lstCompleted == null)
            {
                HydraTorrent.logger.Info($"[Completed] Прерывание: attempt={attempt}, lstCompleted={lstCompleted == null}");
                return;
            }

            await Task.Delay(150 * (attempt + 1));

            _ = Dispatcher.InvokeAsync(() =>
            {
                int loadedCount = 0;
                int nullContainers = 0;
                int nullImages = 0;

                foreach (var item in items)
                {
                    if (!item.GameId.HasValue) continue;

                    var container = lstCompleted.ItemContainerGenerator.ContainerFromItem(item) as ContentPresenter;
                    if (container == null)
                    {
                        nullContainers++;
                        continue;
                    }

                    var imgControl = FindVisualChild<Image>(container);
                    if (imgControl == null)
                    {
                        nullImages++;
                        continue;
                    }

                    if (imgControl.Source == null)
                    {
                        LoadQueueItemCover(imgControl, item.GameId.Value);
                        loadedCount++;
                    }
                }

                HydraTorrent.logger.Info($"[Completed] Попытка {attempt}: loaded={loadedCount}, nullContainers={nullContainers}, nullImages={nullImages}");

                // Повторная попытка если не все загрузились
                var stillEmpty = items.Any(i =>
                {
                    if (!i.GameId.HasValue) return false;
                    var c = lstCompleted.ItemContainerGenerator.ContainerFromItem(i) as ContentPresenter;
                    if (c == null) return true;
                    var img = FindVisualChild<Image>(c);
                    return img?.Source == null;
                });

                if (stillEmpty && attempt < 2)
                {
                    LoadCompletedCoversWithRetry(items, attempt + 1);
                }
            }, DispatcherPriority.Loaded);
        }

        // ────────────────────────────────────────────────────────────────
        // 4. COMPLETED - ОБРАБОТЧИКИ КНОПОК
        // ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Обработчик кнопки "Открыть папку" для завершённой загрузки
        /// </summary>
        private void BtnOpenCompletedFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is TorrentResult item)
            {
                var path = item.DownloadPath;

                // Для репаков - открываем папку с setup.exe
                if (!string.IsNullOrEmpty(item.ExecutablePath) && System.IO.File.Exists(item.ExecutablePath))
                {
                    path = System.IO.Path.GetDirectoryName(item.ExecutablePath);
                }

                if (!string.IsNullOrEmpty(path) && System.IO.Directory.Exists(path))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = path,
                        UseShellExecute = true,
                        Verb = "open"
                    });
                }
                else
                {
                    PlayniteApi.Dialogs.ShowMessage(
                        ResourceProvider.GetString("LOC_HydraTorrent_FolderNotFound"),
                        ResourceProvider.GetString("LOC_HydraTorrent_Attention"));
                }
            }
        }

        private async void BtnQueueDelete_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.DataContext is TorrentResult item && item.GameId.HasValue)
            {
                var game = PlayniteApi.Database.Games.Get(item.GameId.Value);
                var torrentData = _plugin.GetHydraData(game);

                if (PlayniteApi.Dialogs.ShowMessage(
                    string.Format(ResourceProvider.GetString("LOC_HydraTorrent_ConfirmDeleteTorrent"), item.GameName),
                    ResourceProvider.GetString("LOC_HydraTorrent_Attention"),
                    MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                {
                    // Удаляем из очереди
                    var queueItem = _plugin.DownloadQueue.FirstOrDefault(q => q.GameId == item.GameId);
                    if (queueItem != null)
                    {
                        _plugin.DownloadQueue.Remove(queueItem);
                        _plugin.SaveQueue();
                        _plugin.RecalculateQueuePositions();
                        HydraTorrent.logger.Info($"Удалено из очереди: {item.GameName}");
                    }

                    // ✅ ДОБАВИТЬ: Очищаем LiveStatus
                    HydraTorrent.LiveStatus.Remove(item.GameId.Value);

                    // ✅ ДОБАВИТЬ: Добавляем хеш в RemovedHashesManager
                    if (!string.IsNullOrEmpty(item.TorrentHash))
                    {
                        var removedHashesMgr = _plugin.GetCompletedManager()?.GetRemovedHashesManager();
                        if (removedHashesMgr != null)
                        {
                            removedHashesMgr.AddRemovedHash(item.TorrentHash);
                        }
                    }

                    // Удаляем загрузку из движка (файлы сохраняются)
                    var hashToRemove = torrentData?.TorrentHash ?? item.TorrentHash;
                    if (!string.IsNullOrEmpty(hashToRemove))
                    {
                        try
                        {
                            await _plugin.Downloads.RemoveAsync(hashToRemove, deleteFiles: false);
                        }
                        catch (Exception ex)
                        {
                            HydraTorrent.logger.Error(ex, $"Ошибка удаления торрента {hashToRemove}");
                        }
                    }

                    // JSON файл НЕ удаляем - чтобы можно было скачать игру повторно

                    // Обновляем UI
                    UpdateQueueUI();
                }
            }
        }

        /// <summary>
        /// Обработчик кнопки удаления одной игры из списка завершённых (крестик).
        /// Удаляет торрент из qBittorrent, сохраняет файлы и статистику.
        /// </summary>
        private async void BtnRemoveCompleted_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is TorrentResult item && item.GameId.HasValue)
            {
                // Показываем диалог подтверждения
                var result = PlayniteApi.Dialogs.ShowMessage(
                    string.Format(ResourceProvider.GetString("LOC_HydraTorrent_ConfirmRemoveCompleted"), item.Name),
                    ResourceProvider.GetString("LOC_HydraTorrent_RemoveFromList"),
                    MessageBoxButton.YesNo);

                if (result != MessageBoxResult.Yes)
                    return;

                // Получаем хеш торрента
                var hash = item.TorrentHash;

                // Удаляем из CompletedManager с трекингом хеша
                if (_completedManager != null)
                {
                    _completedManager.RemoveFromCompletedWithTracking(item.GameId.Value);
                }

                // Удаляем торрент из qBittorrent (файлы сохраняются)
                if (!string.IsNullOrEmpty(hash))
                {
                    try
                    {
                        var monitor = _plugin.Monitor;
                        if (monitor != null)
                        {
                            await monitor.RemoveTorrentFromClientAsync(hash);
                            HydraTorrent.logger.Info($"Торрент удалён из клиента: {item.Name}");
                        }
                    }
                    catch (Exception ex)
                    {
                        HydraTorrent.logger.Error(ex, $"Ошибка удаления торрента из клиента: {item.Name}");
                    }
                }

                // Обновляем UI
                UpdateCompletedUI();
                UpdateStatisticsUI();
            }
        }

        /// <summary>
        /// Обработчик кнопки "Очистить список" - удаляет все завершённые загрузки.
        /// Удаляет все торренты из qBittorrent, сохраняет файлы и статистику.
        /// </summary>
        private async void BtnClearCompleted_Click(object sender, RoutedEventArgs e)
        {
            // Показываем диалог подтверждения
            var result = PlayniteApi.Dialogs.ShowMessage(
                ResourceProvider.GetString("LOC_HydraTorrent_ConfirmClearCompleted"),
                ResourceProvider.GetString("LOC_HydraTorrent_ClearCompletedList"),
                MessageBoxButton.YesNo);

            if (result != MessageBoxResult.Yes)
                return;

            if (_completedManager == null) return;

            // Получаем все хеши для удаления
            var hashes = _completedManager.ClearAllWithTracking();

            // Удаляем все торренты из qBittorrent (файлы сохраняются)
            if (hashes.Any())
            {
                try
                {
                    var monitor = _plugin.Monitor;
                    if (monitor != null)
                    {
                        int removed = await monitor.RemoveTorrentsFromClientAsync(hashes);
                        HydraTorrent.logger.Info($"Удалено {removed} торрентов из клиента при очистке списка");
                    }
                }
                catch (Exception ex)
                {
                    HydraTorrent.logger.Error(ex, "Ошибка удаления торрентов при очистке списка");
                }
            }

            // Обновляем UI
            UpdateCompletedUI();
            UpdateStatisticsUI();
        }

        public void UpdateStatisticsUI()
        {
            if (_statisticsManager == null) return;

            _statisticsManager.Load();

            Dispatcher.Invoke(() =>
            {
                var stats = _statisticsManager.Statistics;

                // Карточки
                if (txtStatsTotalDownloads != null)
                    txtStatsTotalDownloads.Text = stats.TotalDownloads.ToString();

                if (txtStatsTotalSize != null)
                    txtStatsTotalSize.Text = _statisticsManager.GetFormattedTotalSize();

                if (txtStatsTotalTime != null)
                    txtStatsTotalTime.Text = _statisticsManager.GetFormattedDuration();

                if (txtStatsAvgSpeed != null)
                    txtStatsAvgSpeed.Text = _statisticsManager.GetFormattedAverageSpeed();

                // Типы игр
                if (txtStatsPortables != null)
                    txtStatsPortables.Text = stats.PortableCount.ToString();

                if (txtStatsRepacks != null)
                    txtStatsRepacks.Text = stats.RepackCount.ToString();

                // Дополнительная статистика
                if (txtStatsTotalUploaded != null)
                    txtStatsTotalUploaded.Text = _statisticsManager.GetFormattedTotalUploaded();

                if (txtStatsOverallRatio != null)
                    txtStatsOverallRatio.Text = _statisticsManager.GetOverallRatio().ToString("F2");

                // Топ игры
                var topGames = _statisticsManager.GetTopGamesBySize(5);
                if (lstTopGames != null)
                {
                    if (topGames.Count > 0)
                    {
                        var rankedGames = topGames.Select((g, i) => new
                        {
                            Rank = i + 1,
                            GameName = g.GameName ?? g.TorrentName,  // ✅ Используем GameName или TorrentName
                            Size = StatisticsManager.FormatBytes(g.SizeBytes)  // ✅ Размер из TopGameRecord
                        }).ToList();

                        lstTopGames.ItemsSource = rankedGames;
                    }
                    else
                    {
                        lstTopGames.ItemsSource = null;
                    }

                    if (txtNoTopGames != null)
                        txtNoTopGames.Visibility = topGames.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                }

                if (txtNoTopGames != null)
                    txtNoTopGames.Visibility = topGames.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

                // Обновляем пропорции прогресс-бара
                UpdateTypeBar(stats.PortableCount, stats.RepackCount);
            });
        }

        private void UpdateTypeBar(int portables, int repacks)
        {
            int total = portables + repacks;
            if (total == 0) return;

            double portableRatio = (double)portables / total;
            double repackRatio = (double)repacks / total;

            // Можно анимировать или просто установить
            if (colPortable != null && colRepack != null)
            {
                colPortable.Width = new GridLength(portableRatio, GridUnitType.Star);
                colRepack.Width = new GridLength(repackRatio, GridUnitType.Star);
            }
        }

        private void BtnResetStats_Click(object sender, RoutedEventArgs e)
        {
            if (PlayniteApi.Dialogs.ShowMessage(
                ResourceProvider.GetString("LOC_HydraTorrent_StatsConfirmReset"),
                ResourceProvider.GetString("LOC_HydraTorrent_Attention"),
                MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            {
                _statisticsManager?.Reset();
                UpdateStatisticsUI();
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Обработка переключения вкладок Queue/Completed
        // ────────────────────────────────────────────────────────────────

        private void QueueTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.Source is TabControl tabControl)
            {
                var selectedTab = tabControl.SelectedItem as TabItem;

                if (selectedTab == null) return;

                HydraTorrent.logger.Debug($"[Tab] Переключение на: {selectedTab.Name}");

                if (selectedTab == tabCompleted)
                {
                    HydraTorrent.logger.Debug("[Tab] Обновление CompletedUI");
                    UpdateCompletedUI();
                }
                else if (selectedTab == tabQueue)
                {
                    UpdateQueueUI();
                }
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Обработка переключения главных вкладок
        // ────────────────────────────────────────────────────────────────

        private void MainTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.Source is TabControl tabControl)
            {
                var selectedTab = tabControl.SelectedItem as TabItem;
                if (selectedTab == null) return;

                if (selectedTab == tabCatalogue)
                {
                    catalogueView.EnsureLoaded();
                }

                // Переключение на вкладку "Статистика"
                if (selectedTab == tabStatistics)
                {
                    _statisticsManager?.Load();  // <-- ДОБАВИТЬ ЭТУ СТРОКУ!
                    UpdateStatisticsUI();
                }
                
                // Переключение на вкладку "Завершённые"
                if (selectedTab == tabCompleted)
                {
                    UpdateCompletedUI();
                }
            }
        }

        private void UIUpdateTimer_Tick(object sender, EventArgs e)
        {
            // ────────────────────────────────────────────────────────────────
            // ✅ ДИНАМИЧЕСКАЯ ОПТИМИЗАЦИЯ: Изменяем интервал в зависимости от активности
            // ────────────────────────────────────────────────────────────────
            var hasActiveDownloads = _plugin.DownloadQueue.Any(q => q.QueueStatus == "Downloading");
            
            if (hasActiveDownloads)
            {
                // Есть активные загрузки - обновляем каждую секунду
                if (_uiRefreshTimer.Interval != TimeSpan.FromSeconds(1))
                {
                    _uiRefreshTimer.Interval = TimeSpan.FromSeconds(1);
                }
            }
            else
            {
                // Нет активных загрузок - замедляем до 5 секунд
                if (_uiRefreshTimer.Interval != TimeSpan.FromSeconds(5))
                {
                    _uiRefreshTimer.Interval = TimeSpan.FromSeconds(5);
                }
            }

            // ────────────────────────────────────────────────────────────────
            // ✅ ПРОВЕРКА: Актуальна ли ещё запомненная игра?
            // ────────────────────────────────────────────────────────────────
            if (_lastActiveGameId != Guid.Empty)
            {
                // Проверяем, всё ещё ли эта игра в статусе Downloading или Paused
                var queueItem = _plugin.DownloadQueue.FirstOrDefault(q => q.GameId == _lastActiveGameId);

                // ✅ ИГРА УДАЛЕНА ИЛИ ЗАВЕРШЕНА — сбрасываем запомненную
                if (queueItem == null || queueItem.QueueStatus == "Completed")
                {
                    _lastActiveGameId = Guid.Empty;
                    _activeGameId = Guid.Empty;
                    _currentTorrentHash = null;
                    // ✅ НЕ возвращаем здесь! Даём коду ниже найти новую активную игру
                }
                // ✅ ИГРА ВСЁ ЕЩЁ АКТИВНА — продолжаем показывать её
                else if (queueItem.QueueStatus == "Downloading" || queueItem.QueueStatus == "Paused")
                {
                    var lastActiveStatus = HydraTorrent.LiveStatus.TryGetValue(_lastActiveGameId, out var s) ? s : null;
                    if (lastActiveStatus != null)
                    {
                        var game = PlayniteApi.Database.Games.Get(_lastActiveGameId);
                        if (game != null)
                        {
                            UpdateDownloadUI(game, lastActiveStatus);
                            UpdatePauseButtonState();
                            DrawSpeedGraph();
                            return; // ✅ Возвращаем только если игра действительно существует
                        }
                    }
                    // ✅ Если статус есть но игры нет — сбрасываем и идём дальше
                    _lastActiveGameId = Guid.Empty;
                    _activeGameId = Guid.Empty;
                }
                // ✅ ИГРА В ОЧЕРЕДИ НО НЕ АКТИВНА — сбрасываем
                else
                {
                    _lastActiveGameId = Guid.Empty;
                }
            }

            // ────────────────────────────────────────────────────────────────
            // ✅ ПРИОРИТЕТ 2: Ищем активную загрузку из ОЧЕРЕДИ
            // ────────────────────────────────────────────────────────────────
            var activeFromQueue = _plugin.DownloadQueue
                .FirstOrDefault(q => q.QueueStatus == "Downloading");

            Guid targetGameId = Guid.Empty;

            if (activeFromQueue != null && activeFromQueue.GameId.HasValue)
            {
                targetGameId = activeFromQueue.GameId.Value;

                // ✅ Если новая активная игра — запоминаем её
                if (_lastActiveGameId != targetGameId)
                {
                    _lastActiveGameId = targetGameId;
                }
            }
            else
            {
                // ────────────────────────────────────────────────────────────────
                // ✅ ПРИОРИТЕТ 3: Если нет активных, ищем паузу из ОЧЕРЕДИ
                // ────────────────────────────────────────────────────────────────
                var pausedFromQueue = _plugin.DownloadQueue
                    .Where(q => q.QueueStatus == "Paused")
                    .OrderBy(q => q.QueuePosition)
                    .FirstOrDefault();

                if (pausedFromQueue != null && pausedFromQueue.GameId.HasValue)
                {
                    targetGameId = pausedFromQueue.GameId.Value;
                }
                else
                {
                    // ────────────────────────────────────────────────────────────────
                    // ✅ ПРИОРИТЕТ 4: Если ничего нет в очереди, смотрим LiveStatus
                    // ────────────────────────────────────────────────────────────────
                    var activeDownload = HydraTorrent.LiveStatus
                        .Where(x => !x.Value.IsPaused)
                        .OrderByDescending(x => x.Value.DownloadSpeed)
                        .FirstOrDefault();

                    if (activeDownload.Key != Guid.Empty)
                    {
                        targetGameId = activeDownload.Key;
                        _lastActiveGameId = targetGameId;
                    }
                    else
                    {
                        var pausedDownload = HydraTorrent.LiveStatus
                            .Where(x => x.Value.IsPaused)
                            .OrderBy(x => x.Key)
                            .FirstOrDefault();

                        if (pausedDownload.Key != Guid.Empty)
                        {
                            targetGameId = pausedDownload.Key;
                        }
                    }
                }
            }

            // ────────────────────────────────────────────────────────────────
            // ✅ Обновляем UI только если нашли игру
            // ────────────────────────────────────────────────────────────────
            if (targetGameId != Guid.Empty)
            {
                if (_activeGameId != targetGameId)
                {
                    _activeGameId = targetGameId;
                    _currentTorrentHash = _plugin.GetHydraData(
                        PlayniteApi.Database.Games.Get(_activeGameId))?.TorrentHash;
                    _speedHistory.Clear();
                    _uploadHistory.Clear();
                    _graphMaxSpeed = 1;
                    _uploadMaxSpeed = 1;
                    _maxSpeedSeen = 0;
                    _maxUploadSpeedSeen = 0;
                }

                var status = HydraTorrent.LiveStatus.TryGetValue(_activeGameId, out var s) ? s : null;
                var game = PlayniteApi.Database.Games.Get(_activeGameId);

                if (game != null)
                {
                    UpdateDownloadUI(game, status);
                    UpdatePauseButtonState();
                    DrawSpeedGraph();
                }
            }
            else
            {
                if (_activeGameId != Guid.Empty)
                {
                    _lastActiveGameId = Guid.Empty;
                    _activeGameId = Guid.Empty;
                    _currentTorrentHash = null;
                    _speedHistory.Clear();
                    _uploadHistory.Clear();
                    _graphMaxSpeed = 1;
                    _uploadMaxSpeed = 1;
                    _maxSpeedSeen = 0;
                    _maxUploadSpeedSeen = 0;                    
                }

                UpdateDownloadUI(null, null);
                DrawSpeedGraph();
            }
        }

        public void UpdateDownloadUI(Game game, HydraTorrent.TorrentStatusInfo status)
        {
            // ✅ УБРАНО: Dispatcher.Invoke (таймер уже в UI потоке)

            // Всегда обновляем фон (даже при очистке)
            UpdateGameBackground(game);

            if (status == null || game == null)
            {
                // Полная очистка UI после удаления или отсутствия загрузки
                txtCurrentGameName.Text = "";

                // ✅ СКРЫВАЕМ КОНТЕЙНЕРЫ СКОРОСТЕЙ
                if (pnlDownloadSpeed != null)
                    pnlDownloadSpeed.Visibility = Visibility.Hidden;
                if (pnlDownloadMaxSpeed != null)
                    pnlDownloadMaxSpeed.Visibility = Visibility.Hidden;
                if (pnlUploadSpeed != null)
                    pnlUploadSpeed.Visibility = Visibility.Hidden;
                if (pnlUploadMaxSpeed != null)
                    pnlUploadMaxSpeed.Visibility = Visibility.Hidden;

                // ✅ СКРЫВАЕМ ПРОГРЕСС БАР И ИНФОРМАЦИЮ
                if (pnlProgressInfo != null)
                    pnlProgressInfo.Visibility = Visibility.Hidden;
                if (pbDownload != null)
                    pbDownload.Visibility = Visibility.Hidden;
                if (lblDownloadedAmount != null)
                    lblDownloadedAmount.Visibility = Visibility.Hidden;
                if (lblETA != null)
                    lblETA.Visibility = Visibility.Hidden;

                // ✅ СКРЫВАЕМ СИДЫ/ПИРЫ
                if (pnlSeedsPeers != null)
                    pnlSeedsPeers.Visibility = Visibility.Hidden;
                if (pnlPeers != null)
                    pnlPeers.Visibility = Visibility.Hidden;
                if (lblSeeds != null)
                    lblSeeds.Visibility = Visibility.Hidden;
                if (lblPeers != null)
                    lblPeers.Visibility = Visibility.Hidden;

                // ✅ СКРЫВАЕМ ГРАФИКИ СКОРОСТИ
                if (DownloadGraphCanvas != null)
                    DownloadGraphCanvas.Visibility = Visibility.Collapsed;
                if (UploadGraphCanvas != null)
                    UploadGraphCanvas.Visibility = Visibility.Collapsed;
                if (lblLoadingStatus != null)
                {
                    lblLoadingStatus.Visibility = Visibility.Hidden;
                }
                btnPauseResume.Visibility = Visibility.Hidden;
                btnSettings.Visibility = Visibility.Hidden;                
                _maxSpeedSeen = 0;
                return;
            }
            
            // Обычное обновление при наличии статуса
            txtCurrentGameName.Text = game.Name?.ToUpper() ?? "";

            txtCurrentGameName.Visibility = Visibility.Visible;  // ✅ ПОКАЗАТЬ!

            // ✅ ПОКАЗЫВАЕМ КОНТЕЙНЕРЫ СКОРОСТЕЙ
            if (pnlDownloadSpeed != null)
                pnlDownloadSpeed.Visibility = Visibility.Visible;
            if (pnlDownloadMaxSpeed != null)
                pnlDownloadMaxSpeed.Visibility = Visibility.Visible;
            if (pnlUploadSpeed != null)
                pnlUploadSpeed.Visibility = Visibility.Visible;
            if (pnlUploadMaxSpeed != null)
                pnlUploadMaxSpeed.Visibility = Visibility.Visible;

            // ✅ ПОКАЗЫВАЕМ ПРОГРЕСС БАР И ИНФОРМАЦИЮ
            if (pnlProgressInfo != null)
                pnlProgressInfo.Visibility = Visibility.Visible;
            if (pbDownload != null)
                pbDownload.Visibility = Visibility.Visible;
            if (lblDownloadedAmount != null)
                lblDownloadedAmount.Visibility = Visibility.Visible;
            if (lblETA != null)
                lblETA.Visibility = Visibility.Visible;

            // ✅ ПОКАЗЫВАЕМ СИДЫ/ПИРЫ
            if (pnlSeedsPeers != null)
                pnlSeedsPeers.Visibility = Visibility.Visible;
            if (pnlPeers != null)
                pnlPeers.Visibility = Visibility.Visible;
            if (lblSeeds != null)
                lblSeeds.Visibility = Visibility.Visible;
            if (lblPeers != null)
                lblPeers.Visibility = Visibility.Visible;

            // ✅ ПОКАЗЫВАЕМ КНОПКИ
            btnPauseResume.Visibility = Visibility.Visible;
            btnSettings.Visibility = Visibility.Visible;

            long currentSpeedBytes = status.DownloadSpeed;            
            if (currentSpeedBytes > _maxSpeedSeen)
            {
                _maxSpeedSeen = currentSpeedBytes;
                _maxSpeedIsInKbps = (currentSpeedBytes * 8.0) < (1024 * 1024);
            }
            lblCurrentSpeed.Text = FormatSpeed(currentSpeedBytes);
            lblMaxSpeed.Text = FormatSpeed(_maxSpeedSeen);

            _speedHistory.Enqueue(currentSpeedBytes);
            while (_speedHistory.Count > 15)
            {
                _speedHistory.Dequeue();
            }

            if (currentSpeedBytes > _graphMaxSpeed)
            {
                _graphMaxSpeed = currentSpeedBytes;
            }

            long currentUploadBytes = status.UploadSpeed;
            if (currentUploadBytes > _maxUploadSpeedSeen)
            {
                _maxUploadSpeedSeen = currentUploadBytes;
                _maxUploadSpeedIsInKbps = (currentUploadBytes * 8.0) < (1024 * 1024);
            }
            if (lblCurrentUploadSpeed != null)
                lblCurrentUploadSpeed.Text = FormatSpeed(currentUploadBytes);
            if (lblMaxUploadSpeed != null)
                lblMaxUploadSpeed.Text = FormatSpeed(_maxUploadSpeedSeen);

            _uploadHistory.Enqueue(currentUploadBytes);
            while (_uploadHistory.Count > 15)
            {
                _uploadHistory.Dequeue();
            }
            if (currentUploadBytes > _uploadMaxSpeed)
            {
                _uploadMaxSpeed = currentUploadBytes;
            }

            // ✅ СИДЫ/ПИРЫ - ДОБАВИТЬ ЭТОТ БЛОК
            if (lblSeeds != null && status.Seeds.HasValue)
            {
                lblSeeds.Text = string.Format(
                    ResourceProvider.GetString("LOC_HydraTorrent_SeederCount"),
                    status.Seeds.Value);
            }
                
            if (lblPeers != null && status.Peers.HasValue)
            {
                lblPeers.Text = string.Format(
                    ResourceProvider.GetString("LOC_HydraTorrent_PeerCount"),
                    status.Peers.Value);
            }                

            double uiProgress = status.Progress;
            if (uiProgress > 0 && uiProgress <= 1.0)
                uiProgress *= 100;

            pbDownload.Value = uiProgress;

            double downloadedGB = status.DownloadedSize / 1024.0 / 1024.0 / 1024.0;
            double totalGB = status.TotalSize / 1024.0 / 1024.0 / 1024.0;

            lblDownloadedAmount.Text = string.Format(ResourceProvider.GetString("LOC_HydraTorrent_PercentFormat"),uiProgress,downloadedGB,totalGB);

            if (status.ETA.HasValue && status.ETA.Value.TotalSeconds > 0)
            {
                string timeFormat = status.ETA.Value.TotalHours >= 1 ? @"hh\:mm\:ss" : @"mm\:ss";
                lblETA.Text = $"{ResourceProvider.GetString("LOC_HydraTorrent_Remaining")} {status.ETA.Value.ToString(timeFormat)}";
            }
            else
            {
                lblETA.Text = ResourceProvider.GetString("LOC_HydraTorrent_NoETA");
            }

            if (lblLoadingStatus != null)
            {
                lblLoadingStatus.Visibility = Visibility.Visible;
                if (status.IsPaused)
                {
                    lblLoadingStatus.Text = ResourceProvider.GetString("LOC_HydraTorrent_Idle");
                    lblLoadingStatus.Foreground = new SolidColorBrush(Colors.Gray);
                }
                else
                {
                    lblLoadingStatus.Text = ResourceProvider.GetString("LOC_HydraTorrent_Loading");
                    lblLoadingStatus.Foreground = new SolidColorBrush(Color.FromRgb(46, 204, 113));
                }
            }

            btnPauseResume.Visibility = Visibility.Visible;
            btnSettings.Visibility = Visibility.Visible;

            DrawSpeedGraph();
        }

        // ────────────────────────────────────────────────────────────────
        // Загрузка обложки для элемента очереди
        // ────────────────────────────────────────────────────────────────

        private void LoadQueueItemCover(Image imgControl, Guid gameId)
        {
            if (imgControl == null || gameId == Guid.Empty) return;

            // ✅ Проверяем кэш сначала
            if (_coverCache.TryGetValue(gameId, out var cachedImage))
            {
                imgControl.Source = cachedImage;
                return;
            }

            // ✅ Загружаем обложку
            try
            {
                var game = PlayniteApi.Database.Games.Get(gameId);
                if (game == null)
                {
                    SetPlaceholderIcon(imgControl);
                    return;
                }

                string imageFileName = null;

                if (!string.IsNullOrEmpty(game.CoverImage))
                {
                    imageFileName = game.CoverImage;
                }
                else if (!string.IsNullOrEmpty(game.BackgroundImage))
                {
                    imageFileName = game.BackgroundImage;
                }

                if (string.IsNullOrEmpty(imageFileName))
                {
                    SetPlaceholderIcon(imgControl);
                    return;
                }

                // Строим путь к файлу
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string libraryFilesDir = System.IO.Path.Combine(appData, "Playnite", "library", "files");
                string fullImagePath;

                if (imageFileName.Contains("\\"))
                {
                    fullImagePath = System.IO.Path.Combine(libraryFilesDir, imageFileName);
                }
                else
                {
                    string gameFolder = System.IO.Path.Combine(libraryFilesDir, gameId.ToString());
                    fullImagePath = System.IO.Path.Combine(gameFolder, imageFileName);
                }

                if (System.IO.File.Exists(fullImagePath))
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.UriSource = new Uri(fullImagePath, UriKind.Absolute);
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.DecodePixelWidth = 100; // ✅ Оптимизация: не грузим полное разрешение
                    bitmap.EndInit();
                    bitmap.Freeze(); // ✅ Делаем доступным для любого потока

                    _coverCache[gameId] = bitmap;
                    imgControl.Source = bitmap;
                }
                else
                {
                    SetPlaceholderIcon(imgControl);
                }
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Debug($"Не удалось загрузить обложку: {ex.Message}");
                SetPlaceholderIcon(imgControl);
            }
        }

        private void SetPlaceholderIcon(Image imgControl)
        {
            // ✅ Создаём заглушку с иконкой геймпада программно
            var drawingVisual = new DrawingVisual();
            using (var context = drawingVisual.RenderOpen())
            {
                // Серый фон
                context.DrawRectangle(new SolidColorBrush(Color.FromRgb(60, 60, 60)), null, new Rect(0, 0, 50, 50));

                // Иконка геймпада (Path geometry)
                var gamepadGeometry = Geometry.Parse("M32 18c-7.7 0-14 6.3-14 14s6.3 14 14 14 14-6.3 14-14-6.3-14-14-14zm0 26c-6.6 0-12-5.4-12-12s5.4-12 12-12 12 5.4 12 12-5.4 12-12 12zm-6-12h12v-2H26v2zm6-6h2v2h-2V26z");
                context.DrawGeometry(Brushes.White, null, gamepadGeometry);
            }

            var rtb = new RenderTargetBitmap(50, 50, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(drawingVisual);

            imgControl.Source = rtb;
        }

        private T FindVisualChild<T>(DependencyObject parent, string name = null) where T : FrameworkElement
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T frameworkElement)
                {
                    // Если имя не указано или совпадает - возвращаем
                    if (string.IsNullOrEmpty(name) || frameworkElement.Name == name)
                    {
                        return frameworkElement;
                    }
                }

                var childOfChild = FindVisualChild<T>(child, name);
                if (childOfChild != null)
                {
                    return childOfChild;
                }
            }
            return null;
        }

        // ✅ Метод с повторными попытками для загрузки обложек        
        private async void LoadQueueCoversWithRetry(List<TorrentResult> queuedGames, int attempt)
        {
            if (attempt >= 3) return;

            await Task.Delay(150 * (attempt + 1));
            
            _ = Dispatcher.InvokeAsync(() =>
            {
                bool allLoaded = true;
                int loadedCount = 0;

                foreach (var item in queuedGames)
                {
                    var container = lstQueue.ItemContainerGenerator.ContainerFromItem(item) as ContentPresenter;
                    if (container == null)
                    {
                        allLoaded = false;
                        continue;
                    }

                    var imgControl = FindVisualChild<Image>(container, "imgQueueCover");
                    if (imgControl != null && item.GameId.HasValue)
                    {
                        if (imgControl.Source == null)
                        {
                            LoadQueueItemCover(imgControl, item.GameId.Value);
                            loadedCount++;
                        }
                    }
                    else
                    {
                        allLoaded = false;
                    }
                }

                if (!allLoaded && attempt < 2)
                {
                    LoadQueueCoversWithRetry(queuedGames, attempt + 1);
                }
            }, DispatcherPriority.Loaded);
        }

        private void UpdateGameBackground(Game game)
        {
            if (imgGameBackground == null)
            {
                System.Diagnostics.Debug.WriteLine("[Hydra] imgGameBackground is null");
                return;
            }

            Dispatcher.Invoke(() =>
            {
                try
                {
                    string imageFileName = null;

                    if (!string.IsNullOrEmpty(game.BackgroundImage))
                    {
                        imageFileName = game.BackgroundImage;                        
                    }
                    else if (!string.IsNullOrEmpty(game.CoverImage))
                    {
                        imageFileName = game.CoverImage;                        
                    }

                    if (string.IsNullOrEmpty(imageFileName))
                    {
                        System.Diagnostics.Debug.WriteLine("[Hydra] No image filename in game metadata");
                        imgGameBackground.Source = null;
                        return;
                    }

                    string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                    string libraryFilesDir = System.IO.Path.Combine(appData, "Playnite", "library", "files");

                    string gameFolder = System.IO.Path.Combine(libraryFilesDir, game.Id.ToString());
                    string fullImagePath = System.IO.Path.Combine(gameFolder, imageFileName);

                    if (imageFileName.Contains("\\"))
                    {
                        fullImagePath = System.IO.Path.Combine(libraryFilesDir, imageFileName);
                    }

                    if (System.IO.File.Exists(fullImagePath))
                    {
                        var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                        bitmap.BeginInit();
                        bitmap.UriSource = new Uri(fullImagePath, UriKind.Absolute);
                        bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                        bitmap.EndInit();
                        imgGameBackground.Source = bitmap;
                    }
                    else
                    {                        
                        imgGameBackground.Source = null;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Hydra] Failed to load image: {ex.Message}");
                    imgGameBackground.Source = null;
                }
            });
        }

        private string FormatSpeed(long bytesPerSecond)
        {
            // Bytes per second, like the rest of the plugin (and Hydra): KB/s below 1 MB/s, MB/s above.
            if (bytesPerSecond < 1024 * 1024)
                return string.Format(ResourceProvider.GetString("LOC_HydraTorrent_SpeedKBps"),
                    (bytesPerSecond / 1024.0).ToString("F0"));
            return string.Format(ResourceProvider.GetString("LOC_HydraTorrent_SpeedMBps"),
                (bytesPerSecond / 1024.0 / 1024.0).ToString("F1"));
        }

        // ────────────────────────────────────────────────────────────────
        // Поиск и фильтры
        // ────────────────────────────────────────────────────────────────

        private void ApplyLocalFilters()
        {
            if (_allResults == null || !_allResults.Any()) return;

            var results = _allResults.AsEnumerable();

            if (!IsAllSourcesSelected)
            {
                var activeSources = FilterSources.Where(x => x.IsSelected).Select(x => x.Name).ToList();
                results = results.Where(r => activeSources.Contains(r.Source));
            }

            var selectedType = GetSelectedRepackType();
            if (selectedType.HasValue)
            {
                results = results.Where(r => r.RepackType == selectedType.Value);
            }

            if (chkLatestOnly?.IsChecked == true)
            {
                // Keep the current sort order, but only releases at each game's newest version.
                var list = results.ToList();
                var keep = new HashSet<TorrentResult>(ScraperService.OrderByLatestVersion(list, latestOnly: true));
                results = list.Where(keep.Contains);
            }

            _filteredResults = results.ToList();

            ShowPage(1);
        }

        private RepackType? GetSelectedRepackType()
        {
            if (rbTypeRepack.IsChecked == true) return RepackType.Repack;
            if (rbTypePortable.IsChecked == true) return RepackType.Portable;
            return null;
        }

        private void RbTypeFilter_Changed(object sender, RoutedEventArgs e)
        {
            ApplyLocalFilters();
        }

        private void ChkLatestOnly_Changed(object sender, RoutedEventArgs e)
        {
            var settings = _plugin.GetSettings().Settings;
            settings.LatestVersionOnly = chkLatestOnly.IsChecked == true;
            _plugin.SavePluginSettings(settings);
            ApplyLocalFilters();
        }

        private void BtnRegex_Changed(object sender, RoutedEventArgs e)
        {
            var settings = _plugin.GetSettings().Settings;
            settings.SearchUseRegex = btnRegex.IsChecked == true;
            _plugin.SavePluginSettings(settings);
            // Suggestions make no sense for a pattern.
            if (settings.SearchUseRegex) SuggestionsPopup.IsOpen = false;
        }

        private void UpdateSourceButtonText()
        {
            if (IsAllSourcesSelected)
            {
                SourceButtonText = ResourceProvider.GetString("LOC_HydraTorrent_AllSources");
                return;
            }

            var selected = FilterSources.Where(x => x.IsSelected).ToList();
            if (selected.Count == 0)
            {
                SourceButtonText = ResourceProvider.GetString("LOC_HydraTorrent_NoneSelected");
            }
            else if (selected.Count == 1)
            {
                SourceButtonText = selected[0].Name;
            }
            else
            {
                SourceButtonText = $"{selected[0].Name} + {selected.Count - 1}";
            }
        }

        /// <summary>From the catalogue: show the releases of a game in the search tab.</summary>
        public void OpenInSearch(string gameName)
        {
            if (string.IsNullOrWhiteSpace(gameName)) return;
            MainTabControl.SelectedItem = tabSearch;
            btnRegex.IsChecked = false;   // a game name is not a pattern
            _suppressSuggestions = true;
            try { txtSearch.Text = gameName; }
            finally { _suppressSuggestions = false; }
            _debounceTimer?.Stop();
            SuggestionsPopup.IsOpen = false;
            _ = PerformSearch();
        }

        private async void BtnSearch_Click(object sender, RoutedEventArgs e)
        {
            await PerformSearch();
        }

        private async Task PerformSearch()
        {
            var query = txtSearch.Text.Trim();
            if (string.IsNullOrEmpty(query))
            {
                txtStatus.Text = ResourceProvider.GetString("LOC_HydraTorrent_EnterGameName");
                return;
            }

            var settings = _plugin.GetSettings().Settings;
            if (settings.Sources == null || settings.Sources.Count == 0)
            {
                txtStatus.Text = ResourceProvider.GetString("LOC_HydraTorrent_SourcesNotConfigured");
                return;
            }

            var regex = ScraperService.BuildRegex(query, btnRegex.IsChecked == true, out var regexError);
            if (regexError != null)
            {
                txtStatus.Text = string.Format(ResourceProvider.GetString("LOC_HydraTorrent_InvalidRegex"), regexError);
                return;
            }

            if (!settings.SearchHistory.Contains(query, StringComparer.OrdinalIgnoreCase))
            {
                settings.SearchHistory.Insert(0, query);
                if (settings.SearchHistory.Count > 20) settings.SearchHistory.RemoveAt(20);
                _plugin.SavePluginSettings(settings);
            }

            txtStatus.Text = string.Format(ResourceProvider.GetString("LOC_HydraTorrent_Searching"),query);
            lstResults.ItemsSource = null;
            btnSearch.IsEnabled = false;
            pnlPagination.Children.Clear();

            StartSearchButtonAnimation();
            HideGamePreview();
            HideResultsList();

            try
            {
                // A regex is not a game name, so there is no Steam preview to fetch for it.
                var steamTask = regex == null
                    ? FetchGamePreviewAsync(query)
                    : Task.FromResult<GamePreviewInfo>(null);
                var repackTask = _scraperService.SearchAsync(query, regex);

                await Task.WhenAll(steamTask, repackTask);

                var previewInfo = await steamTask;
                var results = await repackTask;

                // Nothing matched what was typed, but Steam knows the game: retry with its official
                // name, which is how release titles spell it ("spiderman" → "Marvel's Spider-Man Remastered").
                if ((results == null || results.Count == 0) && previewInfo != null)
                {
                    var steamName = previewInfo.EnglishName ?? previewInfo.Name;
                    if (!string.IsNullOrWhiteSpace(steamName) &&
                        !string.Equals(steamName.Trim(), query, StringComparison.OrdinalIgnoreCase))
                    {
                        HydraTorrent.logger.Info($"[Search] No results for '{query}', retrying with Steam name '{steamName}'");
                        results = await _scraperService.SearchAsync(steamName, null);
                    }
                }

                _allResults = results ?? new List<TorrentResult>();

                // Newest version first by default (Hydra-style).
                _sortByColumn = "Version";
                _sortAscending = false;
                UpdateSortIndicators();

                if (_allResults.Count == 0)
                {
                    txtStatus.Text = ResourceProvider.GetString("LOC_HydraTorrent_NoResults");
                    _filteredResults = new List<TorrentResult>();
                }
                else
                {
                    ApplySorting();
                }

                if (previewInfo != null)
                {
                    await ShowGamePreviewAnimated(previewInfo);
                }

                ShowResultsListAnimated();
            }
            catch (Exception ex)
            {
                txtStatus.Text = $"{ResourceProvider.GetString("LOC_HydraTorrent_Error")}: {ex.Message}";
            }
            finally
            {
                StopSearchButtonAnimation();
                btnSearch.IsEnabled = true;
            }
        }

        private Rectangle _shimmerRect;
        private TranslateTransform _shimmerTranslate;
        private ScaleTransform _breathingScale;

        private void StartSearchButtonAnimation()
        {
            StartBreathing();
            StartShimmer();
        }

        private void StartBreathing()
        {
            _breathingScale = new ScaleTransform(1, 1);
            btnSearch.RenderTransform = _breathingScale;
            btnSearch.RenderTransformOrigin = new Point(0.5, 0.5);

            var scaleXAnim = new DoubleAnimation
            {
                From = 1.0,
                To = 1.05,
                Duration = TimeSpan.FromMilliseconds(1200),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            var scaleYAnim = new DoubleAnimation
            {
                From = 1.0,
                To = 1.05,
                Duration = TimeSpan.FromMilliseconds(1200),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };

            _breathingScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleXAnim, HandoffBehavior.SnapshotAndReplace);
            _breathingScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleYAnim, HandoffBehavior.SnapshotAndReplace);
        }

        private void StartShimmer()
        {
            _shimmerRect = FindTemplateChild<Rectangle>(btnSearch, "ShimmerRect");
            if (_shimmerRect == null) return;

            _shimmerRect.Visibility = Visibility.Visible;
            _shimmerTranslate = new TranslateTransform(-80, 0);
            _shimmerRect.RenderTransform = _shimmerTranslate;

            var shimmerAnim = new DoubleAnimation
            {
                From = -80,
                To = 200,
                Duration = TimeSpan.FromMilliseconds(1500),
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = null
            };

            _shimmerTranslate.BeginAnimation(TranslateTransform.XProperty, shimmerAnim, HandoffBehavior.SnapshotAndReplace);
        }

        private void StopSearchButtonAnimation()
        {
            StopBreathing();
            StopShimmer();
        }

        private void StopBreathing()
        {
            if (_breathingScale != null)
            {
                _breathingScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                _breathingScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                btnSearch.RenderTransform = null;
                _breathingScale = null;
            }
        }

        private void StopShimmer()
        {
            if (_shimmerRect != null)
            {
                _shimmerTranslate?.BeginAnimation(TranslateTransform.XProperty, null);
                _shimmerRect.Visibility = Visibility.Hidden;
                _shimmerRect.RenderTransform = null;
                _shimmerRect = null;
                _shimmerTranslate = null;
            }
        }

        private T FindTemplateChild<T>(Button parent, string name) where T : FrameworkElement
        {
            if (parent == null) return null;
            var child = parent.Template?.FindName(name, parent);
            if (child is T t) return t;
            return null;
        }

        private void HideResultsList()
        {
            lstResults.Opacity = 0;
            lstResults.Visibility = Visibility.Collapsed;
        }

        private void ShowResultsListAnimated()
        {
            lstResults.Visibility = Visibility.Visible;
            var animation = new System.Windows.Media.Animation.DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(400),
                EasingFunction = new System.Windows.Media.Animation.QuadraticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            lstResults.BeginAnimation(UIElement.OpacityProperty, animation);
        }

        private async Task<GamePreviewInfo> FetchGamePreviewAsync(string query)
        {
            try
            {
                var metadataService = new SteamMetadataService(PlayniteApi);
                var (appId, name, englishName, year, genres, developers, description) = await metadataService.SearchGameAsync(query);

                if (appId == 0)
                {
                    return null;
                }

                var info = new GamePreviewInfo
                {
                    SteamAppId = appId,
                    Name = name ?? query,
                    EnglishName = englishName ?? name ?? query,
                    Year = year,
                    Genres = genres != null && genres.Any() ? string.Join(", ", genres) : null,
                    Developers = developers != null && developers.Any() ? string.Join(", ", developers) : null,
                    Description = description
                };

                var sgdbApiKey = _plugin.GetSettings().Settings.SteamGridDbApiKey;
                if (!string.IsNullOrEmpty(sgdbApiKey))
                {
                    try
                    {
                        var sgdb = new SteamGridDbService(PlayniteApi, sgdbApiKey);
                        // Используем английское название для поиска в SteamGridDB
                        info.CoverUrl = await sgdb.GetCoverUrlForPreviewAsync(info.EnglishName, info.Year);
                        HydraTorrent.logger.Debug($"[GamePreview] Cover URL: {info.CoverUrl ?? "null"}");
                    }
                    catch (Exception sgdbEx)
                    {
                        HydraTorrent.logger.Warn($"[GamePreview] SteamGridDB failed: {sgdbEx.Message}");
                    }
                }

                return info;
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Warn($"[GamePreview] FetchGamePreviewAsync failed: {ex.Message}");
                return null;
            }
        }

        private async Task LoadCoverImageAsync(string url)
        {
            try
            {
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.Timeout = TimeSpan.FromSeconds(10);
                    var bytes = await client.GetByteArrayAsync(url);

                    await Dispatcher.InvokeAsync(() =>
                    {
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.StreamSource = new System.IO.MemoryStream(bytes);
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.EndInit();
                        imgPreviewCover.Source = bitmap;
                    });

                    HydraTorrent.logger.Debug($"[GamePreview] Cover loaded: {bytes.Length} bytes");
                }
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Warn($"[GamePreview] Failed to load cover: {ex.Message}");
                await Dispatcher.InvokeAsync(() => imgPreviewCover.Source = null);
            }
        }

        private async Task ShowGamePreviewAnimated(GamePreviewInfo info)
        {
            _currentPreviewInfo = info;

            if (string.IsNullOrEmpty(info.CoverUrl))
            {
                imgPreviewCover.Source = null;
            }
            else
            {
                _ = LoadCoverImageAsync(info.CoverUrl);
            }

            txtPreviewName.Text = info.Year.HasValue
                ? $"{info.Name} ({info.Year.Value})"
                : info.Name;

            txtPreviewGenres.Text = info.Genres ?? "";
            txtPreviewDevelopers.Text = info.Developers ?? "";
            txtPreviewDescription.Text = info.Description ?? "";

            pnlGamePreview.Visibility = Visibility.Visible;

            await Dispatcher.InvokeAsync(() =>
            {
                var animation = new System.Windows.Media.Animation.DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(350),
                    EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
                };

                var scaleAnimation = new System.Windows.Media.Animation.DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(350),
                    EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
                };

                pnlGamePreview.BeginAnimation(UIElement.OpacityProperty, animation);
                ((ScaleTransform)pnlGamePreview.RenderTransform).BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnimation);
            });
        }

        private void HideGamePreview()
        {
            _currentPreviewInfo = null;
            imgPreviewCover.Source = null;
            txtPreviewName.Text = "";
            txtPreviewGenres.Text = "";
            txtPreviewDevelopers.Text = "";
            txtPreviewDescription.Text = "";

            pnlGamePreview.Visibility = Visibility.Collapsed;
            pnlGamePreview.Opacity = 0;
            var scaleTransform = pnlGamePreview.RenderTransform as ScaleTransform;
            if (scaleTransform != null)
            {
                scaleTransform.ScaleY = 0;
            }
        }

        private void ShowPage(int pageNumber)
        {
            if (_filteredResults == null || _filteredResults.Count == 0)
            {
                lstResults.ItemsSource = null;
                pnlPagination.Children.Clear();
                txtStatus.Text = ResourceProvider.GetString("LOC_HydraTorrent_NoResultsForFilters");
                return;
            }

            _currentPage = pageNumber;
            var pageData = _filteredResults.Skip((_currentPage - 1) * _itemsPerPage).Take(_itemsPerPage).ToList();
            lstResults.ItemsSource = pageData;

            int totalPages = (int)Math.Ceiling((double)_filteredResults.Count / _itemsPerPage);
            txtStatus.Text = string.Format(
                ResourceProvider.GetString("LOC_HydraTorrent_PageInfo"),
                _filteredResults.Count,
                _currentPage,
                totalPages);

            UpdatePaginationButtons(totalPages);
        }

        private void UpdatePaginationButtons(int totalPages)
        {
            pnlPagination.Children.Clear();
            if (totalPages <= 1) return;

            for (int i = 1; i <= totalPages; i++)
            {
                var btn = new Button
                {
                    Content = $" {i} ",
                    Tag = i,
                    Margin = new Thickness(3, 0, 3, 0),
                    Cursor = Cursors.Hand,
                    Background = (i == _currentPage) ? Brushes.SkyBlue : Brushes.Transparent
                };

                btn.Click += (s, e) =>
                {
                    if (s is Button b && b.Tag is int p)
                        ShowPage(p);
                };

                pnlPagination.Children.Add(btn);
            }
        }

        // ────────────────────────────────────────────────────────────────
        // СОРТИРОВКА РЕЗУЛЬТАТОВ
        // ────────────────────────────────────────────────────────────────

        private void HeaderSize_Click(object sender, RoutedEventArgs e)
        {
            if (_sortByColumn == "Size")
            {
                _sortAscending = !_sortAscending;  // Меняем направление
            }
            else
            {
                _sortByColumn = "Size";
                _sortAscending = false;  // По умолчанию: сначала большие
            }

            ApplySorting();
            UpdateSortIndicators();
        }

        private void HeaderDate_Click(object sender, RoutedEventArgs e)
        {
            if (_sortByColumn == "UploadDate")
            {
                _sortAscending = !_sortAscending;  // Меняем направление
            }
            else
            {
                _sortByColumn = "UploadDate";
                _sortAscending = false;  // По умолчанию: сначала новые
            }

            ApplySorting();
            UpdateSortIndicators();
        }

        private void HeaderVersion_Click(object sender, RoutedEventArgs e)
        {
            if (_sortByColumn == "Version")
            {
                _sortAscending = !_sortAscending;
            }
            else
            {
                _sortByColumn = "Version";
                _sortAscending = false;  // По умолчанию: сначала новейшие версии
            }

            ApplySorting();
            UpdateSortIndicators();
        }

        private void ApplySorting()
        {
            if (string.IsNullOrEmpty(_sortByColumn) || _allResults.Count == 0)
                return;

            try
            {
                _allResults = _sortByColumn switch
                {
                    "Version" => _sortAscending
                        ? ScraperService.OrderByLatestVersion(_allResults, latestOnly: false).AsEnumerable().Reverse().ToList()
                        : ScraperService.OrderByLatestVersion(_allResults, latestOnly: false),
                    "Size" => _sortAscending
                        ? _allResults.OrderBy(r => r.SizeBytes).ToList()
                        : _allResults.OrderByDescending(r => r.SizeBytes).ToList(),
                    "UploadDate" => _sortAscending
                        ? _allResults.OrderBy(r => r.UploadDate).ToList()
                        : _allResults.OrderByDescending(r => r.UploadDate).ToList(),
                    _ => _allResults
                };
                ApplyLocalFilters();
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Error(ex, "Ошибка сортировки результатов");
                _sortByColumn = null;
                ApplyLocalFilters();
            }
        }

        private void UpdateSortIndicators()
        {            
            string sizeText = ResourceProvider.GetString("LOC_HydraTorrent_ColumnSize");
            string dateText = ResourceProvider.GetString("LOC_HydraTorrent_ColumnDate");
            string versionText = ResourceProvider.GetString("LOC_HydraTorrent_ColumnVersion");

            // Сбросить все индикаторы
            if (HeaderSize != null)
                HeaderSize.Content = sizeText;

            if (HeaderDate != null)
                HeaderDate.Content = dateText;

            if (HeaderVersion != null)
                HeaderVersion.Content = versionText;

            // Установить индикатор для активной сортировки
            string arrow = _sortAscending ? " ↑" : " ↓";

            if (_sortByColumn == "Version" && HeaderVersion != null)
                HeaderVersion.Content = versionText + arrow;

            if (_sortByColumn == "Size" && HeaderSize != null)
                HeaderSize.Content = sizeText + arrow;

            if (_sortByColumn == "UploadDate" && HeaderDate != null)
                HeaderDate.Content = dateText + arrow;
        }

        private long ParseSizeToBytes(string sizeString)
        {
            if (string.IsNullOrEmpty(sizeString)) return 0;

            // Пример: "15.8 GB", "2.3 GB", "850 MB"
            var match = System.Text.RegularExpressions.Regex.Match(
                sizeString,
                @"([\d\.]+)\s*(GB|MB|KB|TB)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            if (!match.Success) return 0;

            // ✅ ИСПРАВЛЕНО: Используем TryParse с инвариантной культурой
            if (!double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out double value))
            {
                return 0;
            }

            string unit = match.Groups[2].Value.ToUpper();
            return unit switch
            {
                "TB" => (long)(value * 1024 * 1024 * 1024 * 1024),
                "GB" => (long)(value * 1024 * 1024 * 1024),
                "MB" => (long)(value * 1024 * 1024),
                "KB" => (long)(value * 1024),
                _ => 0
            };
        }

        // ────────────────────────────────────────────────────────────────
        // История поиска и удаление
        // ────────────────────────────────────────────────────────────────

        private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            var query = txtSearch.Text.Trim();

            if (_suppressSuggestions) return;

            // No game-name suggestions while typing a pattern.
            if (btnRegex?.IsChecked == true || query.StartsWith("/"))
            {
                _debounceTimer?.Stop();
                SuggestionsPopup.IsOpen = false;
                return;
            }

            if (_debounceTimer != null && !_isSelectingSuggestion)
            {
                _debounceTimer.Stop();
                if (query.Length >= 2)
                {
                    _debounceTimer.Start();
                }
                else
                {
                    SuggestionsPopup.IsOpen = false;
                }
            }
        }

        private async void TxtSearch_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                SuggestionsPopup.IsOpen = false;
                await PerformSearch();
            }
        }

        private void TxtSearch_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (!SuggestionsPopup.IsOpen || lstSuggestions.Items.Count == 0) return;

            if (e.Key == Key.Down)
            {
                lstSuggestions.SelectedIndex = (lstSuggestions.SelectedIndex + 1) % lstSuggestions.Items.Count;
                lstSuggestions.ScrollIntoView(lstSuggestions.SelectedItem);
                e.Handled = true;
            }
            else if (e.Key == Key.Up)
            {
                int newIndex = lstSuggestions.SelectedIndex - 1;
                if (newIndex < 0) newIndex = lstSuggestions.Items.Count - 1;
                lstSuggestions.SelectedIndex = newIndex;
                lstSuggestions.ScrollIntoView(lstSuggestions.SelectedItem);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                SuggestionsPopup.IsOpen = false;
                if (lstSuggestions.SelectedItem is string selectedEnter)
                {
                    _isSelectingSuggestion = true;
                    _suppressSuggestions = true;
                    txtSearch.Text = selectedEnter;
                    txtSearch.CaretIndex = txtSearch.Text.Length;
                    _isSelectingSuggestion = false;
                    _suppressSuggestions = false;
                }
                _ = PerformSearch();
                e.Handled = true;
            }
            else if (e.Key == Key.Space)
            {
                if (lstSuggestions.SelectedItem is string selectedSpace)
                {
                    _isSelectingSuggestion = true;
                    txtSearch.Text = selectedSpace + " ";
                    txtSearch.CaretIndex = txtSearch.Text.Length;
                    _isSelectingSuggestion = false;
                    _debounceTimer.Stop();
                    _debounceTimer.Start();
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.Escape)
            {
                SuggestionsPopup.IsOpen = false;
                e.Handled = true;
            }
        }

        private void BtnDeleteHistory_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
        }

        private void LstSuggestions_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            var listBox = sender as ListBox;
            if (listBox?.SelectedItem is string suggestion)
            {
                _isSelectingSuggestion = true;
                txtSearch.Text = suggestion;
                SuggestionsPopup.IsOpen = false;
                _isSelectingSuggestion = false;
                _ = PerformSearch();
            }
        }

        private void LstSuggestions_KeyDown(object sender, KeyEventArgs e)
        {
        }

        // ────────────────────────────────────────────────────────────────
        // Добавление игры в библиотеку
        // ────────────────────────────────────────────────────────────────

        private void LstResults_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (lstResults.SelectedItem is TorrentResult result)
            {
                var existingGame = PlayniteApi.Database.Games.FirstOrDefault(g => g.Name.Equals(result.Name, StringComparison.OrdinalIgnoreCase));
                if (existingGame != null)
                {
                    if (PlayniteApi.Dialogs.ShowMessage(
                        string.Format(ResourceProvider.GetString("LOC_HydraTorrent_GameAlreadyExists"), existingGame.Name),
                        ResourceProvider.GetString("LOC_HydraTorrent_Attention"),
                        MessageBoxButton.YesNo) == MessageBoxResult.No)
                        return;
                }

                string suggestedName = CleanGameName(result.Name);
                var dialogResult = PlayniteApi.Dialogs.SelectString(
                    ResourceProvider.GetString("LOC_HydraTorrent_EditGameName"),
                    ResourceProvider.GetString("LOC_HydraTorrent_GameNameTitle"),
                    suggestedName);

                if (!dialogResult.Result) return;

                string finalName = dialogResult.SelectedString?.Trim();
                if (string.IsNullOrEmpty(finalName)) return;

                var metadata = new GameMetadata { Name = finalName, Source = new MetadataNameProperty("Hydra Torrent"), IsInstalled = false };
                var importedGame = PlayniteApi.Database.ImportGame(metadata);

                if (importedGame != null)
                {
                    importedGame.PluginId = _plugin.Id;
                    importedGame.Notes = $"Source: {result.Source}\nMagnet: {result.Magnet}";
                    PlayniteApi.Database.Games.Update(importedGame);
                    _plugin.SaveHydraData(importedGame, result);
                    PlayniteApi.MainView.SelectGame(importedGame.Id);
                    txtStatus.Text = string.Format(
                        ResourceProvider.GetString("LOC_HydraTorrent_GameAdded"),
                        finalName);

                    // ✅ Скачивание метаданных из Steam + картинок из SteamGridDB
                    if (_plugin.GetSettings().Settings.AutoDownloadMetadata)
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                HydraTorrent.logger.Info($"[SteamMetadata] Starting metadata download for: '{finalName}'");
                                var metadataService = new SteamMetadataService(PlayniteApi);
                                var game = PlayniteApi.Database.Games.Get(importedGame.Id);
                                if (game == null)
                                {
                                    HydraTorrent.logger.Warn($"[SteamMetadata] Game not found: {importedGame.Id}");
                                    return;
                                }

                                int steamAppId = 0;
                                var applied = await metadataService.DownloadAndApplyMetadataAsync(game, finalName, (id) => steamAppId = id);

                                // Картинки из SteamGridDB
                                var sgdbApiKey = _plugin.GetSettings().Settings.SteamGridDbApiKey;
                                if (!string.IsNullOrEmpty(sgdbApiKey) && steamAppId > 0)
                                {
                                    var sgdb = new SteamGridDbService(PlayniteApi, sgdbApiKey);
                                    var imagesApplied = await sgdb.DownloadImagesAsync(game, steamAppId.ToString(), finalName, game.ReleaseDate?.Year);
                                    if (imagesApplied)
                                        HydraTorrent.logger.Info("[SteamGridDB] Images applied");
                                }

                                if (applied)
                                {
                                    using (PlayniteApi.Database.BufferedUpdate())
                                    {
                                        PlayniteApi.Database.Games.Update(game);
                                    }
                                    HydraTorrent.logger.Info($"[SteamMetadata] Metadata applied for: {game.Name}");

                                    await Task.Delay(500);
                                    Dispatcher.Invoke(() =>
                                    {
                                        PlayniteApi.MainView.SelectGame(importedGame.Id);
                                    });
                                }
                                else
                                {
                                    HydraTorrent.logger.Info($"[SteamMetadata] No metadata changes for: {finalName}");
                                }
                            }
                            catch (Exception ex)
                            {
                                HydraTorrent.logger.Error(ex, "[SteamMetadata] Failed");
                            }
                        });
                    }
                }
            }
        }

        /// <summary>"Install with Steam" in the catalogue: add the owned game to the library and queue it.</summary>
        private async Task InstallFromCatalogueAsync(Services.CatalogueEntry entry)
        {
            var game = _plugin.ImportSteamGame(entry.AppId, entry.Name);
            if (game == null) return;
            PlayniteApi.MainView.SelectGame(game.Id);
            if (game.IsInstalled)
            {
                PlayniteApi.Dialogs.ShowMessage(
                    string.Format(ResourceProvider.GetString("LOC_HydraTorrent_SteamAlreadyInstalled"), game.Name), "Steam");
                return;
            }
            await _plugin.QueueSteamOperationAsync(game, entry.AppId, Services.Downloads.SteamOperation.Install);
        }

        private string CleanGameName(string rawName)
        {
            if (string.IsNullOrEmpty(rawName)) return rawName;

            string name = Regex.Replace(rawName, @"\[.*?\]|\(.*?\)|v\.?\d+(\.\d+)*", "", RegexOptions.IgnoreCase);
            name = Regex.Replace(name, @"(?i)(repack|crack|update|dlc|edition|fitgirl|xatab|mechanics)", "");
            return Regex.Replace(name, @"\s+", " ").Trim('-', '.', ' ');
        }

        // ────────────────────────────────────────────────────────────────
        // Кнопки управления загрузкой
        // ────────────────────────────────────────────────────────────────

        private async void BtnPauseResume_Click(object sender, RoutedEventArgs e)
        {
            if (_activeGameId == Guid.Empty)
            {
                PlayniteApi.Dialogs.ShowMessage(ResourceProvider.GetString("LOC_HydraTorrent_NoActiveDownload"),"Hydra");
                return;
            }

            var game = PlayniteApi.Database.Games.Get(_activeGameId);
            if (game == null) return;

            var torrentData = _plugin.GetHydraData(game);
            if (torrentData == null || string.IsNullOrEmpty(torrentData.TorrentHash))
            {
                PlayniteApi.Dialogs.ShowMessage(ResourceProvider.GetString("LOC_HydraTorrent_TorrentHashNotFound"),ResourceProvider.GetString("LOC_HydraTorrent_Error"));
                return;
            }

            var client = _plugin.Downloads;

            try
            {
                // ✅ 1. Получаем текущий статус ПЕРЕД командой
                var queueEntry = _plugin.DownloadQueue.FirstOrDefault(q => q.GameId == _activeGameId);
                var id = queueEntry != null ? await _plugin.EnsureInEngineAsync(queueEntry) : torrentData.TorrentHash;
                var torrent = client.Get(id);

                if (torrent == null)
                {
                    PlayniteApi.Dialogs.ShowMessage(
                        ResourceProvider.GetString("LOC_HydraTorrent_TorrentNotFound"),
                        ResourceProvider.GetString("LOC_HydraTorrent_Error"));
                    return;
                }

                // An errored download counts as paused, so the button retries it.
                bool isCurrentlyPaused = torrent.IsPaused || torrent.State == DownloadState.Error;

                // ✅ 2. МГНОВЕННО переключаем UI (для отзывчивости)
                _isPaused = !isCurrentlyPaused;
                UpdatePauseButtonState();

                // ✅ 3. СРАЗУ обновляем QueueStatus (это предотвращает авто-возобновление!)
                var queueItem = _plugin.DownloadQueue.FirstOrDefault(q => q.GameId == _activeGameId);
                if (queueItem != null)
                {
                    queueItem.QueueStatus = _isPaused ? "Paused" : "Downloading";
                    _plugin.SaveQueue();
                    HydraTorrent.logger.Info($"Обновлён статус очереди: {queueItem.Name} = {queueItem.QueueStatus}");
                    _lastActiveGameId = _activeGameId;
                }

                // ✅ 4. Отправляем команду в движок
                if (_isPaused)
                {
                    await client.PauseAsync(id);
                }
                else
                {
                    await client.ResumeAsync(id);
                }

                // ✅ 5. Ждём обработки команды
                await Task.Delay(500);

                // ✅ 6. Проверяем реальный статус ТОЛЬКО для обновления данных (НЕ для _isPaused!)
                torrent = client.Get(id);

                if (torrent != null)
                {
                    // ⚠️ НЕ меняем _isPaused здесь! Оставляем то значение, которое установили выше.
                    var newStatus = new HydraTorrent.TorrentStatusInfo
                    {
                        Progress = torrent.Progress,
                        Status = TorrentMonitor.BuildStatusText(torrent),
                        IsPaused = TorrentMonitor.IsPausedState(torrent),
                        DownloadSpeed = torrent.DownloadSpeed,
                        UploadSpeed = torrent.UploadSpeed,
                        TotalSize = torrent.TotalSize ?? 0,
                        DownloadedSize = torrent.Downloaded ?? 0,
                        ETA = torrent.EstimatedTime,
                        Seeds = torrent.Seeds,
                        Peers = torrent.Peers
                    };

                    HydraTorrent.LiveStatus[_activeGameId] = newStatus;
                    UpdateDownloadUI(game, newStatus);
                }

                // ✅ 7. Уведомление
                PlayniteApi.Notifications.Add(new NotificationMessage(
                    "Hydra",
                    _isPaused ?
                        string.Format(ResourceProvider.GetString("LOC_HydraTorrent_Paused"), game.Name) :
                        string.Format(ResourceProvider.GetString("LOC_HydraTorrent_Resumed"), game.Name),
                    NotificationType.Info));
            }
            catch (Exception ex)
            {
                PlayniteApi.Dialogs.ShowErrorMessage($"{ResourceProvider.GetString("LOC_HydraTorrent_Error")}: {ex.Message}", "Hydra");

                // При ошибке — запрашиваем актуальный статус и синхронизируем
                var errorTorrent = client.Get(torrentData.TorrentHash);
                if (errorTorrent != null)
                {
                    _isPaused = errorTorrent.IsPaused;
                    UpdatePauseButtonState();
                }
            }
        }

        private void btnSettings_Click(object sender, RoutedEventArgs e)
        {
            if (SettingsContextMenu != null)
            {
                SettingsContextMenu.PlacementTarget = btnSettings;
                SettingsContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                SettingsContextMenu.IsOpen = true;
            }
        }

        private async void DeleteTorrentAndFiles_Click(object sender, RoutedEventArgs e)
        {
            if (_activeGameId == Guid.Empty)
            {
                PlayniteApi.Dialogs.ShowMessage(
                    ResourceProvider.GetString("LOC_HydraTorrent_NoDownloadToDelete"),
                    "Hydra");
                return;
            }

            // ✅ 1. СОХРАНЯЕМ GameId В ЛОКАЛЬНУЮ ПЕРЕМЕННУЮ
            Guid gameIdToDelete = _activeGameId;

            var game = PlayniteApi.Database.Games.Get(gameIdToDelete);
            if (game == null)
            {
                PlayniteApi.Dialogs.ShowMessage(
                    ResourceProvider.GetString("LOC_HydraTorrent_GameNotFound"),
                    ResourceProvider.GetString("LOC_HydraTorrent_Error"));
                return;
            }

            var torrentData = _plugin.GetHydraData(game);
            if (torrentData == null || string.IsNullOrEmpty(torrentData.TorrentHash))
            {
                PlayniteApi.Dialogs.ShowMessage(
                    ResourceProvider.GetString("LOC_HydraTorrent_TorrentHashNotFound"),
                    ResourceProvider.GetString("LOC_HydraTorrent_Error"));
                return;
            }

            // ────────────────────────────────────────────────────────────────
            // ❓ ВОПРОС 1: Удалить торрент и файлы?
            // ────────────────────────────────────────────────────────────────

            var confirmTorrent = PlayniteApi.Dialogs.ShowMessage(
                string.Format(ResourceProvider.GetString("LOC_HydraTorrent_ConfirmDeleteTorrent"), game.Name),
                ResourceProvider.GetString("LOC_HydraTorrent_DeleteTorrentTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirmTorrent != MessageBoxResult.Yes)
                return;

            try
            {
                await _plugin.Downloads.RemoveAsync(torrentData.TorrentHash, deleteFiles: true);

                // ✅ 2. УДАЛЯЕМ ИЗ ОЧЕРЕДИ (используем gameIdToDelete)
                var queueItem = _plugin.DownloadQueue.FirstOrDefault(q => q.GameId == gameIdToDelete);
                if (queueItem != null)
                {
                    _plugin.DownloadQueue.Remove(queueItem);                    
                    _plugin.SaveQueue();
                    HydraTorrent.logger.Info($"Удалено из очереди: {game.Name}");
                }

                // ────────────────────────────────────────────────────────────────
                // ❓ ВОПРОС 2: Удалить игру из библиотеки?
                // ────────────────────────────────────────────────────────────────

                var confirmLibrary = PlayniteApi.Dialogs.ShowMessage(
                    string.Format(ResourceProvider.GetString("LOC_HydraTorrent_ConfirmDeleteLibrary"), game.Name),
                    ResourceProvider.GetString("LOC_HydraTorrent_DeleteFromLibraryTitle"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                bool deleteFromLibrary = (confirmLibrary == MessageBoxResult.Yes);

                if (deleteFromLibrary)
                {
                    var torrentDataPath = System.IO.Path.Combine(
                        _plugin.GetPluginUserDataPath(),
                        "HydraTorrents",
                        $"{gameIdToDelete}.json"
                    );
                    if (System.IO.File.Exists(torrentDataPath))
                    {
                        System.IO.File.Delete(torrentDataPath);
                        HydraTorrent.logger.Info($"Удалён файл данных: {torrentDataPath}");
                    }

                    PlayniteApi.Database.Games.Remove(game);
                    txtStatus.Text = ResourceProvider.GetString("LOC_HydraTorrent_GameAndTorrentDeleted");
                    HydraTorrent.logger.Info($"Удалена игра из библиотеки: {game.Name}");

                    PlayniteApi.Notifications.Add(new NotificationMessage(
                        "Hydra",
                        string.Format(ResourceProvider.GetString("LOC_HydraTorrent_DeletedFromLibrary"), game.Name),
                        NotificationType.Info));
                }
                else
                {
                    game.IsInstalling = false;
                    game.IsInstalled = false;
                    game.Notes = game.Notes?.Replace($"Source: {torrentData.Source}\nMagnet: {torrentData.Magnet}", "")
                                              .Replace("[NEEDS_METADATA]", "")
                                              .Trim();
                    PlayniteApi.Database.Games.Update(game);
                    txtStatus.Text = ResourceProvider.GetString("LOC_HydraTorrent_TorrentDeletedGameKept");
                    HydraTorrent.logger.Info($"Торрент удалён, данные в библиотеке сохранены: {game.Name}");

                    PlayniteApi.Notifications.Add(new NotificationMessage(
                        "Hydra",
                        string.Format(ResourceProvider.GetString("LOC_HydraTorrent_TorrentDeletedDataSaved"), game.Name),
                        NotificationType.Info));
                }

                // ✅ 3. ТОЛЬКО ТЕПЕРЬ очищаем статус и UI
                HydraTorrent.LiveStatus.Remove(gameIdToDelete);

                // Проверяем, есть ли ещё загрузки в очереди
                var nextActive = _plugin.DownloadQueue.FirstOrDefault(q => q.QueueStatus == "Downloading");

                if (nextActive != null && nextActive.GameId.HasValue)
                {
                    _activeGameId = nextActive.GameId.Value;
                    _currentTorrentHash = nextActive.TorrentHash;
                    _speedHistory.Clear();
                    _graphMaxSpeed = 1;

                    var nextGame = PlayniteApi.Database.Games.Get(_activeGameId);
                    if (nextGame != null)
                    {
                        var nextStatus = HydraTorrent.LiveStatus.TryGetValue(_activeGameId, out var s) ? s : null;
                        UpdateDownloadUI(nextGame, nextStatus);
                        DrawSpeedGraph();
                    }
                }
                else
                {
                    _activeGameId = Guid.Empty;
                    _currentTorrentHash = null;
                    _speedHistory.Clear();
                    _graphMaxSpeed = 1;
                    UpdateDownloadUI(null, null);
                    DrawSpeedGraph();
                }

                // ✅ 4. Обновляем список очереди (теперь без удалённой игры)
                UpdateQueueUI();

                // ✅ 5. АВТОСТАРТ СЛЕДУЮЩЕЙ В ОЧЕРЕДИ
                await _plugin.StartNextInQueueAsync();

                // ✅ 6. Обновляем список очереди ПОСЛЕ автостарта
                UpdateQueueUI();
            }
            catch (Exception ex)
            {
                PlayniteApi.Dialogs.ShowErrorMessage($"{ResourceProvider.GetString("LOC_HydraTorrent_Error")}: {ex.Message}", "Hydra");
            }
        }

        private void UpdatePauseButtonState()
        {
            if (btnPauseResume == null) return;

            // Просто переключаем иконку и тултип по локальному состоянию
            if (_isPaused)
            {
                // Иконка Play (возобновить)
                var pauseIcon = btnPauseResume.Template.FindName("PauseIcon", btnPauseResume) as System.Windows.Shapes.Path;
                var playIcon = btnPauseResume.Template.FindName("PlayIcon", btnPauseResume) as System.Windows.Shapes.Path;

                if (pauseIcon != null && playIcon != null)
                {
                    pauseIcon.Visibility = Visibility.Collapsed;
                    playIcon.Visibility = Visibility.Visible;
                }

                btnPauseResume.ToolTip = ResourceProvider.GetString("LOC_HydraTorrent_Resume");
            }
            else
            {
                // Иконка Pause (остановить)
                var pauseIcon = btnPauseResume.Template.FindName("PauseIcon", btnPauseResume) as System.Windows.Shapes.Path;
                var playIcon = btnPauseResume.Template.FindName("PlayIcon", btnPauseResume) as System.Windows.Shapes.Path;

                if (pauseIcon != null && playIcon != null)
                {
                    pauseIcon.Visibility = Visibility.Visible;
                    playIcon.Visibility = Visibility.Collapsed;
                }

                btnPauseResume.ToolTip = ResourceProvider.GetString("LOC_HydraTorrent_Pause");
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Управление UI
        // ────────────────────────────────────────────────────────────────        

        private void DrawSpeedGraph()
        {
            // ✅ Проверка: есть ли активная игра и данные
            if (_speedHistory.Count == 0 || _activeGameId == Guid.Empty)
            {
                if (DownloadGraphCanvas != null)
                {
                    DownloadGraphCanvas.Visibility = Visibility.Collapsed;
                    DownloadGraphCanvas.Children.Clear();
                }
                if (UploadGraphCanvas != null)
                {
                    UploadGraphCanvas.Visibility = Visibility.Collapsed;
                    UploadGraphCanvas.Children.Clear();
                }
                return;
            }
            else
            {
                if (DownloadGraphCanvas != null)
                    DownloadGraphCanvas.Visibility = Visibility.Visible;
                if (UploadGraphCanvas != null)
                    UploadGraphCanvas.Visibility = Visibility.Visible;
            }

            if (DownloadGraphCanvas == null || UploadGraphCanvas == null) return;
            if (_speedHistory.Count == 0 || _uploadHistory.Count == 0) return;

            DownloadGraphCanvas.Children.Clear();
            UploadGraphCanvas.Children.Clear();

            double downloadCanvasWidth = DownloadGraphCanvas.ActualWidth;
            double downloadCanvasHeight = DownloadGraphCanvas.ActualHeight;
            double uploadCanvasWidth = UploadGraphCanvas.ActualWidth;
            double uploadCanvasHeight = UploadGraphCanvas.ActualHeight;

            if (downloadCanvasWidth <= 0 || downloadCanvasHeight <= 0) return;
            if (uploadCanvasWidth <= 0 || uploadCanvasHeight <= 0) return;

            double barWidth = downloadCanvasWidth / 15;
            double spacing = barWidth * 0.4;
            double barEffectiveWidth = barWidth - spacing;

            var downloadSpeeds = _speedHistory.ToArray();
            var uploadSpeeds = _uploadHistory.ToArray();

            // ────────────────────────────────────────────────────────────────
            // ✅ ВЕРХНИЙ CANVAS: График загрузки (синий, растёт снизу вверх)
            // ────────────────────────────────────────────────────────────────

            for (int i = 0; i < downloadSpeeds.Length; i++)
            {
                long speed = downloadSpeeds[i];

                double height = (speed / (double)_graphMaxSpeed) * downloadCanvasHeight * 0.85;

                if (height < 4) height = 4;

                var bar = new Rectangle
                {
                    Width = barEffectiveWidth,
                    Height = height,
                    Fill = new SolidColorBrush(Color.FromRgb(79, 195, 247)), // #4FC3F7 — синий
                    RadiusX = 0,
                    RadiusY = 0
                };

                double left = downloadCanvasWidth - (downloadSpeeds.Length - i) * barWidth + spacing / 2;
                Canvas.SetLeft(bar, left);
                Canvas.SetBottom(bar, 0); // ✅ Растёт от низа Canvas вверх

                DownloadGraphCanvas.Children.Add(bar);
            }

            // ────────────────────────────────────────────────────────────────
            // ✅ НИЖНИЙ CANVAS: График отдачи (зелёный, растёт СВЕРХУ ВНИЗ)
            // ────────────────────────────────────────────────────────────────

            for (int i = 0; i < uploadSpeeds.Length; i++)
            {
                long speed = uploadSpeeds[i];

                double height = (speed / (double)_uploadMaxSpeed) * uploadCanvasHeight * 0.85;

                if (height < 4) height = 4;

                var bar = new Rectangle
                {
                    Width = barEffectiveWidth,
                    Height = height,
                    Fill = new SolidColorBrush(Color.FromRgb(46, 204, 113)), // #2ECC71 — зелёный
                    RadiusX = 0,
                    RadiusY = 0
                };

                double left = uploadCanvasWidth - (uploadSpeeds.Length - i) * barWidth + spacing / 2;
                Canvas.SetLeft(bar, left);
                Canvas.SetTop(bar, 0); // ✅ ИСПРАВЛЕНО: Растёт от верха Canvas вниз (было SetBottom)

                UploadGraphCanvas.Children.Add(bar);
            }

            // ────────────────────────────────────────────────────────────────
            // ✅ Добавляем градиент прозрачности слева (затухание) для обоих Canvas
            // ────────────────────────────────────────────────────────────────

            var mask = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0)
            };

            mask.GradientStops.Add(new GradientStop(Colors.Transparent, 0.0));
            mask.GradientStops.Add(new GradientStop(Colors.Transparent, 0.02));
            mask.GradientStops.Add(new GradientStop(Colors.Black, 0.70));
            mask.GradientStops.Add(new GradientStop(Colors.Black, 1.0));

            DownloadGraphCanvas.OpacityMask = mask;
            UploadGraphCanvas.OpacityMask = mask;
        }

        // ────────────────────────────────────────────────────────────────
        // INotifyPropertyChanged
        // ────────────────────────────────────────────────────────────────

        public event PropertyChangedEventHandler PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }        

        // ────────────────────────────────────────────────────────────────
        // Управление очередью загрузок (UI)
        // ────────────────────────────────────────────────────────────────

        // ✅ Публичный метод для обновления из других классов
        public async void RefreshQueueUI()
        {
            if (lstQueue == null || txtQueueEmpty == null) return;

            // ✅ Ждём пока UI будет готов
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                UpdateQueueUI();
                UpdateCompletedUI();
                UpdateStatisticsUI();

                // ✅ ФОРСИРУЕМ обновление таймера (сбрасываем _activeGameId чтобы он пересчитался)
                // Это поможет если активная игра изменилась пока View был закрыт
            }, System.Windows.Threading.DispatcherPriority.Background);
        }

        public void UpdateQueueUI()
        {
            if (lstQueue == null || txtQueueEmpty == null) return;
            var queue = _plugin.DownloadQueue;
            if (queue == null || !queue.Any())
            {
                lstQueue.ItemsSource = null;
                txtQueueEmpty.Visibility = Visibility.Visible;
            }
            else
            {
                // ✅ ИСКЛЮЧАЕМ активную загрузку из списка очереди (позиция 0)
                var queuedGames = queue
                    .Where(q => q.QueueStatus != "Completed"
                             && q.QueuePosition > 0)  // ← ИСПРАВЛЕНО
                    .OrderBy(q => q.QueuePosition)
                    .ToList();

                lstQueue.ItemsSource = queuedGames;
                txtQueueEmpty.Visibility = queuedGames.Any() ? Visibility.Collapsed : Visibility.Visible;

                // ✅ ЗАГРУЖАЕМ ОБЛОЖКИ С ПОВТОРНЫМИ ПОПЫТКАМИ
                LoadQueueCoversWithRetry(queuedGames, 0);
            }
        }

        private void BtnQueueUp_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.DataContext is TorrentResult item)
            {
                MoveQueueItem(item, -1);
            }
        }

        private void BtnQueueDown_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.DataContext is TorrentResult item)
            {
                MoveQueueItem(item, 1);
            }
        }

        private void MoveQueueItem(TorrentResult item, int direction)
        {
            var queue = _plugin.DownloadQueue;
            if (queue == null || !queue.Any()) return;

            // Находим текущий индекс элемента в СПИСКЕ
            var currentIndex = queue.IndexOf(item);
            if (currentIndex < 0) return;

            // Вычисляем новый индекс
            int newIndex = currentIndex + direction;

            // Проверяем границы (не позволяем переместить на позицию 0 - это для активной загрузки)
            if (newIndex < 1 || newIndex >= queue.Count) return;

            // Не позволяем перемещать активную загрузку
            if (item.QueueStatus == "Downloading") return;

            // ✅ МЕНЯЕМ МЕСТАМИ ЭЛЕМЕНТЫ В СПИСКЕ (это критически важно!)
            var temp = queue[currentIndex];
            queue[currentIndex] = queue[newIndex];
            queue[newIndex] = temp;

            // ✅ Пересчитываем позиции по новому порядку списка
            _plugin.RecalculateQueuePositions();

            // Обновляем UI
            UpdateQueueUI();

            HydraTorrent.logger.Info($"Элемент перемещён: {item.Name} с индекса {currentIndex} на {newIndex}");
        }

        private async void BtnQueueForceStart_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.DataContext is TorrentResult item)
            {
                if (!item.GameId.HasValue)
                {
                    PlayniteApi.Dialogs.ShowMessage(
                        ResourceProvider.GetString("LOC_HydraTorrent_NoGameId"),
                        ResourceProvider.GetString("LOC_HydraTorrent_Error"));
                    return;
                }

                var confirm = PlayniteApi.Dialogs.ShowMessage(
                    string.Format(ResourceProvider.GetString("LOC_HydraTorrent_ConfirmForceStart"), item.Name),
                    ResourceProvider.GetString("LOC_HydraTorrent_ForceStartTitle"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (confirm != MessageBoxResult.Yes) return;

                // 1. Находим текущую активную загрузку и ставим на паузу
                var currentActive = _plugin.DownloadQueue.FirstOrDefault(q => q.QueueStatus == "Downloading");
                if (currentActive != null && currentActive.GameId.HasValue)
                {
                    currentActive.QueueStatus = "Paused";
                    await _plugin.Downloads.PauseAsync(currentActive.TorrentHash);
                }

                // 2. Запускаем выбранную игру
                item.QueueStatus = "Downloading";

                // 3. Перемещаем её на первое место в списке
                var queue = _plugin.DownloadQueue;
                var currentIndex = queue.IndexOf(item);
                if (currentIndex > 0)
                {
                    queue.RemoveAt(currentIndex);
                    queue.Insert(0, item);
                }

                // 4. Пересчитываем позиции
                _plugin.RecalculateQueuePositions();

                // 5. Возобновляем загрузку в движке
                var startId = await _plugin.EnsureInEngineAsync(item);
                await _plugin.Downloads.ResumeAsync(startId);

                // ✅ 6. ОБНОВЛЯЕМ _activeGameId и _lastActiveGameId (это отсутствовало!)
                _activeGameId = item.GameId.Value;
                _lastActiveGameId = item.GameId.Value;
                _isPaused = false;
                UpdatePauseButtonState();

                // 7. Обновляем UI очереди
                UpdateQueueUI();

                PlayniteApi.Notifications.Add(new NotificationMessage(
                    "Hydra",
                    string.Format(ResourceProvider.GetString("LOC_HydraTorrent_Started"), item.Name),
                    NotificationType.Info));
            }
        }

        private async void BtnQueueRemove_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.DataContext is TorrentResult item)
            {
                if (!item.GameId.HasValue)
                {
                    PlayniteApi.Dialogs.ShowMessage(
                        ResourceProvider.GetString("LOC_HydraTorrent_NoGameId"),
                        ResourceProvider.GetString("LOC_HydraTorrent_Error"));
                    return;
                }

                var confirm = PlayniteApi.Dialogs.ShowMessage(
                    string.Format(ResourceProvider.GetString("LOC_HydraTorrent_ConfirmRemoveFromQueue"), item.Name),
                    ResourceProvider.GetString("LOC_HydraTorrent_RemoveFromQueueTitle"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (confirm != MessageBoxResult.Yes) return;

                try
                {
                    // Removed from the queue: drop it from the engine too (partial files stay on disk,
                    // and re-adding the game later resumes from them).
                    await _plugin.Downloads.RemoveAsync(item.TorrentHash, deleteFiles: false);

                    var queueItem = _plugin.DownloadQueue.FirstOrDefault(q => q.GameId == item.GameId);
                    if (queueItem != null)
                    {
                        _plugin.DownloadQueue.Remove(queueItem);
                        _plugin.RecalculateQueuePositions();
                        _plugin.SaveQueue();

                        if (_coverCache.ContainsKey(item.GameId.Value))
                        {
                            _coverCache.Remove(item.GameId.Value);
                        }
                    }

                    HydraTorrent.LiveStatus.Remove(item.GameId.Value);

                    // ✅ ОБНОВЛЯЕМ UI СРАЗУ
                    UpdateQueueUI();

                    // ✅ АВТОСТАРТ СЛЕДУЮЩЕЙ В ОЧЕРЕДИ (ЭТОГО НЕ ХВАТАЛО!)
                    await _plugin.StartNextInQueueAsync();

                    // ✅ ОБНОВЛЯЕМ UI ПОСЛЕ АВТОСТАРТА
                    UpdateQueueUI();

                    PlayniteApi.Notifications.Add(new NotificationMessage(
                        "Hydra",
                        string.Format(ResourceProvider.GetString("LOC_HydraTorrent_RemovedFromQueue"), item.Name),
                        NotificationType.Info));
                }
                catch (Exception ex)
                {
                    PlayniteApi.Dialogs.ShowErrorMessage($"{ResourceProvider.GetString("LOC_HydraTorrent_Error")}: {ex.Message}", "Hydra");
                }
            }
        }
    }    

    public class SourceFilterItem : INotifyPropertyChanged
    {
        private bool _isSelected;

        public string Name { get; set; }

        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; OnPropertyChanged(); }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    public class BoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return (value is bool b && b) ? Visibility.Visible : Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return (value is Visibility v && v == Visibility.Visible);
        }
    }

    public class InverseBoolConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => !(bool)value;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => !(bool)value;
    }    

    public class ColumnWidthConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is double actualWidth && parameter is string multiplierStr)
            {
                if (double.TryParse(multiplierStr, NumberStyles.Any, CultureInfo.InvariantCulture, out double multiplier))
                {
                    double finalWidth = (actualWidth - 30) * multiplier;
                    return finalWidth < 0 ? 0 : finalWidth;
                }
            }
            return 100;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }
}