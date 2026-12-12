using HydraTorrent.Scrapers;
using HydraTorrent.Services;
using HydraTorrent.Services.Steam;
using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace HydraTorrent.Views
{
    /// <summary>One game in the catalogue results (row or tile).</summary>
    public class CatalogueGameItem : INotifyPropertyChanged
    {
        private static readonly Brush PositiveBrush = Frozen(0x4C, 0xC3, 0x8A);
        private static readonly Brush MixedBrush = Frozen(0xE8, 0xB0, 0x4B);
        private static readonly Brush NegativeBrush = Frozen(0xE5, 0x53, 0x4B);
        private static readonly Brush NeutralBrush = Frozen(0x99, 0x99, 0x99);

        private static Brush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        public CatalogueEntry Entry { get; }
        public string Name => Entry.Name;

        /// <summary>Up to three genres (or the most telling tags) for the pills.</summary>
        public IList<string> GenreList { get; }
        public string GenresText => string.Join(" · ", GenreList);
        public string ReleasedText { get; }

        public ReviewTone Tone { get; }
        public bool HasReview => Tone != ReviewTone.None;
        public string ReviewLabel { get; }
        public string ReviewPercentText { get; }
        public Brush ToneBrush =>
            Tone == ReviewTone.Positive ? PositiveBrush
            : Tone == ReviewTone.Mixed ? MixedBrush
            : Tone == ReviewTone.Negative ? NegativeBrush
            : NeutralBrush;

        private ImageSource _cover;
        public ImageSource Cover
        {
            get => _cover;
            private set { _cover = value; OnChanged(); }
        }

        private IList<string> _sources = new List<string>();
        public IList<string> Sources
        {
            get => _sources;
            set
            {
                _sources = value ?? new List<string>();
                OnChanged();
                OnChanged(nameof(SourcesNote));
                OnChanged(nameof(SourceCountText));
            }
        }

        private bool _sourcesChecked;
        public bool SourcesChecked
        {
            get => _sourcesChecked;
            set { _sourcesChecked = value; OnChanged(); OnChanged(nameof(SourcesNote)); OnChanged(nameof(SourceCountText)); }
        }

        private bool _isOwned;
        /// <summary>In the signed-in Steam library (installable through Aurelia).</summary>
        public bool IsOwned
        {
            get => _isOwned;
            set { _isOwned = value; OnChanged(); OnChanged(nameof(SourcesNote)); }
        }

        /// <summary>"Checking sources…" / "Not in your sources", or empty when badges are shown.</summary>
        public string SourcesNote =>
            !SourcesChecked ? ResourceProvider.GetString("LOC_HydraTorrent_CatalogueCheckingSources")
            : Sources.Count == 0 && !IsOwned ? ResourceProvider.GetString("LOC_HydraTorrent_CatalogueNotInSources")
            : "";

        public string SourceCountText =>
            !SourcesChecked || Sources.Count == 0 ? ""
            : string.Format(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueSourceCount"), Sources.Count);

        public CatalogueGameItem(CatalogueEntry entry, IReadOnlyDictionary<int, string> tags, ICollection<int> genreIds)
        {
            Entry = entry;

            if (entry.Genres != null && entry.Genres.Count > 0)
            {
                GenreList = entry.Genres.Take(3).ToList();   // Hydra gives genre names directly
            }
            else
            {
                IEnumerable<int> ids = entry.TagIds ?? new List<int>();
                if (genreIds != null && genreIds.Count > 0 && ids.Any(genreIds.Contains))
                    ids = ids.Where(genreIds.Contains);
                GenreList = ids
                    .Select(id => tags != null && tags.TryGetValue(id, out var n) ? n : null)
                    .Where(n => n != null)
                    .Take(3)
                    .ToList();
            }

            ReleasedText = !string.IsNullOrWhiteSpace(entry.ReleasedText) ? entry.ReleasedText
                : entry.Year?.ToString() ?? "";

            Tone = CatalogueFormatting.ToneOf(entry.ReviewSummary);
            ReviewLabel = CatalogueFormatting.ReviewLabel(entry.ReviewSummary);
            var pct = CatalogueFormatting.ReviewPercent(entry.ReviewSummary);
            ReviewPercentText = pct.HasValue
                ? string.Format(ResourceProvider.GetString("LOC_HydraTorrent_CataloguePercentPositive"), pct.Value)
                : "";

            // The wide header looks best, but recent games keep it at a hashed address Steam's search doesn't
            // give; fall back to the small capsule from the search row, which always exists.
            var header = LoadImage(entry.HeaderUrl, () =>
            {
                if (!string.IsNullOrEmpty(entry.CapsuleUrl))
                    Cover = LoadImage(entry.CapsuleUrl, null);
            });
            if (_cover == null) Cover = header;   // unless the fallback already ran synchronously
        }

        internal static ImageSource LoadImage(string url, Action onFailed, int decodeWidth = 260)
        {
            try
            {
                if (string.IsNullOrEmpty(url)) { onFailed?.Invoke(); return null; }
                // WPF downloads http images in the background; the card shows an empty frame until then.
                var img = new BitmapImage();
                img.BeginInit();
                img.UriSource = new Uri(url);
                img.DecodePixelWidth = decodeWidth;
                img.CacheOption = BitmapCacheOption.OnLoad;
                if (onFailed != null)
                {
                    img.DownloadFailed += (s, e) => onFailed();
                    img.DecodeFailed += (s, e) => onFailed();
                }
                img.EndInit();
                return img;
            }
            catch
            {
                onFailed?.Invoke();
                return null;
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void OnChanged([CallerMemberName] string name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>One checkbox in a filter section (a genre, tag, source or developer).</summary>
    public class FilterOption : INotifyPropertyChanged
    {
        public string Key { get; }
        public string Name { get; }
        internal FilterSection Owner;

        public FilterOption(string key, string name)
        {
            Key = key;
            Name = name;
        }

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                Owner?.OnOptionToggled(this);
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    /// <summary>A collapsible "Narrow by" group: title, count, filter box and checkbox list.</summary>
    public class FilterSection : INotifyPropertyChanged
    {
        public string Title { get; }
        /// <summary>Only one option at a time.</summary>
        public bool SingleSelect { get; }

        private List<FilterOption> _options = new List<FilterOption>();
        public IReadOnlyList<FilterOption> Options => _options;

        // What the list shows: the options matching the filter box. A plain list rebuilt on each change,
        // because a WPF collection-view filter is far too slow over 130k developers.
        private List<FilterOption> _view = new List<FilterOption>();
        public IReadOnlyList<FilterOption> View => _view;
        private readonly DispatcherTimer _filterDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };

        /// <summary>Raised when the user changes the selection.</summary>
        public event Action Changed;
        private bool _silent;

        public FilterSection(string title, bool singleSelect = false, bool expanded = true)
        {
            Title = title;
            SingleSelect = singleSelect;
            _isExpanded = expanded;
            _filterDebounce.Tick += (s, e) => { _filterDebounce.Stop(); ApplyFilter(); };
            SetOptions(Enumerable.Empty<FilterOption>());
        }

        private string _filterText = "";
        public string FilterText
        {
            get => _filterText;
            set
            {
                _filterText = value ?? "";
                OnChanged();
                // Short lists filter as you type; long ones wait for a pause in typing.
                if (_options.Count < 2000) ApplyFilter();
                else { _filterDebounce.Stop(); _filterDebounce.Start(); }
            }
        }

        private void ApplyFilter()
        {
            var f = _filterText.Trim();
            _view = f.Length == 0
                ? _options
                : _options.Where(o => o.Name.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            OnChanged(nameof(View));
        }

        private bool _isExpanded;
        public bool IsExpanded
        {
            get => _isExpanded;
            set { _isExpanded = value; OnChanged(); }
        }

        public List<FilterOption> Selected => _options.Where(o => o.IsSelected).ToList();
        public bool HasSelection => _options.Any(o => o.IsSelected);

        public string CountText
        {
            get
            {
                // Selected count (the badge turns green) or, with nothing selected, how many there are.
                int n = _options.Count(o => o.IsSelected);
                return n > 0 ? n.ToString("N0") : CatalogueFormatting.CompactCount(_options.Count);
            }
        }

        public string AvailableText =>
            string.Format(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueAvailableCount"), _options.Count.ToString("N0"));

        /// <summary>Replaces the list, keeping what was selected (by key). Doesn't raise Changed.</summary>
        public void SetOptions(IEnumerable<FilterOption> options)
        {
            var selected = new HashSet<string>(_options.Where(o => o.IsSelected).Select(o => o.Key));
            _silent = true;
            var list = new List<FilterOption>();
            foreach (var o in options)
            {
                o.Owner = this;
                if (selected.Contains(o.Key)) o.IsSelected = true;
                list.Add(o);
            }
            _silent = false;

            _options = list;
            OnChanged(nameof(Options));
            ApplyFilter();
            RaiseCounts();
        }

        internal void OnOptionToggled(FilterOption option)
        {
            if (_silent) return;
            if (SingleSelect && option.IsSelected)
            {
                _silent = true;
                foreach (var o in _options.Where(o => o != option && o.IsSelected)) o.IsSelected = false;
                _silent = false;
            }
            RaiseCounts();
            Changed?.Invoke();
        }

        /// <summary>Unticks one option (from its chip).</summary>
        public void Deselect(string key)
        {
            var o = _options.FirstOrDefault(x => x.Key == key);
            if (o != null) o.IsSelected = false;
        }

        public void Clear(bool notify = true)
        {
            if (!HasSelection) return;
            _silent = true;
            foreach (var o in _options.Where(o => o.IsSelected)) o.IsSelected = false;
            _silent = false;
            RaiseCounts();
            if (notify) Changed?.Invoke();
        }

        private void RaiseCounts()
        {
            OnChanged(nameof(CountText));
            OnChanged(nameof(AvailableText));
            OnChanged(nameof(HasSelection));
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void OnChanged([CallerMemberName] string name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>An active filter shown as a removable chip above the results.</summary>
    public class ActiveFilterChip
    {
        public string Label { get; set; }
        public Action Remove { get; set; }
    }

    /// <summary>
    /// Store-style catalogue: search, sort and narrow (genre, tag, developer, publisher, year, download
    /// source, owned on Steam) the game catalogue, with the selected game's details beside the results.
    /// Listings come from Hydra's catalogue database, or Steam's store search when that can't be reached;
    /// "Owned on Steam" lists the signed-in Steam library through Aurelia. Double-click (or "Find
    /// releases") searches the sources for a game; "Install with Steam" installs an owned one.
    /// </summary>
    public partial class CatalogueView : UserControl
    {
        private const int MinNewItemsPerLoad = 20;
        private const int MaxPagesPerLoad = 8;   // when filters hide most of a page, keep paging up to this
        private const int OwnedPageSize = 50;
        private const double PaneMinWidth = 1180;   // below this the details pane folds away
        private const double RailMinWidth = 860;    // below this the rail starts folded

        private static bool _gridView;             // remembered while Playnite runs

        private readonly HydraCatalogueService _hydra = new HydraCatalogueService();
        private readonly SteamCatalogueService _steam = new SteamCatalogueService();
        private readonly SteamAppDetailsService _details = new SteamAppDetailsService();
        private readonly ObservableCollection<CatalogueGameItem> _items = new ObservableCollection<CatalogueGameItem>();
        private readonly ObservableCollection<ActiveFilterChip> _chips = new ObservableCollection<ActiveFilterChip>();
        private readonly HashSet<int> _shownAppIds = new HashSet<int>();

        // Rail filter groups, in display order.
        private readonly FilterSection _genres;
        private readonly FilterSection _tagsSection;
        private readonly FilterSection _sourcesSection;
        private readonly FilterSection _developers;
        private readonly FilterSection _publishers;
        private readonly FilterSection[] _sections;
        private readonly HashSet<int> _genreIds = new HashSet<int>();

        private ScraperService _scrapers;
        private Action<string> _openInSearch;
        private Func<CatalogueEntry, Task> _installViaSteam;
        private Func<Task<IReadOnlyList<AureliaLibraryEntry>>> _loadOwnedLibrary;
        private IReadOnlyDictionary<int, string> _tagNames;
        private Task _sourcesReady;
        private Task _tagsLoaded = Task.CompletedTask;
        private Task _ownedLoaded = Task.CompletedTask;
        private IReadOnlyList<AureliaLibraryEntry> _ownedLibrary = new List<AureliaLibraryEntry>();
        private HashSet<int> _ownedIds = new HashSet<int>();

        private CatalogueQuery _query = new CatalogueQuery();
        private CancellationTokenSource _cts = new CancellationTokenSource();
        private int _nextStart;
        private bool _hasMore = true;
        private int _total;
        private bool _loading;
        private bool _initialized;
        private bool _suppressFilterEvents;
        private bool _useSteam;    // this listing comes from Steam because Hydra's API failed
        private bool _ownedMode;   // this listing is the user's Steam library
        private bool _railOpen = true;
        private bool _railToggledByUser;
        private int _previewRequest;

        private readonly DispatcherTimer _reloadDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };

        public CatalogueView()
        {
            InitializeComponent();
            // Hooked here, not in XAML: a root-element handler makes the generated code name
            // "HydraTorrent.Views", which the HydraTorrent plugin class shadows.
            SizeChanged += Catalogue_SizeChanged;
            lstCatalogue.ItemsSource = _items;
            lstChips.ItemsSource = _chips;

            _genres = new FilterSection(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueGenres"));
            _tagsSection = new FilterSection(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueTags"), expanded: false);
            _sourcesSection = new FilterSection(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueSources"));
            _developers = new FilterSection(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueDevelopers"), expanded: false);
            _publishers = new FilterSection(ResourceProvider.GetString("LOC_HydraTorrent_CataloguePublishers"), expanded: false);
            _sections = new[] { _genres, _tagsSection, _sourcesSection, _developers, _publishers };
            foreach (var s in _sections)
                s.Changed += ScheduleReload;
            lstFilterSections.ItemsSource = _sections;

            _reloadDebounce.Tick += (s, e) => { _reloadDebounce.Stop(); _ = ReloadAsync(); };

            _suppressFilterEvents = true;
            cmbSort.SelectedIndex = 0;
            txtYearFrom.Text = "1970";
            txtYearTo.Text = DateTime.Now.Year.ToString();
            _suppressFilterEvents = false;

            ApplyViewMode();
        }

        /// <param name="openInSearch">Called with a game name when the user wants releases of it.</param>
        /// <param name="installViaSteam">Installs an owned game through Aurelia (null when Steam support is off).</param>
        /// <param name="loadOwnedLibrary">The signed-in Steam library (null when Steam support is off).</param>
        public void Initialize(ScraperService scrapers, Action<string> openInSearch,
            Func<CatalogueEntry, Task> installViaSteam = null,
            Func<Task<IReadOnlyList<AureliaLibraryEntry>>> loadOwnedLibrary = null)
        {
            _scrapers = scrapers;
            _openInSearch = openInSearch;
            _installViaSteam = installViaSteam;
            _loadOwnedLibrary = loadOwnedLibrary;
        }

        /// <summary>Loads the first page the first time the tab is shown.</summary>
        public void EnsureLoaded()
        {
            if (_initialized || _scrapers == null) return;
            _initialized = true;

            // Sources are needed for badges; download them (and build their title index) in the background.
            _sourcesReady = Task.Run(async () =>
            {
                await _scrapers.EnsureSourcesLoadedAsync().ConfigureAwait(false);
                _scrapers.SourcesWithGame("warm up");   // builds each source's title index off the UI thread
            });
            _sourcesReady.ContinueWith(_ => Dispatcher.InvokeAsync(FillMissingBadges));

            _sourcesSection.SetOptions(_scrapers.SourceNames().Select(n => new FilterOption(n, n)));

            _tagsLoaded = LoadGenresAndTagsAsync();
            _ownedLoaded = LoadOwnedAsync();
            _ = LoadNamesAsync(_developers, "developers");
            _ = LoadNamesAsync(_publishers, "publishers");
            _ = ReloadAsync();
        }

        // ── Loading ────────────────────────────────────────────────────────

        private async Task LoadOwnedAsync()
        {
            if (_loadOwnedLibrary == null) return;
            try
            {
                _ownedLibrary = await _loadOwnedLibrary() ?? new List<AureliaLibraryEntry>();
                _ownedIds = new HashSet<int>(_ownedLibrary.Select(g => g.AppId));
                pnlOwnedFilter.Visibility = Visibility.Visible;
                foreach (var item in _items) item.IsOwned = _ownedIds.Contains(item.Entry.AppId);
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Warn($"[Catalogue] Steam library unavailable: {ex.Message}");
            }
        }

        private async Task LoadGenresAndTagsAsync()
        {
            List<string> genres;
            List<KeyValuePair<int, string>> tags;
            try
            {
                genres = await _hydra.GetGenresAsync();
                tags = await _hydra.GetTagsAsync();
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Warn($"[Catalogue] Hydra genres/tags unavailable, using Steam's: {ex.Message}");
                try
                {
                    await _steam.GetTagsAsync();
                    tags = _steam.TagsByPopularity.ToList();
                    var known = new HashSet<string>(tags.Select(t => t.Value), StringComparer.OrdinalIgnoreCase);
                    genres = SteamCatalogueService.GenreNames.Where(known.Contains).ToList();
                }
                catch (Exception ex2)
                {
                    HydraTorrent.logger.Warn($"[Catalogue] Could not load Steam tags: {ex2.Message}");
                    return;
                }
            }

            // Hydra's tag ids are Steam's, so one name table serves both back ends.
            var names = new Dictionary<int, string>();
            foreach (var t in tags) names[t.Key] = t.Value;
            _tagNames = names;

            // Steam search rows only carry tag ids; these tell which of them are genres (row pills).
            var genreSet = new HashSet<string>(genres, StringComparer.OrdinalIgnoreCase);
            foreach (var t in tags.Where(t => genreSet.Contains(t.Value))) _genreIds.Add(t.Key);

            _genres.SetOptions(genres.Select(g => new FilterOption(g, g)));
            _tagsSection.SetOptions(tags
                .OrderBy(t => t.Value, StringComparer.CurrentCultureIgnoreCase)
                .Select(t => new FilterOption(t.Key.ToString(), t.Value)));
        }

        /// <summary>All developers or publishers (~130k each) from Hydra, parsed off the UI thread.</summary>
        private async Task LoadNamesAsync(FilterSection section, string list)
        {
            try
            {
                var options = await Task.Run(async () =>
                {
                    var names = await _hydra.GetNamesAsync(list).ConfigureAwait(false);
                    return names
                        .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                        .Select(n => new FilterOption(n, n))
                        .ToList();
                });
                section.SetOptions(options);
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Warn($"[Catalogue] Could not load {list}: {ex.Message}");
            }
        }

        private Task ReloadAsync()
        {
            _cts.Cancel();
            _cts = new CancellationTokenSource();

            var (yearFrom, yearTo, yearFiltered) = YearRange();
            _query = new CatalogueQuery
            {
                Term = txtCatalogueSearch.Text,
                Sort = SelectedSort(),
                Genres = _genres.Selected.Select(o => o.Key).ToList(),
                TagIds = _tagsSection.Selected.Select(o => int.Parse(o.Key)).ToList(),
                Developers = _developers.Selected.Select(o => o.Key).ToList(),
                Publishers = _publishers.Selected.Select(o => o.Key).ToList(),
                YearFrom = yearFiltered ? yearFrom : (int?)null,
                YearTo = yearFiltered ? yearTo : (int?)null
            };
            _items.Clear();
            _shownAppIds.Clear();
            _nextStart = 0;
            _total = 0;
            _hasMore = true;
            _loading = false;
            _useSteam = false;   // give Hydra another chance with each new listing
            _ownedMode = chkOwnedOnly.IsChecked == true && _loadOwnedLibrary != null;
            RebuildChips();
            ShowPreview(null);
            return LoadMoreAsync();
        }

        /// <summary>One page from Hydra; if Hydra fails on the first page, this listing switches to Steam.</summary>
        private async Task<CataloguePage> FetchPageAsync(CancellationToken ct)
        {
            if (_ownedMode) return OwnedPage();
            if (!_useSteam)
            {
                try
                {
                    return await _hydra.SearchAsync(_query, _nextStart, ct);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException) && _nextStart == 0)
                {
                    HydraTorrent.logger.Warn($"[Catalogue] Hydra search failed, using Steam: {ex.Message}");
                    _useSteam = true;
                }
            }
            return await _steam.SearchAsync(_query, _nextStart, ct);
        }

        /// <summary>A page of the user's Steam library, matched and sorted locally.</summary>
        private CataloguePage OwnedPage()
        {
            IEnumerable<AureliaLibraryEntry> games = _ownedLibrary
                .Where(g => g.Type == null || g.Type.Equals("game", StringComparison.OrdinalIgnoreCase))
                .Where(g => CatalogueFormatting.NameMatches(g.Name, _query.Term));
            games = _query.Sort == CatalogueSort.Name || string.IsNullOrWhiteSpace(_query.Term)
                ? games.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
                : games;
            var all = games.ToList();

            return new CataloguePage
            {
                TotalCount = all.Count,
                NextStart = _nextStart + OwnedPageSize,
                Items = all.Skip(_nextStart).Take(OwnedPageSize).Select(g => new CatalogueEntry
                {
                    AppId = g.AppId,
                    Name = g.Name,
                    CapsuleUrl = g.HeaderUrl,
                    ReleasedText = g.IsInstalled ? ResourceProvider.GetString("LOC_HydraTorrent_CatalogueInstalled") : null
                }).ToList()
            };
        }

        private async Task LoadMoreAsync()
        {
            if (_loading || !_hasMore) return;
            _loading = true;
            var ct = _cts.Token;
            btnLoadMore.Visibility = Visibility.Collapsed;
            SetStatus(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueLoading"));

            // Picking sources implies "available": the game must be in at least one of them.
            var wantedSources = new HashSet<string>(_sourcesSection.Selected.Select(o => o.Key), StringComparer.OrdinalIgnoreCase);
            bool availableOnly = !_ownedMode && (chkAvailableOnly.IsChecked == true || wantedSources.Count > 0);
            var (yearFrom, yearTo, yearFiltered) = YearRange();
            yearFiltered &= !_ownedMode;   // the Steam library carries no release dates

            try
            {
                await _tagsLoaded;    // row pills need the tag names
                await _ownedLoaded;   // owned badges and the owned listing need the library
                if (ct.IsCancellationRequested) return;

                if ((availableOnly || _ownedMode) && !_sourcesReady.IsCompleted)
                {
                    SetStatus(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueLoadingSources"));
                    await _sourcesReady;
                    if (ct.IsCancellationRequested) return;
                    SetStatus(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueLoading"));
                }

                // Filters applied here (availability, year) can hide most of a page, so keep paging until
                // there is something to show.
                int added = 0, pages = 0;
                bool filtering = availableOnly || yearFiltered;
                while (_hasMore && added < MinNewItemsPerLoad && pages < (filtering ? MaxPagesPerLoad : 1))
                {
                    var page = await FetchPageAsync(ct);
                    if (ct.IsCancellationRequested) return;
                    pages++;
                    _nextStart = page.NextStart;
                    _hasMore = page.HasMore;
                    _total = page.TotalCount;

                    var candidates = page.Items
                        .Where(e => _shownAppIds.Add(e.AppId))
                        .Where(e => !yearFiltered || (e.Year.HasValue && e.Year >= yearFrom && e.Year <= yearTo))
                        .ToList();

                    bool sourcesReady = _sourcesReady.IsCompleted;
                    var withSources = sourcesReady
                        ? await Task.Run(() => candidates.Select(e => (e, _scrapers.SourcesWithGame(e.Name))).ToList(), ct)
                        : candidates.Select(e => (e, (List<string>)null)).ToList();
                    if (ct.IsCancellationRequested) return;

                    foreach (var (entry, sources) in withSources)
                    {
                        bool owned = _ownedIds.Contains(entry.AppId);
                        // An owned game is available: it installs from Steam.
                        if (availableOnly && !owned && (sources == null || sources.Count == 0)) continue;
                        if (wantedSources.Count > 0 && (sources == null || !sources.Any(wantedSources.Contains))) continue;
                        var item = new CatalogueGameItem(entry, _tagNames, _genreIds) { IsOwned = owned };
                        if (sources != null)
                        {
                            item.Sources = sources;
                            item.SourcesChecked = true;
                        }
                        _items.Add(item);
                        added++;
                    }
                }

                UpdateStatus();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Warn($"[Catalogue] Load failed: {ex.Message}");
                if (!ct.IsCancellationRequested)
                    SetStatus(string.Format(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueError"), ex.Message));
            }
            finally
            {
                if (!ct.IsCancellationRequested)
                {
                    _loading = false;
                    btnLoadMore.Visibility = _hasMore ? Visibility.Visible : Visibility.Collapsed;
                }
            }
        }

        /// <summary>Rows added before the sources finished loading get their badges now.</summary>
        private async void FillMissingBadges()
        {
            var pending = _items.Where(i => !i.SourcesChecked).ToList();
            if (pending.Count == 0) return;
            try
            {
                var results = await Task.Run(() => pending.Select(i => _scrapers.SourcesWithGame(i.Name)).ToList());
                for (int i = 0; i < pending.Count; i++)
                {
                    pending[i].Sources = results[i];
                    pending[i].SourcesChecked = true;
                }
                if (lstCatalogue.SelectedItem is CatalogueGameItem selected && pending.Contains(selected))
                    ShowSources(selected);
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Warn($"[Catalogue] Badge check failed: {ex.Message}");
            }
        }

        private void UpdateStatus()
        {
            if (_items.Count == 0)
            {
                SetStatus(ResourceProvider.GetString(_hasMore && !_ownedMode
                    ? "LOC_HydraTorrent_CatalogueNothingYet"
                    : "LOC_HydraTorrent_CatalogueEmpty"));
                return;
            }
            SetStatus(string.Format(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueShowing"),
                _items.Count.ToString("N0"), _total.ToString("N0")));
        }

        private void SetStatus(string text) => txtCatalogueStatus.Text = text;

        // ── Filters & chips ────────────────────────────────────────────────

        private CatalogueSort SelectedSort()
        {
            var tag = (cmbSort.SelectedItem as ComboBoxItem)?.Tag as string;
            return Enum.TryParse(tag, out CatalogueSort s) ? s : CatalogueSort.Popularity;
        }

        private (int from, int to, bool active) YearRange()
        {
            int.TryParse(txtYearFrom.Text, out var from);
            int.TryParse(txtYearTo.Text, out var to);
            if (from < 1950) from = 1950;
            if (to <= 0 || to > DateTime.Now.Year + 5) to = DateTime.Now.Year + 5;
            if (from > to) (from, to) = (to, from);
            // The default range (from 1970 up to this year) means "no filter", so undated games still show.
            bool active = from > 1970 || to < DateTime.Now.Year;
            return (from, to, active);
        }

        /// <summary>One chip per active filter, each removable on its own.</summary>
        private void RebuildChips()
        {
            _chips.Clear();
            if (_ownedMode)
                _chips.Add(new ActiveFilterChip
                {
                    Label = ResourceProvider.GetString("LOC_HydraTorrent_CatalogueOwnedOnly"),
                    Remove = () => chkOwnedOnly.IsChecked = false
                });

            foreach (var section in _sections)
                foreach (var option in section.Selected)
                {
                    var s = section;
                    var key = option.Key;
                    _chips.Add(new ActiveFilterChip { Label = $"{section.Title}: {option.Name}", Remove = () => s.Deselect(key) });
                }

            var (from, to, yearActive) = YearRange();
            if (yearActive)
                _chips.Add(new ActiveFilterChip
                {
                    Label = CatalogueFormatting.YearRangeLabel(from, to),
                    Remove = ResetYears
                });

            btnClearAll.Visibility = _chips.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ResetYears()
        {
            _suppressFilterEvents = true;
            txtYearFrom.Text = "1970";
            txtYearTo.Text = DateTime.Now.Year.ToString();
            _suppressFilterEvents = false;
            ScheduleReload();
        }

        private void Chip_Remove_Click(object sender, RoutedEventArgs e) =>
            ((sender as FrameworkElement)?.DataContext as ActiveFilterChip)?.Remove?.Invoke();

        private void BtnClearAll_Click(object sender, RoutedEventArgs e)
        {
            _suppressFilterEvents = true;
            foreach (var s in _sections) s.Clear(notify: false);
            chkOwnedOnly.IsChecked = false;
            txtYearFrom.Text = "1970";
            txtYearTo.Text = DateTime.Now.Year.ToString();
            _suppressFilterEvents = false;
            _reloadDebounce.Stop();
            _ = ReloadAsync();
        }

        private void ScheduleReload()
        {
            if (_suppressFilterEvents || !_initialized) return;
            _reloadDebounce.Stop();
            _reloadDebounce.Start();
        }

        private void TxtCatalogueSearch_TextChanged(object sender, TextChangedEventArgs e) => ScheduleReload();

        private void TxtCatalogueSearch_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Down && _items.Count > 0)
            {
                lstCatalogue.SelectedIndex = 0;
                (lstCatalogue.ItemContainerGenerator.ContainerFromIndex(0) as UIElement)?.Focus();
                e.Handled = true;
                return;
            }
            if (e.Key != Key.Enter) return;
            _reloadDebounce.Stop();
            _ = ReloadAsync();
        }

        private void CmbSort_SelectionChanged(object sender, SelectionChangedEventArgs e) => ScheduleReload();
        private void Filter_Changed(object sender, RoutedEventArgs e) => ScheduleReload();
        private void Year_TextChanged(object sender, TextChangedEventArgs e) => ScheduleReload();

        private void Year_PreviewTextInput(object sender, TextCompositionEventArgs e) =>
            e.Handled = !e.Text.All(char.IsDigit);

        private void BtnClearSection_Click(object sender, RoutedEventArgs e) =>
            ((sender as FrameworkElement)?.DataContext as FilterSection)?.Clear();

        private void SectionHeader_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is FilterSection s)
                s.IsExpanded = !s.IsExpanded;
        }

        // ── Layout: view mode, rail, pane ──────────────────────────────────

        private void ApplyViewMode()
        {
            lstCatalogue.ItemTemplate = (DataTemplate)Resources[_gridView ? "CatTileTemplate" : "CatRowTemplate"];
            lstCatalogue.ItemsPanel = (ItemsPanelTemplate)Resources[_gridView ? "CatGridPanel" : "CatListPanel"];
            btnViewList.Tag = _gridView ? null : "Active";
            btnViewGrid.Tag = _gridView ? "Active" : null;
        }

        private void BtnViewList_Click(object sender, RoutedEventArgs e) { _gridView = false; ApplyViewMode(); }
        private void BtnViewGrid_Click(object sender, RoutedEventArgs e) { _gridView = true; ApplyViewMode(); }

        private void BtnToggleRail_Click(object sender, RoutedEventArgs e)
        {
            _railToggledByUser = true;
            SetRail(!_railOpen);
        }

        private void SetRail(bool open)
        {
            _railOpen = open;
            colRail.Width = open ? new GridLength(250) : new GridLength(0);
            railScroll.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            btnToggleRail.Tag = open ? "Active" : null;
        }

        private void Catalogue_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            bool pane = e.NewSize.Width >= PaneMinWidth;
            colPane.Width = pane ? new GridLength(360) : new GridLength(0);
            paneHost.Visibility = pane ? Visibility.Visible : Visibility.Collapsed;
            if (!_railToggledByUser) SetRail(e.NewSize.Width >= RailMinWidth);
        }

        // ── Selection & details pane ───────────────────────────────────────

        private CatalogueGameItem Selected => lstCatalogue.SelectedItem as CatalogueGameItem;

        private void LstCatalogue_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowPreview(Selected);

        private void LstCatalogue_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            // Only a double-click on a result, not on the scrollbar.
            if ((e.OriginalSource as DependencyObject) == null || Selected == null) return;
            if (ItemsControl.ContainerFromElement(lstCatalogue, (DependencyObject)e.OriginalSource) == null) return;
            _openInSearch?.Invoke(Selected.Name);
        }

        private void LstCatalogue_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && Selected != null)
            {
                _openInSearch?.Invoke(Selected.Name);
                e.Handled = true;
            }
        }

        private async void ShowPreview(CatalogueGameItem item)
        {
            int request = ++_previewRequest;
            if (item == null)
            {
                pnlPreview.Visibility = Visibility.Collapsed;
                pnlPreviewEmpty.Visibility = Visibility.Visible;
                return;
            }

            pnlPreviewEmpty.Visibility = Visibility.Collapsed;
            pnlPreview.Visibility = Visibility.Visible;
            pnlPreview.ScrollToTop();

            // What the row already knows, at once.
            var entry = item.Entry;
            txtPreviewTitle.Text = item.Name;
            imgPreviewHero.Source = item.Cover;
            ctlPreviewOwned.Visibility = item.IsOwned ? Visibility.Visible : Visibility.Collapsed;
            btnPreviewInstall.Visibility = item.IsOwned && _installViaSteam != null ? Visibility.Visible : Visibility.Collapsed;
            btnPreviewInstall.IsEnabled = true;
            dotPreviewTone.Fill = item.ToneBrush;
            dotPreviewTone.Visibility = item.HasReview ? Visibility.Visible : Visibility.Collapsed;
            txtPreviewReview.Text = item.HasReview
                ? item.ReviewLabel + (item.ReviewPercentText.Length > 0 ? " · " + item.ReviewPercentText : "")
                : "—";
            txtPreviewReleased.Text = string.IsNullOrEmpty(item.ReleasedText) ? "—" : item.ReleasedText;
            txtPreviewDeveloper.Text = "…";
            txtPreviewPublisher.Text = "…";
            txtPreviewDescription.Text = "";
            lstPreviewShots.ItemsSource = null;
            hdrScreenshots.Visibility = Visibility.Collapsed;
            lstPreviewGenres.ItemsSource = item.GenreList;
            ShowSources(item);

            // Then the store details.
            SteamAppDetails details = null;
            try
            {
                details = await _details.GetAsync(entry.AppId);
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Debug($"[Catalogue] No store details for {entry.AppId}: {ex.Message}");
            }
            if (request != _previewRequest) return;   // the user moved on

            if (details == null)
            {
                txtPreviewDeveloper.Text = "—";
                txtPreviewPublisher.Text = "—";
                return;
            }
            txtPreviewDescription.Text = details.ShortDescription;
            txtPreviewDeveloper.Text = details.Developers.Count > 0 ? string.Join(", ", details.Developers) : "—";
            txtPreviewPublisher.Text = details.Publishers.Count > 0 ? string.Join(", ", details.Publishers) : "—";
            if (!string.IsNullOrEmpty(details.ReleaseDate)) txtPreviewReleased.Text = details.ReleaseDate;
            if (details.Genres.Count > 0) lstPreviewGenres.ItemsSource = details.Genres;
            if (!string.IsNullOrEmpty(details.HeaderImage))
                imgPreviewHero.Source = CatalogueGameItem.LoadImage(details.HeaderImage, null, 720) ?? imgPreviewHero.Source;
            var shots = details.Screenshots.Take(6).ToList();
            lstPreviewShots.ItemsSource = shots;
            hdrScreenshots.Visibility = shots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ShowSources(CatalogueGameItem item)
        {
            lstPreviewSources.ItemsSource = item.Sources;
            txtPreviewSourcesNote.Text = !item.SourcesChecked
                ? ResourceProvider.GetString("LOC_HydraTorrent_CatalogueCheckingSources")
                : item.Sources.Count > 0 ? ""
                : item.IsOwned ? ResourceProvider.GetString("LOC_HydraTorrent_CatalogueOnlyOnSteam")
                : ResourceProvider.GetString("LOC_HydraTorrent_CatalogueNotInSources");
        }

        private void Screenshot_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is SteamScreenshot shot)
                imgPreviewHero.Source = CatalogueGameItem.LoadImage(shot.Full ?? shot.Thumbnail, null, 720);
        }

        private void BtnPreviewFind_Click(object sender, RoutedEventArgs e)
        {
            if (Selected != null) _openInSearch?.Invoke(Selected.Name);
        }

        private void BtnPreviewStore_Click(object sender, RoutedEventArgs e)
        {
            if (Selected == null) return;
            try
            {
                Process.Start(new ProcessStartInfo($"https://store.steampowered.com/app/{Selected.Entry.AppId}/") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Warn($"[Catalogue] Could not open the store page: {ex.Message}");
            }
        }

        private async void BtnPreviewInstall_Click(object sender, RoutedEventArgs e)
        {
            var item = Selected;
            if (item == null || _installViaSteam == null) return;
            btnPreviewInstall.IsEnabled = false;
            try
            {
                await _installViaSteam(item.Entry);
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Error(ex, "[Catalogue] Steam install failed");
                SetStatus(ex.Message);
            }
            finally
            {
                btnPreviewInstall.IsEnabled = true;
            }
        }

        // ── Paging ─────────────────────────────────────────────────────────

        private void BtnLoadMore_Click(object sender, RoutedEventArgs e) => _ = LoadMoreAsync();

        private void LstCatalogue_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            // Infinite scroll: fetch the next page when the user nears the bottom.
            if (e.ExtentHeight > 0 && e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 300)
                _ = LoadMoreAsync();
        }
    }
}
