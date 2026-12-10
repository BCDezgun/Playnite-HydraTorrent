using HydraTorrent.Services.Downloads.Hosters;
using Newtonsoft.Json;
using Playnite.SDK;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HydraTorrent.Services.Downloads
{
    /// <summary>
    /// Direct (HTTP/HTTPS) downloads with hoster link resolution, parallel range requests,
    /// dynamic segment splitting and resume across pauses and restarts.
    /// </summary>
    public sealed class HttpDownloader : IDisposable
    {
        private const long MinSplitBytes = 4L * 1024 * 1024;
        private const int BufferSize = 128 * 1024;
        private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

        // ────────────────────────────────────────────────────────────────
        // Persisted state
        // ────────────────────────────────────────────────────────────────

        private class Segment
        {
            public long Start;
            /// <summary>Inclusive. Shrinks when the segment is split to feed an idle connection.</summary>
            public long End;
            public long Done;
            [JsonIgnore] public bool Active;
        }

        private class FileEntry
        {
            public string SourceUri { get; set; }
            public int Index { get; set; }
            public string FileName { get; set; }
            public long? Size { get; set; }
            public bool Ranged { get; set; }
            public bool Completed { get; set; }
            public List<Segment> Segments { get; set; } = new List<Segment>();

            [JsonIgnore] public string Url { get; set; }
            [JsonIgnore] public Dictionary<string, string> Headers { get; set; } = new Dictionary<string, string>();

            [JsonIgnore]
            public long DoneBytes
            {
                get
                {
                    if (Completed) return Size ?? 0;
                    var segs = Segments;
                    if (segs == null) return 0;
                    long sum = 0;
                    lock (segs)
                        foreach (var s in segs) sum += Interlocked.Read(ref s.Done);
                    return sum;
                }
            }
        }

        private class Entry
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string SavePath { get; set; }
            public string Folder { get; set; }
            public List<string> SourceUris { get; set; } = new List<string>();
            public bool Paused { get; set; }
            public bool Completed { get; set; }
            public string Error { get; set; }
            public List<FileEntry> Files { get; set; } = new List<FileEntry>();

            [JsonIgnore] public CancellationTokenSource Cts;
            [JsonIgnore] public Task RunTask;
            [JsonIgnore] public DownloadState State = DownloadState.Paused;
            [JsonIgnore] public readonly RateMeter Rate = new RateMeter();
        }

        private class LinkExpiredException : Exception
        {
            public LinkExpiredException(string message) : base(message) { }
        }

        /// <summary>Bytes/second over a short sliding window.</summary>
        private class RateMeter
        {
            private long _total;
            private long _lastDataTicks;
            private readonly Queue<KeyValuePair<long, long>> _samples = new Queue<KeyValuePair<long, long>>();
            private static readonly Stopwatch Clock = Stopwatch.StartNew();

            public void Add(int bytes)
            {
                Interlocked.Add(ref _total, bytes);
                Interlocked.Exchange(ref _lastDataTicks, Clock.ElapsedTicks);
            }

            public TimeSpan SinceLastData =>
                TimeSpan.FromSeconds((Clock.ElapsedTicks - Interlocked.Read(ref _lastDataTicks)) / (double)Stopwatch.Frequency);

            public long BytesPerSecond
            {
                get
                {
                    lock (_samples)
                    {
                        long now = Clock.ElapsedTicks;
                        long total = Interlocked.Read(ref _total);
                        _samples.Enqueue(new KeyValuePair<long, long>(now, total));
                        while (_samples.Count > 1 && now - _samples.Peek().Key > Stopwatch.Frequency * 3)
                            _samples.Dequeue();

                        var oldest = _samples.Peek();
                        double seconds = (now - oldest.Key) / (double)Stopwatch.Frequency;
                        return seconds < 0.25 ? 0 : (long)((total - oldest.Value) / seconds);
                    }
                }
            }

            public void Reset()
            {
                lock (_samples) _samples.Clear();
            }
        }

        // ────────────────────────────────────────────────────────────────

        private readonly ILogger _logger;
        private readonly string _registryPath;
        private readonly ConcurrentDictionary<string, Entry> _entries =
            new ConcurrentDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        private readonly object _saveLock = new object();
        private readonly HttpClient _http;
        private DownloadEngineOptions _options;
        private Timer _saveTimer;
        private bool _running;

        public HttpDownloader(string dataDir, DownloadEngineOptions options, ILogger logger)
        {
            var dir = Path.Combine(dataDir, "direct");
            Directory.CreateDirectory(dir);
            _registryPath = Path.Combine(dir, "downloads.json");
            _options = options ?? new DownloadEngineOptions();
            _logger = logger;

            ServicePointManager.DefaultConnectionLimit = Math.Max(ServicePointManager.DefaultConnectionLimit, 128);
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                // Byte ranges must refer to the raw entity, never a decompressed stream.
                AutomaticDecompression = DecompressionMethods.None,
                // Hoster cookies (e.g. Gofile's accountToken) are sent as explicit headers.
                UseCookies = false,
                MaxConnectionsPerServer = 64
            };
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(HosterResolver.BrowserUserAgent);
        }

        public static string GetId(IEnumerable<string> uris)
        {
            var key = string.Join("\n", uris.Select(u => u.Trim()));
            using (var sha = SHA1.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(key));
                return "dl_" + BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        public static bool IsDirectId(string id) => id != null && id.StartsWith("dl_", StringComparison.OrdinalIgnoreCase);

        // ────────────────────────────────────────────────────────────────
        // Lifecycle
        // ────────────────────────────────────────────────────────────────

        public Task StartAsync()
        {
            if (_running) return Task.CompletedTask;
            _running = true;

            foreach (var e in LoadRegistry())
            {
                e.State = e.Completed ? DownloadState.Completed : DownloadState.Paused;
                _entries[e.Id] = e;
                if (!e.Paused && !e.Completed) Run(e);
            }

            _saveTimer = new Timer(_ => { if (_entries.Values.Any(x => x.RunTask != null)) SaveRegistry(); },
                null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));

            _logger.Info($"[Direct] Started, {_entries.Count} download(s) restored");
            return Task.CompletedTask;
        }

        public async Task StopAsync()
        {
            if (!_running) return;
            _running = false;
            _saveTimer?.Dispose();
            _saveTimer = null;

            // Keep the user's intent (Paused flag) so running downloads resume on next start.
            var tasks = _entries.Values.Select(StopRunAsync).ToArray();
            await Task.WhenAll(tasks).ConfigureAwait(false);
            SaveRegistry();
            _logger.Info("[Direct] Stopped");
        }

        public void ApplyOptions(DownloadEngineOptions options)
        {
            _options = options ?? _options;
        }

        // ────────────────────────────────────────────────────────────────
        // Public operations
        // ────────────────────────────────────────────────────────────────

        public Task<string> AddAsync(DownloadRequest request)
        {
            var uris = request.Uris.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).ToList();
            if (uris.Count == 0) throw new ArgumentException("No download links");

            var id = GetId(uris);
            if (_entries.TryGetValue(id, out var existing))
            {
                if (request.StartPaused) _ = PauseAsync(id);
                else _ = ResumeAsync(id);
                return Task.FromResult(id);
            }

            var name = SanitizeFileName(request.DisplayName);
            if (string.IsNullOrWhiteSpace(name)) name = "Download-" + id.Substring(3, 8);

            var e = new Entry
            {
                Id = id,
                Name = request.DisplayName ?? name,
                SavePath = request.SavePath,
                Folder = Path.Combine(request.SavePath, name),
                SourceUris = uris,
                Paused = request.StartPaused,
                State = DownloadState.Paused
            };

            _entries[id] = e;
            SaveRegistry();
            if (!e.Paused) Run(e);

            _logger.Info($"[Direct] Added {e.Name}: {uris.Count} link(s) → {e.Folder} (paused={e.Paused})");
            return Task.FromResult(id);
        }

        public async Task PauseAsync(string id)
        {
            if (!_entries.TryGetValue(id, out var e)) return;
            e.Paused = true;
            await StopRunAsync(e).ConfigureAwait(false);
            if (!e.Completed) e.State = DownloadState.Paused;
            SaveRegistry();
        }

        public Task ResumeAsync(string id)
        {
            if (!_entries.TryGetValue(id, out var e)) return Task.CompletedTask;
            e.Paused = false;
            if (!e.Completed && e.RunTask == null) Run(e);
            SaveRegistry();
            return Task.CompletedTask;
        }

        public async Task RemoveAsync(string id, bool deleteFiles)
        {
            if (!_entries.TryRemove(id, out var e)) return;
            await StopRunAsync(e).ConfigureAwait(false);
            SaveRegistry();

            if (deleteFiles) TryDeleteFolder(e);
            _logger.Info($"[Direct] Removed {e.Name} (deleteFiles={deleteFiles})");
        }

        public bool Contains(string id) => id != null && _entries.ContainsKey(id);

        public IEnumerable<DownloadStatus> GetAll() => _entries.Values.Select(ToStatus).ToList();

        public DownloadStatus Get(string id) =>
            id != null && _entries.TryGetValue(id, out var e) ? ToStatus(e) : null;

        public IList<DownloadFile> GetFiles(string id)
        {
            if (id == null || !_entries.TryGetValue(id, out var e)) return new List<DownloadFile>();
            var folderName = Path.GetFileName(e.Folder);
            return e.Files
                .Where(f => !string.IsNullOrEmpty(f.FileName))
                .Select(f => new DownloadFile { Name = $"{folderName}/{f.FileName}", Size = f.Size ?? 0 })
                .ToList();
        }

        private DownloadStatus ToStatus(Entry e)
        {
            var files = e.Files.ToList();
            bool sizesKnown = files.Count > 0 && files.All(f => f.Size.HasValue) &&
                              files.Count >= e.SourceUris.Count;
            long? total = sizesKnown ? files.Sum(f => f.Size.Value) : (long?)null;
            long done = files.Sum(f => f.DoneBytes);
            long rate = e.RunTask != null ? e.Rate.BytesPerSecond : 0;

            // Never report 1.0 until the entry is finalized: the last file may still be an open
            // .part, and consumers (monitor, setup) treat Progress >= 1 as "complete".
            double progress = e.Completed ? 1.0
                : total.HasValue && total.Value > 0 ? Math.Min(0.999, done / (double)total.Value)
                : 0;

            var state = e.State;
            if (state == DownloadState.Downloading && rate == 0 && e.Rate.SinceLastData > TimeSpan.FromSeconds(15))
                state = DownloadState.Stalled;

            TimeSpan? eta = null;
            if (total.HasValue && rate > 0 && !e.Completed)
                eta = TimeSpan.FromSeconds(Math.Max(0, total.Value - done) / (double)rate);

            return new DownloadStatus
            {
                Id = e.Id,
                Kind = DownloadKind.Direct,
                Name = e.Name,
                SavePath = e.SavePath,
                ContentPath = e.Folder,
                State = state,
                Progress = progress,
                DownloadSpeed = rate,
                UploadSpeed = 0,
                TotalSize = total,
                Downloaded = done,
                Uploaded = 0,
                Ratio = 0,
                EstimatedTime = eta,
                Seeds = null,
                Peers = null,
                Error = e.Error
            };
        }

        // ────────────────────────────────────────────────────────────────
        // Download loop
        // ────────────────────────────────────────────────────────────────

        private void Run(Entry e)
        {
            if (!_running || e.RunTask != null) return;
            e.Cts = new CancellationTokenSource();
            e.Error = null;
            e.Rate.Reset();
            var ct = e.Cts.Token;
            e.RunTask = Task.Run(() => RunAsync(e, ct));
        }

        private async Task StopRunAsync(Entry e)
        {
            var task = e.RunTask;
            if (task == null) return;
            try { e.Cts?.Cancel(); } catch { }
            try { await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(15))).ConfigureAwait(false); } catch { }
        }

        private async Task RunAsync(Entry e, CancellationToken ct)
        {
            try
            {
                e.State = DownloadState.Resolving;
                await ResolveAllAsync(e, ct).ConfigureAwait(false);
                SaveRegistry();

                e.State = DownloadState.Downloading;
                Directory.CreateDirectory(e.Folder);

                foreach (var file in e.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (file.Completed && File.Exists(Path.Combine(e.Folder, file.FileName))) continue;
                    file.Completed = false;

                    await DownloadFileWithRetryAsync(e, file, ct).ConfigureAwait(false);
                    file.Completed = true;
                    SaveRegistry();
                }

                e.Completed = true;
                e.State = DownloadState.Completed;
                _logger.Info($"[Direct] Completed {e.Name}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                e.State = DownloadState.Paused;
            }
            catch (Exception ex)
            {
                e.State = DownloadState.Error;
                e.Error = ex.Message;
                _logger.Error(ex, $"[Direct] {e.Name} failed");
            }
            finally
            {
                e.RunTask = null;
                SaveRegistry();
            }
        }

        private async Task ResolveAllAsync(Entry e, CancellationToken ct)
        {
            var resolved = new List<FileEntry>();

            foreach (var source in e.SourceUris)
            {
                ct.ThrowIfCancellationRequested();
                var known = e.Files.Where(f => f.SourceUri == source).OrderBy(f => f.Index).ToList();

                // Finished parts never need a fresh link.
                if (known.Count > 0 && known.All(f => f.Completed && File.Exists(Path.Combine(e.Folder, f.FileName ?? ""))))
                {
                    resolved.AddRange(known);
                    continue;
                }

                var files = await HosterResolver.ResolveAsync(source, ct).ConfigureAwait(false);
                for (int i = 0; i < files.Count; i++)
                {
                    var rf = files[i];
                    var fe = known.FirstOrDefault(f => f.Index == i) ?? new FileEntry { SourceUri = source, Index = i };
                    fe.Url = rf.Url;
                    fe.Headers = rf.Headers ?? new Dictionary<string, string>();
                    if (string.IsNullOrEmpty(fe.FileName) && !string.IsNullOrEmpty(rf.FileName))
                        fe.FileName = SanitizeFileName(rf.FileName);

                    if (!fe.Completed)
                        await ProbeAsync(fe, rf.Size, ct).ConfigureAwait(false);

                    resolved.Add(fe);
                }
            }

            // Give every file a unique, non-empty name inside the download folder.
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < resolved.Count; i++)
            {
                var f = resolved[i];
                if (string.IsNullOrEmpty(f.FileName)) f.FileName = $"file{i + 1:D3}.bin";
                var name = f.FileName;
                int n = 2;
                while (!used.Add(name))
                    name = $"{Path.GetFileNameWithoutExtension(f.FileName)} ({n++}){Path.GetExtension(f.FileName)}";
                f.FileName = name;
            }

            e.Files = resolved;
        }

        private HttpRequestMessage NewRequest(FileEntry f, long? from = null, long? to = null)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, f.Url);
            foreach (var h in f.Headers)
                req.Headers.TryAddWithoutValidation(h.Key, h.Value);
            if (from.HasValue)
                req.Headers.Range = new RangeHeaderValue(from, to);
            return req;
        }

        /// <summary>Learns size, range support and file name with a 1-byte range request.</summary>
        private async Task ProbeAsync(FileEntry f, long? hintedSize, CancellationToken ct)
        {
            using (var req = NewRequest(f, 0, 0))
            using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if ((int)resp.StatusCode == 404 || (int)resp.StatusCode == 410)
                    throw new HosterException($"File not found on {resp.RequestMessage.RequestUri.Host} ({(int)resp.StatusCode})");
                if (!resp.IsSuccessStatusCode)
                    throw new HosterException($"{(int)resp.StatusCode} {resp.ReasonPhrase} from {resp.RequestMessage.RequestUri.Host}");

                var media = resp.Content.Headers.ContentType?.MediaType;
                if (media != null && media.Equals("text/html", StringComparison.OrdinalIgnoreCase))
                    throw new HosterException(
                        $"{resp.RequestMessage.RequestUri.Host} returned a web page instead of a file (unsupported host, captcha or expired link)");

                long? total = null;
                bool ranged = false;
                if (resp.StatusCode == HttpStatusCode.PartialContent && resp.Content.Headers.ContentRange?.Length != null)
                {
                    total = resp.Content.Headers.ContentRange.Length;
                    ranged = true;
                }
                else if (resp.StatusCode == HttpStatusCode.OK)
                {
                    total = resp.Content.Headers.ContentLength;
                }

                total = total ?? hintedSize;

                if (string.IsNullOrEmpty(f.FileName))
                {
                    var cd = resp.Content.Headers.ContentDisposition;
                    var name = cd?.FileNameStar ?? cd?.FileName;
                    if (string.IsNullOrWhiteSpace(name))
                        name = Uri.UnescapeDataString(Path.GetFileName(resp.RequestMessage.RequestUri.AbsolutePath) ?? "");
                    f.FileName = SanitizeFileName(name?.Trim('"'));
                }

                // The remote file changed since we started: discard partial progress.
                if (f.Size.HasValue && total.HasValue && f.Size.Value != total.Value)
                    f.Segments = new List<Segment>();

                f.Size = total;
                f.Ranged = ranged && total.HasValue && total.Value > 0;
            }
        }

        private async Task DownloadFileWithRetryAsync(Entry e, FileEntry f, CancellationToken ct)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    await DownloadFileAsync(e, f, ct).ConfigureAwait(false);
                    return;
                }
                catch (LinkExpiredException ex) when (attempt < 2)
                {
                    _logger.Warn($"[Direct] {f.FileName}: {ex.Message}; resolving the link again");
                    var files = await HosterResolver.ResolveAsync(f.SourceUri, ct).ConfigureAwait(false);
                    var rf = files.ElementAtOrDefault(f.Index) ?? throw new HosterException("Link no longer contains this file");
                    f.Url = rf.Url;
                    f.Headers = rf.Headers ?? new Dictionary<string, string>();
                }
            }
        }

        private async Task DownloadFileAsync(Entry e, FileEntry f, CancellationToken ct)
        {
            var finalPath = Path.Combine(e.Folder, f.FileName);
            var partPath = finalPath + ".part";

            if (f.Ranged && f.Size.HasValue)
            {
                bool fresh = f.Segments == null || f.Segments.Count == 0 || !File.Exists(partPath);
                if (fresh) f.Segments = CreateSegments(f.Size.Value, _options.DirectConnections);

                using (var fs = new FileStream(partPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite))
                {
                    if (fs.Length != f.Size.Value) fs.SetLength(f.Size.Value);
                }

                await RunSegmentsAsync(e, f, partPath, ct).ConfigureAwait(false);
            }
            else
            {
                // No range support: one stream from the beginning (cannot resume).
                f.Segments = new List<Segment> { new Segment { Start = 0, End = (f.Size ?? long.MaxValue) - 1 } };
                using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { }
                await DownloadSegmentAsync(e, f, f.Segments[0], partPath, allowFullBody: true, ct).ConfigureAwait(false);
            }

            if (f.Size.HasValue)
            {
                var actual = new FileInfo(partPath).Length;
                if (actual != f.Size.Value)
                    throw new IOException($"{f.FileName}: expected {f.Size.Value} bytes but got {actual}");
            }
            else
            {
                f.Size = new FileInfo(partPath).Length;
            }

            if (File.Exists(finalPath)) File.Delete(finalPath);
            File.Move(partPath, finalPath);
            f.Segments = new List<Segment>();
        }

        private static List<Segment> CreateSegments(long size, int connections)
        {
            int count = (int)Math.Max(1, Math.Min(connections, size / MinSplitBytes));
            long chunk = size / count;
            var list = new List<Segment>();
            for (int i = 0; i < count; i++)
            {
                long start = i * chunk;
                long end = i == count - 1 ? size - 1 : start + chunk - 1;
                list.Add(new Segment { Start = start, End = end });
            }
            return list;
        }

        private async Task RunSegmentsAsync(Entry e, FileEntry f, string partPath, CancellationToken ct)
        {
            var segs = f.Segments;
            using (var failCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                async Task Worker()
                {
                    while (true)
                    {
                        Segment seg;
                        lock (segs)
                        {
                            seg = segs.FirstOrDefault(s => !s.Active && s.Start + s.Done <= s.End) ?? SplitLargest(segs);
                            if (seg == null) return;
                            seg.Active = true;
                        }

                        try
                        {
                            await DownloadSegmentAsync(e, f, seg, partPath, allowFullBody: false, failCts.Token).ConfigureAwait(false);
                        }
                        catch
                        {
                            failCts.Cancel();
                            throw;
                        }
                        finally
                        {
                            lock (segs) seg.Active = false;
                        }
                    }
                }

                var workers = Enumerable.Range(0, Math.Max(1, _options.DirectConnections)).Select(_ => Worker()).ToArray();
                try
                {
                    await Task.WhenAll(workers).ConfigureAwait(false);
                }
                catch
                {
                    // Surface the real cause rather than the cancellations it triggered in other workers.
                    var real = workers.Where(w => w.IsFaulted)
                        .SelectMany(w => w.Exception.InnerExceptions)
                        .FirstOrDefault(x => !(x is OperationCanceledException));
                    ct.ThrowIfCancellationRequested();
                    if (real != null) throw real;
                    throw;
                }
            }

            ct.ThrowIfCancellationRequested();
            lock (segs)
            {
                if (segs.Any(s => s.Start + s.Done <= s.End))
                    throw new IOException($"{f.FileName}: download ended before all data was received");
            }
        }

        /// <summary>Called under lock: halves the biggest in-flight segment for an idle connection.</summary>
        private static Segment SplitLargest(List<Segment> segs)
        {
            var victim = segs.Where(s => s.Active)
                .OrderByDescending(s => s.End - (s.Start + Interlocked.Read(ref s.Done)))
                .FirstOrDefault();
            if (victim == null) return null;

            long next = victim.Start + Interlocked.Read(ref victim.Done);
            long remaining = victim.End - next + 1;
            if (remaining < 2 * MinSplitBytes) return null;

            long mid = next + remaining / 2;
            var created = new Segment { Start = mid, End = victim.End };
            victim.End = mid - 1;
            segs.Add(created);
            return created;
        }

        private async Task DownloadSegmentAsync(Entry e, FileEntry f, Segment seg, string partPath, bool allowFullBody, CancellationToken ct)
        {
            var segs = f.Segments;
            int failures = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                long pos = seg.Start + Interlocked.Read(ref seg.Done);
                long end;
                lock (segs) end = seg.End;
                if (pos > end) return;

                long progressBefore = pos;
                try
                {
                    bool unbounded = end == long.MaxValue - 1;
                    using (var req = allowFullBody ? NewRequest(f) : NewRequest(f, pos, unbounded ? (long?)null : end))
                    using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                    {
                        int code = (int)resp.StatusCode;
                        if (code == 403 || code == 404 || code == 410)
                            throw new LinkExpiredException($"HTTP {code}");
                        if (!resp.IsSuccessStatusCode)
                            throw new IOException($"HTTP {code} {resp.ReasonPhrase}");
                        if (resp.StatusCode != HttpStatusCode.PartialContent && !allowFullBody)
                            throw new IOException("Server ignored the byte-range request");

                        using (var stall = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        using (stall.Token.Register(() => { try { resp.Dispose(); } catch { } }))
                        using (var net = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var fs = new FileStream(partPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, BufferSize, true))
                        {
                            fs.Position = pos;
                            var buffer = new byte[BufferSize];

                            while (true)
                            {
                                lock (segs) end = seg.End;
                                long current = seg.Start + Interlocked.Read(ref seg.Done);
                                long remaining = end - current + 1;
                                if (remaining <= 0) break;

                                int want = (int)Math.Min(buffer.Length, remaining);
                                stall.CancelAfter(StallTimeout);

                                int read;
                                try
                                {
                                    read = await net.ReadAsync(buffer, 0, want, stall.Token).ConfigureAwait(false);
                                }
                                catch (Exception) when (stall.IsCancellationRequested && !ct.IsCancellationRequested)
                                {
                                    throw new TimeoutException($"No data for {StallTimeout.TotalSeconds:0}s");
                                }

                                if (read == 0) break;

                                await fs.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                                Interlocked.Add(ref seg.Done, read);
                                e.Rate.Add(read);
                            }

                            await fs.FlushAsync(ct).ConfigureAwait(false);
                        }
                    }

                    lock (segs) end = seg.End;
                    long after = seg.Start + Interlocked.Read(ref seg.Done);
                    if (after > end) return;
                    if (end == long.MaxValue - 1)
                    {
                        // Unknown length: the server closing the stream means we're done.
                        lock (segs) seg.End = after - 1;
                        return;
                    }
                    // Connection closed early: fall through and retry from the new position.
                    if (after > progressBefore) failures = 0;
                    else throw new IOException("Connection closed before any data was received");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (LinkExpiredException)
                {
                    throw;
                }
                catch (Exception ex) when (!(ex is HosterException))
                {
                    if (seg.Start + Interlocked.Read(ref seg.Done) > progressBefore) failures = 0;
                    if (++failures > 6) throw;
                    // Without range support the only way to retry is from the first byte.
                    if (allowFullBody) Interlocked.Exchange(ref seg.Done, 0);
                    _logger.Debug($"[Direct] {f.FileName} @ {pos}: {ex.Message} (retry {failures})");
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 << failures)), ct).ConfigureAwait(false);
                }
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Persistence / helpers
        // ────────────────────────────────────────────────────────────────

        private List<Entry> LoadRegistry()
        {
            try
            {
                if (!File.Exists(_registryPath)) return new List<Entry>();
                return JsonConvert.DeserializeObject<List<Entry>>(File.ReadAllText(_registryPath)) ?? new List<Entry>();
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "[Direct] Failed to read registry");
                return new List<Entry>();
            }
        }

        private void SaveRegistry()
        {
            lock (_saveLock)
            {
                try
                {
                    string json;
                    var entries = _entries.Values.ToList();
                    // Segment lists are mutated by workers; serialise each under its own lock.
                    var locks = entries.SelectMany(x => x.Files).Select(f => f.Segments).Where(s => s != null).ToList();
                    foreach (var l in locks) Monitor.Enter(l);
                    try { json = JsonConvert.SerializeObject(entries, Formatting.Indented); }
                    finally { foreach (var l in locks) Monitor.Exit(l); }

                    var tmp = _registryPath + ".tmp";
                    File.WriteAllText(tmp, json);
                    if (File.Exists(_registryPath)) File.Replace(tmp, _registryPath, null);
                    else File.Move(tmp, _registryPath);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "[Direct] Failed to save registry");
                }
            }
        }

        private void TryDeleteFolder(Entry e)
        {
            try
            {
                if (string.IsNullOrEmpty(e.Folder) || !Directory.Exists(e.Folder)) return;
                var folder = Path.GetFullPath(e.Folder).TrimEnd('\\');
                var root = Path.GetFullPath(e.SavePath).TrimEnd('\\');
                // Only ever delete the per-download folder we created inside the save path.
                if (!folder.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return;
                Directory.Delete(folder, true);
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Direct] Could not delete {e.Folder}: {ex.Message}");
            }
        }

        public static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var invalid = Path.GetInvalidFileNameChars();
            var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
            if (clean.Length > 150) clean = clean.Substring(0, 150).Trim();
            return string.IsNullOrWhiteSpace(clean) ? null : clean;
        }

        public void Dispose()
        {
            try { StopAsync().Wait(TimeSpan.FromSeconds(15)); } catch { }
            _http.Dispose();
        }
    }
}
