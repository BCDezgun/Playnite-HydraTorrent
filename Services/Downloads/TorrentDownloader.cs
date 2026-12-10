using MonoTorrent;
using MonoTorrent.Client;
using Newtonsoft.Json;
using Playnite.SDK;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace HydraTorrent.Services.Downloads
{
    /// <summary>
    /// Embedded BitTorrent engine (MonoTorrent): magnet links, DHT, PEX, local peer discovery,
    /// UPnP/NAT-PMP port forwarding and fast resume. Replaces the external qBittorrent client.
    /// </summary>
    public sealed class TorrentDownloader : IDisposable
    {
        /// <summary>Appended to magnets that carry few or no trackers, so peers are found quickly.</summary>
        public static readonly string[] PublicTrackers =
        {
            "udp://tracker.opentrackr.org:1337/announce",
            "udp://open.demonii.com:1337/announce",
            "udp://open.stealth.si:80/announce",
            "udp://tracker.torrent.eu.org:451/announce",
            "udp://exodus.desync.com:6969/announce",
            "udp://explodie.org:6969/announce",
            "udp://tracker.theoks.net:6969/announce",
            "udp://tracker.dler.org:6969/announce",
            "udp://tracker.tiny-vps.com:6969/announce",
            "udp://tracker.moeking.me:6969/announce",
            "udp://opentracker.io:6969/announce",
            "udp://tracker.qu.ax:6969/announce",
            "udp://retracker01-msk-virt.corbina.net:80/announce",
            // HTTP fallbacks for networks that block UDP.
            "http://tracker.opentrackr.org:1337/announce",
            "https://tracker.tamersunion.org:443/announce"
        };

        private class Entry
        {
            public string Id { get; set; }
            public string Magnet { get; set; }
            public string SavePath { get; set; }
            public bool Paused { get; set; }
            public long UploadedBefore { get; set; }
            public long DownloadedBefore { get; set; }

            [JsonIgnore] public TorrentManager Manager { get; set; }
        }

        private readonly ILogger _logger;
        private readonly string _dataDir;
        private readonly string _registryPath;
        private readonly ConcurrentDictionary<string, Entry> _entries =
            new ConcurrentDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _registryLock = new SemaphoreSlim(1, 1);

        private ClientEngine _engine;
        private DownloadEngineOptions _options;

        public TorrentDownloader(string dataDir, DownloadEngineOptions options, ILogger logger)
        {
            _dataDir = Path.Combine(dataDir, "torrent");
            _registryPath = Path.Combine(_dataDir, "torrents.json");
            _options = options ?? new DownloadEngineOptions();
            _logger = logger;
            Directory.CreateDirectory(_dataDir);
        }

        public bool IsRunning => _engine != null && !_engine.Disposed;

        public int? ListeningPort => _options.ListenPort;

        public int DhtNodeCount
        {
            get
            {
                try { return _engine?.Dht?.NodeCount ?? 0; }
                catch { return 0; }
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Lifecycle
        // ────────────────────────────────────────────────────────────────

        public async Task StartAsync()
        {
            if (IsRunning) return;

            _engine = new ClientEngine(BuildSettings(_options));
            _engine.CriticalException += (s, e) => _logger.Error(e.Exception, "[Torrent] Critical engine exception");

            foreach (var entry in LoadRegistry())
            {
                try
                {
                    await AttachAsync(entry).ConfigureAwait(false);
                    if (!entry.Paused)
                        await entry.Manager.StartAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, $"[Torrent] Failed to restore {entry.Id}");
                }
            }

            _logger.Info($"[Torrent] Engine started on port {_options.ListenPort}, {_entries.Count} torrent(s) restored");
        }

        public async Task StopAsync()
        {
            var engine = _engine;
            if (engine == null) return;

            try
            {
                // Stopping writes fast-resume data, so the next start does not re-hash everything.
                await engine.StopAllAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Torrent] StopAll failed: {ex.Message}");
            }

            foreach (var entry in _entries.Values)
            {
                var m = entry.Manager;
                if (m == null) continue;
                entry.UploadedBefore += m.Monitor.DataBytesSent;
                entry.DownloadedBefore += m.Monitor.DataBytesReceived;
            }
            await SaveRegistryAsync().ConfigureAwait(false);

            try { engine.Dispose(); } catch { }
            _engine = null;
            foreach (var entry in _entries.Values) entry.Manager = null;
            _logger.Info("[Torrent] Engine stopped");
        }

        public async Task ApplyOptionsAsync(DownloadEngineOptions options)
        {
            _options = options ?? _options;
            if (!IsRunning) return;

            try
            {
                await _engine.UpdateSettingsAsync(BuildSettings(_options)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "[Torrent] Failed to apply settings");
            }
        }

        private EngineSettings BuildSettings(DownloadEngineOptions o)
        {
            var cache = Path.Combine(_dataDir, "cache");
            Directory.CreateDirectory(cache);

            var b = new EngineSettingsBuilder
            {
                CacheDirectory = cache,
                AutoSaveLoadFastResume = true,
                AutoSaveLoadMagnetLinkMetadata = true,
                AutoSaveLoadDhtCache = true,
                FastResumeMode = FastResumeMode.BestEffort,
                AllowPortForwarding = o.EnablePortForwarding,
                AllowLocalPeerDiscovery = o.EnableLocalPeerDiscovery,
                MaximumConnections = o.MaxConnections,
                MaximumDownloadRate = o.MaxDownloadRateKiB * 1024,
                MaximumUploadRate = o.MaxUploadRateKiB * 1024,

                // Throughput tuning. MonoTorrent's defaults are conservative: only 8 connection attempts
                // in flight, so with the many dead addresses trackers/DHT hand out, finding live peers takes
                // minutes. A 5 MB write cache also makes fast downloads stall on disk writes.
                MaximumHalfOpenConnections = 60,
                // Big writes in one go: matters most for very large games (100 GB+).
                DiskCacheBytes = 256 * 1024 * 1024,
                // Give up on dead addresses after 5 s instead of 10, so live peers are found sooner.
                ConnectionTimeout = TimeSpan.FromSeconds(5),
                // A block requested from a peer that stops answering is re-requested elsewhere after
                // 15 s instead of 40, so one stalled peer doesn't hold pieces back.
                StaleRequestTimeout = TimeSpan.FromSeconds(15),
            };

            b.ListenEndPoints = new Dictionary<string, IPEndPoint>
            {
                { "ipv4", new IPEndPoint(IPAddress.Any, o.ListenPort) },
                { "ipv6", new IPEndPoint(IPAddress.IPv6Any, o.ListenPort) }
            };
            b.DhtEndPoint = o.EnableDht ? new IPEndPoint(IPAddress.Any, o.ListenPort) : null;

            return b.ToSettings();
        }

        // ────────────────────────────────────────────────────────────────
        // Add / remove
        // ────────────────────────────────────────────────────────────────

        public static string GetId(string magnet)
        {
            return MagnetLink.TryParse(magnet, out var link)
                ? link.InfoHashes.V1OrV2.ToHex().ToLowerInvariant()
                : null;
        }

        public async Task<string> AddAsync(string magnet, string savePath, bool startPaused)
        {
            if (!IsRunning) throw new InvalidOperationException("Torrent engine is not running");
            if (!MagnetLink.TryParse(magnet, out var link))
                throw new ArgumentException("Invalid magnet link");

            var id = link.InfoHashes.V1OrV2.ToHex().ToLowerInvariant();

            if (_entries.TryGetValue(id, out var existing))
            {
                // Same torrent again: just honour the requested run state.
                if (startPaused) await PauseAsync(id).ConfigureAwait(false);
                else await ResumeAsync(id).ConfigureAwait(false);
                return id;
            }

            Directory.CreateDirectory(savePath);

            var entry = new Entry { Id = id, Magnet = magnet, SavePath = savePath, Paused = startPaused };
            await AttachAsync(entry).ConfigureAwait(false);
            await SaveRegistryAsync().ConfigureAwait(false);

            if (!startPaused)
                await entry.Manager.StartAsync().ConfigureAwait(false);

            _logger.Info($"[Torrent] Added {link.Name ?? id} → {savePath} (paused={startPaused})");
            return id;
        }

        private async Task AttachAsync(Entry entry)
        {
            var link = MagnetLink.Parse(entry.Magnet);

            if (_options.AddPublicTrackers)
            {
                var announce = (link.AnnounceUrls ?? new List<string>()).ToList();
                foreach (var tr in PublicTrackers)
                    if (!announce.Contains(tr, StringComparer.OrdinalIgnoreCase))
                        announce.Add(tr);
                link = new MagnetLink(link.InfoHashes, link.Name, announce, link.Webseeds, link.Size);
            }

            var torrentSettings = new TorrentSettingsBuilder
            {
                AllowDht = _options.EnableDht,
                AllowPeerExchange = true,
                CreateContainingDirectory = true,
                // Default is 60 peers per torrent; let one download use the whole engine budget.
                MaximumConnections = _options.MaxConnections,
                // Peers send most to those who send to them (tit-for-tat). The default of 8 upload slots
                // wastes a fast upload line; 30 earns more peers' unchoke, i.e. faster downloads. With a
                // low upload limit set, more slots would only split it thinner, so keep the default.
                UploadSlots = _options.MaxUploadRateKiB == 0 || _options.MaxUploadRateKiB >= 2048 ? 30 : 8
            }.ToSettings();

            // If the engine already knows this torrent (re-add after a removal race), reuse it.
            var manager = _engine.Torrents.FirstOrDefault(t => t.InfoHashes.Equals(link.InfoHashes));
            if (manager == null)
                manager = await _engine.AddAsync(link, entry.SavePath, torrentSettings).ConfigureAwait(false);

            entry.Manager = manager;
            _entries[entry.Id] = entry;
        }

        public async Task RemoveAsync(string id, bool deleteFiles)
        {
            if (!_entries.TryRemove(id, out var entry)) return;

            var m = entry.Manager;
            if (m != null && _engine != null)
            {
                try
                {
                    if (m.State != TorrentState.Stopped)
                        await m.StopAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    await _engine.RemoveAsync(m, deleteFiles
                        ? RemoveMode.CacheDataAndDownloadedData
                        : RemoveMode.CacheDataOnly).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, $"[Torrent] Remove failed for {id}");
                }

                // MonoTorrent removes files, but leaves the (now empty) torrent folder behind.
                if (deleteFiles) TryDeleteEmptyDirectory(m.ContainingDirectory, entry.SavePath);
            }

            await SaveRegistryAsync().ConfigureAwait(false);
            _logger.Info($"[Torrent] Removed {id} (deleteFiles={deleteFiles})");
        }

        // ────────────────────────────────────────────────────────────────
        // Pause / resume
        // ────────────────────────────────────────────────────────────────

        public async Task PauseAsync(string id)
        {
            if (!_entries.TryGetValue(id, out var entry)) return;
            entry.Paused = true;
            var m = entry.Manager;
            // Stop (not Pause) so connections and file handles are released while queued.
            if (m != null && m.State != TorrentState.Stopped && m.State != TorrentState.Stopping)
                await m.StopAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            await SaveRegistryAsync().ConfigureAwait(false);
        }

        public async Task ResumeAsync(string id)
        {
            if (!_entries.TryGetValue(id, out var entry)) return;
            entry.Paused = false;
            var m = entry.Manager;
            if (m != null)
            {
                if (m.State == TorrentState.Stopping)
                {
                    for (int i = 0; i < 50 && m.State == TorrentState.Stopping; i++)
                        await Task.Delay(100).ConfigureAwait(false);
                }
                if (m.State == TorrentState.Stopped || m.State == TorrentState.Paused || m.State == TorrentState.Error)
                    await m.StartAsync().ConfigureAwait(false);
            }
            await SaveRegistryAsync().ConfigureAwait(false);
        }

        // ────────────────────────────────────────────────────────────────
        // Status
        // ────────────────────────────────────────────────────────────────

        public bool Contains(string id) => id != null && _entries.ContainsKey(id);

        public IEnumerable<DownloadStatus> GetAll() =>
            _entries.Values.Select(ToStatus).Where(s => s != null).ToList();

        public DownloadStatus Get(string id) =>
            id != null && _entries.TryGetValue(id, out var e) ? ToStatus(e) : null;

        public IList<DownloadFile> GetFiles(string id)
        {
            if (id == null || !_entries.TryGetValue(id, out var e) || e.Manager == null || !e.Manager.HasMetadata)
                return new List<DownloadFile>();

            var m = e.Manager;
            var multi = m.Files.Count > 1;
            return m.Files.Select(f => new DownloadFile
            {
                // Same shape qBittorrent used: "<torrent root>/<path inside torrent>"
                Name = multi ? $"{m.Torrent.Name}/{f.Path.Replace('\\', '/')}" : f.Path.Replace('\\', '/'),
                Size = f.Length
            }).ToList();
        }

        private DownloadStatus ToStatus(Entry e)
        {
            var m = e.Manager;
            if (m == null)
            {
                return new DownloadStatus
                {
                    Id = e.Id, Kind = DownloadKind.Torrent, Name = e.Id, SavePath = e.SavePath,
                    State = e.Paused ? DownloadState.Paused : DownloadState.Error,
                    Error = e.Paused ? null : "Engine not running"
                };
            }

            long? total = m.HasMetadata ? m.Torrent.Size : (long?)null;
            double progress = Math.Max(0, Math.Min(1, m.Progress / 100.0));
            long downloaded = total.HasValue ? (long)(total.Value * progress) : 0;
            long uploaded = e.UploadedBefore + m.Monitor.DataBytesSent;
            long dlRate = m.Monitor.DownloadRate;
            long ulRate = m.Monitor.UploadRate;

            TimeSpan? eta = null;
            if (total.HasValue && dlRate > 0 && progress < 1)
                eta = TimeSpan.FromSeconds((total.Value - downloaded) / (double)dlRate);

            string contentPath = e.SavePath;
            if (m.HasMetadata)
            {
                contentPath = m.Files.Count == 1
                    ? m.Files[0].FullPath
                    : m.ContainingDirectory;
            }

            return new DownloadStatus
            {
                Id = e.Id,
                Kind = DownloadKind.Torrent,
                Name = m.Torrent?.Name ?? m.MagnetLink?.Name ?? e.Id,
                SavePath = e.SavePath,
                ContentPath = contentPath,
                State = MapState(m, dlRate),
                Progress = progress,
                DownloadSpeed = dlRate,
                UploadSpeed = ulRate,
                TotalSize = total,
                Downloaded = downloaded,
                Uploaded = uploaded,
                Ratio = total.HasValue && total.Value > 0 ? uploaded / (double)total.Value : 0,
                EstimatedTime = eta,
                Seeds = m.Peers.Seeds,
                Peers = m.Peers.Leechs,
                Error = m.Error?.Exception?.Message
            };
        }

        private static DownloadState MapState(TorrentManager m, long dlRate)
        {
            switch (m.State)
            {
                case TorrentState.Metadata:
                    return DownloadState.Metadata;
                case TorrentState.Hashing:
                case TorrentState.FetchingHashes:
                case TorrentState.Starting:
                    return DownloadState.Checking;
                case TorrentState.Downloading:
                    return dlRate > 0 || m.OpenConnections > 0 ? DownloadState.Downloading : DownloadState.Stalled;
                case TorrentState.Seeding:
                    return DownloadState.Seeding;
                case TorrentState.Error:
                    return DownloadState.Error;
                case TorrentState.Stopped:
                case TorrentState.Stopping:
                case TorrentState.Paused:
                case TorrentState.HashingPaused:
                default:
                    return m.Complete ? DownloadState.Completed : DownloadState.Paused;
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Persistence
        // ────────────────────────────────────────────────────────────────

        private List<Entry> LoadRegistry()
        {
            try
            {
                if (!File.Exists(_registryPath)) return new List<Entry>();
                return JsonConvert.DeserializeObject<List<Entry>>(File.ReadAllText(_registryPath))
                       ?? new List<Entry>();
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "[Torrent] Failed to read registry");
                return new List<Entry>();
            }
        }

        private async Task SaveRegistryAsync()
        {
            await _registryLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var json = JsonConvert.SerializeObject(_entries.Values.ToList(), Formatting.Indented);
                var tmp = _registryPath + ".tmp";
                File.WriteAllText(tmp, json);
                if (File.Exists(_registryPath)) File.Replace(tmp, _registryPath, null);
                else File.Move(tmp, _registryPath);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "[Torrent] Failed to save registry");
            }
            finally
            {
                _registryLock.Release();
            }
        }

        private static void TryDeleteEmptyDirectory(string dir, string stopAt)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                if (string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Path.GetFullPath(stopAt).TrimEnd('\\'),
                        StringComparison.OrdinalIgnoreCase)) return;
                foreach (var sub in Directory.GetDirectories(dir))
                    TryDeleteEmptyDirectory(sub, stopAt);
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
            }
            catch { }
        }

        public void Dispose()
        {
            try { StopAsync().Wait(TimeSpan.FromSeconds(15)); } catch { }
        }
    }
}
