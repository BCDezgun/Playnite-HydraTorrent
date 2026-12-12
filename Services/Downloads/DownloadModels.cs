using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace HydraTorrent.Services.Downloads
{
    public enum DownloadKind
    {
        Torrent,
        Direct,
        /// <summary>A Steam install/update/verify run through Aurelia.</summary>
        Steam
    }

    public enum DownloadState
    {
        /// <summary>Resolving a hoster page into a direct file link.</summary>
        Resolving,
        /// <summary>Fetching torrent metadata from peers (magnet link without .torrent).</summary>
        Metadata,
        /// <summary>Verifying data already on disk.</summary>
        Checking,
        Downloading,
        /// <summary>Running but nothing is being received.</summary>
        Stalled,
        Paused,
        Seeding,
        Completed,
        Error
    }

    /// <summary>
    /// Snapshot of a single download, whether it is a torrent or a direct (HTTP) download.
    /// <see cref="Progress"/> is in the 0..1 range, like the rest of the plugin expects.
    /// </summary>
    public class DownloadStatus
    {
        public string Id { get; set; }
        public DownloadKind Kind { get; set; }
        public string Name { get; set; }
        public string SavePath { get; set; }

        /// <summary>Folder (or single file) that holds the downloaded content.</summary>
        public string ContentPath { get; set; }

        public DownloadState State { get; set; }
        public double Progress { get; set; }
        public long DownloadSpeed { get; set; }
        public long UploadSpeed { get; set; }
        public long? TotalSize { get; set; }
        public long? Downloaded { get; set; }
        public long? Uploaded { get; set; }
        public double Ratio { get; set; }
        public TimeSpan? EstimatedTime { get; set; }
        public int? Seeds { get; set; }
        public int? Peers { get; set; }
        public string Error { get; set; }

        public bool IsPaused => State == DownloadState.Paused;
        public bool IsComplete => Progress >= 1.0 || State == DownloadState.Seeding || State == DownloadState.Completed;

        /// <summary>
        /// True while the download is actively doing work (used for the "Загрузка" status text).
        /// </summary>
        public bool IsActive =>
            State == DownloadState.Downloading ||
            State == DownloadState.Metadata ||
            State == DownloadState.Resolving ||
            State == DownloadState.Checking ||
            State == DownloadState.Stalled;
    }

    public class DownloadFile
    {
        /// <summary>Path relative to <see cref="DownloadStatus.SavePath"/>, using '/' separators.</summary>
        public string Name { get; set; }
        public long Size { get; set; }
    }

    public class DownloadRequest
    {
        /// <summary>
        /// A single magnet link, or one or more http(s) links (all parts of one release, same hoster).
        /// </summary>
        public List<string> Uris { get; set; } = new List<string>();
        public string SavePath { get; set; }
        public string DisplayName { get; set; }
        public bool StartPaused { get; set; }
    }

    public interface IDownloadClient : IDisposable
    {
        bool IsRunning { get; }

        Task StartAsync();
        Task StopAsync();

        /// <summary>Adds a download and returns its id (lower-case info-hash for torrents).</summary>
        Task<string> AddAsync(DownloadRequest request);

        bool Contains(string id);
        IList<DownloadStatus> GetAll();
        DownloadStatus Get(string id);
        IList<DownloadFile> GetFiles(string id);

        Task PauseAsync(string id);
        Task ResumeAsync(string id);
        Task RemoveAsync(string id, bool deleteFiles);
    }

    /// <summary>Engine options derived from the plugin settings.</summary>
    public class DownloadEngineOptions
    {
        public int ListenPort { get; set; } = 50412;
        public int MaxDownloadRateKiB { get; set; }
        public int MaxUploadRateKiB { get; set; }
        public int MaxConnections { get; set; } = 200;
        public bool EnableDht { get; set; } = true;
        public bool EnablePortForwarding { get; set; } = true;
        public bool EnableLocalPeerDiscovery { get; set; } = true;
        public bool AddPublicTrackers { get; set; } = true;
        public int DirectConnections { get; set; } = 4;

        public static DownloadEngineOptions From(HydraTorrentSettings s)
        {
            return new DownloadEngineOptions
            {
                ListenPort = s.ListenPort,
                MaxDownloadRateKiB = Math.Max(0, s.MaxDownloadRateKiB),
                MaxUploadRateKiB = Math.Max(0, s.MaxUploadRateKiB),
                MaxConnections = s.MaxConnections <= 0 ? 200 : s.MaxConnections,
                EnableDht = s.EnableDht,
                EnablePortForwarding = s.EnablePortForwarding,
                EnableLocalPeerDiscovery = s.EnableLocalPeerDiscovery,
                AddPublicTrackers = s.AddPublicTrackers,
                DirectConnections = Math.Max(1, Math.Min(16, s.DirectDownloadConnections))
            };
        }
    }
}
