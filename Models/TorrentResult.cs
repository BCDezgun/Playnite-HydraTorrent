using System;
using System.Collections.Generic;
using System.Linq;
using HydraTorrent.Models;
using Newtonsoft.Json;

namespace HydraTorrent.Models
{
    public enum RepackType
    {
        Repack,
        Portable,
        Other
    }

    public class TorrentResult
    {
        public string Name { get; set; }
        public string Size { get; set; }
        public string Magnet { get; set; }
        public string Source { get; set; }
        public string Year { get; set; }
        public string GameName { get; set; }
        public string TorrentHash { get; set; }
        public DateTime? UploadDate { get; set; }
        public long SizeBytes { get; set; }

        /// <summary>
        /// Every link the source lists for this release: magnets and direct/hoster links.
        /// </summary>
        public List<string> Uris { get; set; } = new List<string>();

        /// <summary>
        /// The links actually being downloaded (one magnet, or all parts on one hoster).
        /// Empty for entries created before direct downloads existed; <see cref="Magnet"/> is used then.
        /// </summary>
        public List<string> DownloadUris { get; set; } = new List<string>();

        /// <summary>"Torrent" or "Direct" (the option picked at install time).</summary>
        public string ChosenMethod { get; set; }

        /// <summary>
        /// Set when this entry is the user's own Steam copy, installed, launched and removed through Aurelia.
        /// </summary>
        public int? SteamAppId { get; set; }

        [JsonIgnore]
        public bool IsSteamBacked => SteamAppId.HasValue && SteamAppId.Value > 0;

        /// <summary>Version parsed from the title ("v1.2.3 · Build 456"), for display.</summary>
        public string Version { get; set; }

        [JsonIgnore]
        public ReleaseVersion VersionInfo => _versionInfo ?? (_versionInfo = ReleaseVersion.Parse(Name));
        private ReleaseVersion _versionInfo;

        [JsonIgnore]
        public string BaseTitle => _baseTitle ?? (_baseTitle = ReleaseVersion.GetBaseTitle(Name));
        private string _baseTitle;

        /// <summary>"Torrent", "Direct" or "Torrent + Direct" (results list column).</summary>
        [JsonIgnore]
        public string LinkTypes => DownloadOption.DescribeLinkTypes(AllUris);

        /// <summary><see cref="Uris"/>, falling back to the legacy single <see cref="Magnet"/>.</summary>
        [JsonIgnore]
        public IEnumerable<string> AllUris =>
            Uris != null && Uris.Count > 0
                ? Uris
                : (string.IsNullOrEmpty(Magnet) ? Enumerable.Empty<string>() : new[] { Magnet });

        /// <summary>Links to hand to the download engine for this entry.</summary>
        [JsonIgnore]
        public List<string> EffectiveDownloadUris =>
            DownloadUris != null && DownloadUris.Count > 0
                ? DownloadUris
                : (string.IsNullOrEmpty(Magnet) ? new List<string>() : new List<string> { Magnet });

        /// <summary>
        /// Тип раздачи (определяется по названию при поиске)
        /// </summary>
        public RepackType RepackType { get; set; } = RepackType.Other;

        // ────────────────────────────────────────────────────────────────
        // Свойства для системы очереди загрузок
        // ────────────────────────────────────────────────────────────────

        public Guid? GameId { get; set; }              // ID игры в базе Playnite (null до импорта)
        public int QueuePosition { get; set; }         // Позиция в очереди (0 = активная/первая)
        public string QueueStatus { get; set; }        // "Queued", "Downloading", "Paused", "Completed"
        public DateTime? AddedToQueueAt { get; set; }  // Время добавления в очередь

        // ────────────────────────────────────────────────────────────────
        // Свойства для пост-обработки после загрузки
        // ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Путь к папке с загруженными файлами
        /// </summary>
        public string DownloadPath { get; set; }

        /// <summary>
        /// Тип загруженной игры (определяется после завершения загрузки)
        /// </summary>
        public GameType DetectedType { get; set; } = GameType.Unknown;

        /// <summary>
        /// Настроен ли запуск игры в Playnite
        /// </summary>
        public bool IsConfigured { get; set; } = false;

        /// <summary>
        /// Путь к исполняемому файлу (заполняется после анализа)
        /// </summary>
        public string ExecutablePath { get; set; }

        // ────────────────────────────────────────────────────────────────
        // Новые свойства для раздела "Завершённые" и статистики
        // ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Дата и время завершения загрузки
        /// </summary>
        public DateTime? CompletedAt { get; set; }

        /// <summary>
        /// Общий размер загруженных данных в байтах
        /// </summary>
        public long TotalDownloadedBytes { get; set; }

        /// <summary>
        /// Общий размер отданных данных в байтах (для раздачи)
        /// </summary>
        public long TotalUploadedBytes { get; set; }

        /// <summary>
        /// Текущий ratio (соотношение upload/download)
        /// </summary>
        public double SeedRatio { get; set; }

        /// <summary>
        /// Удалён ли торрент из клиента загрузок (файлы сохранены)
        /// </summary>
        public bool IsRemovedFromClient { get; set; } = false;

        /// <summary>
        /// Средняя скорость загрузки в байтах/сек
        /// </summary>
        public long AverageDownloadSpeed { get; set; }

        /// <summary>
        /// Время загрузки (длительность)
        /// </summary>
        public TimeSpan? DownloadDuration { get; set; }        

        // Конструктор по умолчанию для JSON сериализации
        public TorrentResult()
        {
            QueuePosition = -1; // -1 означает "не в очереди"
            QueueStatus = null;
            SizeBytes = 0;
            DetectedType = GameType.Unknown;
            IsConfigured = false;
            IsRemovedFromClient = false;
            SeedRatio = 0;
            TotalDownloadedBytes = 0;
            TotalUploadedBytes = 0;
            AverageDownloadSpeed = 0;
        }

        private static readonly string[] RepackIndicators = new[]
        {
            "repack", "fitgirl", "dodi", "xatab", "elamigos",
            "kaos", "kapitalsin", "cpym", "darkumbra", "skidrow",
            "codex", "plaza", "hoodlum", "razor1911", "flt",
            "gog-freedom", "reloaded", "prophet", "goldberg"
        };

        private static readonly string[] PortableIndicators = new[]
        {
            "portable", "standalone", "[gog]", "[gog] ",
            "[папка игры]", "[папка", "[folder]",
            "no-install", "no install", "pre-installed"
        };

        public static RepackType DetectRepackType(string title)
        {
            if (string.IsNullOrEmpty(title)) return RepackType.Other;

            var lower = title.ToLowerInvariant();

            foreach (var indicator in PortableIndicators)
            {
                if (lower.Contains(indicator))
                    return RepackType.Portable;
            }

            foreach (var indicator in RepackIndicators)
            {
                if (lower.Contains(indicator))
                    return RepackType.Repack;
            }

            return RepackType.Other;
        }
    }
}