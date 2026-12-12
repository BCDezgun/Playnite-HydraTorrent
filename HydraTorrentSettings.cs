using HydraTorrent.Services;
using Playnite.SDK;
using Playnite.SDK.Data;
using System;
using System.Collections.Generic;

namespace HydraTorrent
{
    /// <summary>
    /// Один источник (JSON-файл репаков)
    /// </summary>
    public class SourceEntry
    {
        public string Name { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
    }

    /// <summary>
    /// Пороги ratio для автоудаления торрента
    /// </summary>
    public enum SeedRatioThreshold
    {
        Ratio_0_5 = 0,   // 0.5
        Ratio_1_0 = 1,   // 1.0
        Ratio_1_5 = 2,   // 1.5
        Ratio_2_0 = 3,   // 2.0
        Ratio_3_0 = 4    // 3.0
    }

    /// <summary>Which link to use when a release offers both a torrent and direct downloads.</summary>
    public enum PreferredDownloadMethod
    {
        Ask = 0,
        Torrent = 1,
        Direct = 2
    }

    public class HydraTorrentSettings : ObservableObject
    {
        // ────────────────────────────────────────────────────────────────
        // Built-in download engine (replaces qBittorrent)
        // ────────────────────────────────────────────────────────────────
        private int listenPort = 50412;
        private int maxDownloadRateKiB = 0;
        private int maxUploadRateKiB = 0;
        private int maxConnections = 200;
        private bool enableDht = true;
        private bool enablePortForwarding = true;
        private bool enableLocalPeerDiscovery = true;
        private bool addPublicTrackers = true;
        private int directDownloadConnections = 4;
        private int preferredDownloadMethodIndex = (int)PreferredDownloadMethod.Ask;
        private bool autoExtractArchives = true;
        private bool deleteArchivesAfterExtract = false;

        /// <summary>TCP/UDP port for incoming BitTorrent and DHT traffic.</summary>
        public int ListenPort { get => listenPort; set => SetValue(ref listenPort, Math.Max(0, Math.Min(65535, value))); }

        /// <summary>KiB/s, 0 = unlimited.</summary>
        public int MaxDownloadRateKiB { get => maxDownloadRateKiB; set => SetValue(ref maxDownloadRateKiB, Math.Max(0, value)); }

        /// <summary>KiB/s, 0 = unlimited.</summary>
        public int MaxUploadRateKiB { get => maxUploadRateKiB; set => SetValue(ref maxUploadRateKiB, Math.Max(0, value)); }

        public int MaxConnections { get => maxConnections; set => SetValue(ref maxConnections, Math.Max(10, value)); }
        public bool EnableDht { get => enableDht; set => SetValue(ref enableDht, value); }
        public bool EnablePortForwarding { get => enablePortForwarding; set => SetValue(ref enablePortForwarding, value); }
        public bool EnableLocalPeerDiscovery { get => enableLocalPeerDiscovery; set => SetValue(ref enableLocalPeerDiscovery, value); }
        public bool AddPublicTrackers { get => addPublicTrackers; set => SetValue(ref addPublicTrackers, value); }

        /// <summary>Parallel connections per direct-download file (1–16).</summary>
        public int DirectDownloadConnections
        {
            get => directDownloadConnections;
            set => SetValue(ref directDownloadConnections, Math.Max(1, Math.Min(16, value)));
        }

        /// <summary>Index into <see cref="PreferredDownloadMethod"/> (bound to a ComboBox).</summary>
        public int PreferredDownloadMethodIndex
        {
            get => preferredDownloadMethodIndex;
            set => SetValue(ref preferredDownloadMethodIndex, value);
        }

        [DontSerialize]
        public PreferredDownloadMethod PreferredMethod => (PreferredDownloadMethod)preferredDownloadMethodIndex;

        /// <summary>Extract .zip/.rar/.7z archives after a download, before detecting the game.</summary>
        public bool AutoExtractArchives { get => autoExtractArchives; set => SetValue(ref autoExtractArchives, value); }
        public bool DeleteArchivesAfterExtract { get => deleteArchivesAfterExtract; set => SetValue(ref deleteArchivesAfterExtract, value); }

        // ────────────────────────────────────────────────────────────────
        // Поиск
        // ────────────────────────────────────────────────────────────────
        private bool searchUseRegex = false;
        private bool latestVersionOnly = false;

        /// <summary>Treat the search box as a regular expression matched against release titles.</summary>
        public bool SearchUseRegex { get => searchUseRegex; set => SetValue(ref searchUseRegex, value); }

        /// <summary>Show only the newest version of each game in search results.</summary>
        public bool LatestVersionOnly { get => latestVersionOnly; set => SetValue(ref latestVersionOnly, value); }

        // ────────────────────────────────────────────────────────────────
        // Пути загрузки
        // ────────────────────────────────────────────────────────────────
        private bool useDefaultDownloadPath = true;
        private string defaultDownloadPath = "";

        public bool UseDefaultDownloadPath { get => useDefaultDownloadPath; set => SetValue(ref useDefaultDownloadPath, value); }
        public string DefaultDownloadPath { get => defaultDownloadPath; set => SetValue(ref defaultDownloadPath, value); }

        // ────────────────────────────────────────────────────────────────
        // Источники и история поиска
        // ────────────────────────────────────────────────────────────────
        public List<SourceEntry> Sources { get; set; } = new List<SourceEntry>();
        public List<string> SearchHistory { get; set; } = new List<string>();

        // ────────────────────────────────────────────────────────────────
        // Настройки раздачи (Seeding)
        // ────────────────────────────────────────────────────────────────

        private bool keepSeedingAfterDownload = true;
        private int seedRatioThresholdIndex = (int)SeedRatioThreshold.Ratio_1_0;
        private bool autoRemoveAfterSeedRatio = true;

        /// <summary>
        /// Оставаться на раздаче после завершения загрузки.
        /// Если false - торрент сразу удаляется из клиента (файлы сохраняются).
        /// </summary>
        public bool KeepSeedingAfterDownload
        {
            get => keepSeedingAfterDownload;
            set
            {
                SetValue(ref keepSeedingAfterDownload, value);
                // Если отключаем раздачу, то и автоудаление недоступно
                if (!value)
                {
                    autoRemoveAfterSeedRatio = false;
                    OnPropertyChanged(nameof(AutoRemoveAfterSeedRatio));
                }
            }
        }

        /// <summary>
        /// Индекс выбранного порога ratio (см. SeedRatioThreshold enum)
        /// </summary>
        public int SeedRatioThresholdIndex
        {
            get => seedRatioThresholdIndex;
            set => SetValue(ref seedRatioThresholdIndex, value);
        }

        /// <summary>
        /// Автоматически удалять торрент из клиента при достижении порога ratio.
        /// Файлы игры при этом сохраняются.
        /// </summary>
        public bool AutoRemoveAfterSeedRatio
        {
            get => autoRemoveAfterSeedRatio;
            set
            {
                // Можно включить только если включена раздача
                if (keepSeedingAfterDownload)
                {
                    SetValue(ref autoRemoveAfterSeedRatio, value);
                }
            }
        }

        /// <summary>
        /// Возвращает числовое значение порога ratio
        /// </summary>
        public double GetSeedRatioValue()
        {
            return SeedRatioThresholdIndex switch
            {
                0 => 0.5,
                1 => 1.0,
                2 => 1.5,
                3 => 2.0,
                4 => 3.0,
                _ => 1.0
            };
        }

        // ────────────────────────────────────────────────────────────────
        // SteamGridDB
        // ────────────────────────────────────────────────────────────────
        private string steamGridDbApiKey = "";

        public string SteamGridDbApiKey
        {
            get => steamGridDbApiKey;
            set => SetValue(ref steamGridDbApiKey, value);
        }

        // ────────────────────────────────────────────────────────────────
        // Автозагрузка метаданных
        // ────────────────────────────────────────────────────────────────
        private bool autoDownloadMetadata = true;

        /// <summary>
        /// Автоматически загружать метаданные (Steam + SteamGridDB) после добавления игры
        /// </summary>
        public bool AutoDownloadMetadata
        {
            get => autoDownloadMetadata;
            set
            {
                SetValue(ref autoDownloadMetadata, value);
                if (!value)
                {
                    OnPropertyChanged(nameof(SteamGridDbApiKey));
                }
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Steam without the Steam client (Aurelia), opt-in
        // ────────────────────────────────────────────────────────────────
        private bool enableSteamBackend = false;
        private string aureliaPath = "";
        private string steamLibraryPath = "";

        /// <summary>Install, update, verify, launch and uninstall owned Steam games through Aurelia.</summary>
        public bool EnableSteamBackend { get => enableSteamBackend; set => SetValue(ref enableSteamBackend, value); }

        /// <summary>A user-supplied aurelia.exe; empty uses the pinned copy the plugin downloads.</summary>
        public string AureliaPath { get => aureliaPath; set => SetValue(ref aureliaPath, value ?? ""); }

        /// <summary>Steam library root to install into (holds "steamapps"); empty uses Aurelia's default.</summary>
        public string SteamLibraryPath { get => steamLibraryPath; set => SetValue(ref steamLibraryPath, value ?? ""); }

        private int steamLaunchModeIndex = 0;

        /// <summary>Index into <see cref="Services.Steam.SteamLaunchMode"/> (bound to a ComboBox).</summary>
        public int SteamLaunchModeIndex { get => steamLaunchModeIndex; set => SetValue(ref steamLaunchModeIndex, value); }

        // ────────────────────────────────────────────────────────────────
        // Discord Rich Presence
        // ────────────────────────────────────────────────────────────────
        private bool enableDiscordRichPresence = false;

        /// <summary>
        /// Показывать статус загрузки в Discord
        /// </summary>
        public bool EnableDiscordRichPresence
        {
            get => enableDiscordRichPresence;
            set => SetValue(ref enableDiscordRichPresence, value);
        }
    }

    public class HydraTorrentSettingsViewModel : ObservableObject, ISettings
    {
        private readonly HydraTorrent plugin;
        private HydraTorrentSettings editingClone;
        private HydraTorrentSettings settings;

        public HydraTorrentSettings Settings
        {
            get => settings;
            set { settings = value; OnPropertyChanged(); }
        }

        public HydraTorrentSettingsView SettingsView { get; set; }

        public HydraTorrentSettingsViewModel(HydraTorrent plugin)
        {
            this.plugin = plugin;
            var saved = plugin.LoadPluginSettings<HydraTorrentSettings>();
            Settings = saved ?? new HydraTorrentSettings();
        }

        public void BeginEdit()
        {
            editingClone = Serialization.GetClone(Settings);
        }

        public void CancelEdit()
        {
            Settings = editingClone;
        }

        public void EndEdit()
        {
            // Перед сохранением принудительно забираем данные из UI
            SettingsView?.SaveSources();
            plugin.SavePluginSettings(Settings);

            // Apply speed limits / port / DHT changes to the running engine.
            plugin.ApplyDownloadSettings();
        }

        public bool VerifySettings(out List<string> errors)
        {
            errors = new List<string>();
            if (Settings.ListenPort != 0 && (Settings.ListenPort < 1024 || Settings.ListenPort > 65535))
                errors.Add(ResourceProvider.GetString("LOC_HydraTorrent_InvalidPort"));
            return errors.Count == 0;
        }
    }
}