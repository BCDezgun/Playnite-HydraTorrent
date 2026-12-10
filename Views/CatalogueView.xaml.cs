using HydraTorrent.Scrapers;
using HydraTorrent.Services;
using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace HydraTorrent.Views
{
    /// <summary>One game card in the catalogue.</summary>
    public class CatalogueGameItem : INotifyPropertyChanged
    {
        public CatalogueEntry Entry { get; }
        public string Name => Entry.Name;
        public string Subtitle { get; }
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
            set { _sources = value ?? new List<string>(); OnChanged(); OnChanged(nameof(SourcesNote)); }
        }

        private bool _sourcesChecked;
        public bool SourcesChecked
        {
            get => _sourcesChecked;
            set { _sourcesChecked = value; OnChanged(); OnChanged(nameof(SourcesNote)); }
        }

        /// <summary>"Checking sources…" / "Not in your sources", or empty when badges are shown.</summary>
        public string SourcesNote =>
            !SourcesChecked ? ResourceProvider.GetString("LOC_HydraTorrent_CatalogueCheckingSources")
            : Sources.Count == 0 ? ResourceProvider.GetString("LOC_HydraTorrent_CatalogueNotInSources")
            : "";

        public CatalogueGameItem(CatalogueEntry entry, IReadOnlyDictionary<int, string> tags, ICollection<int> genreIds)
        {
            Entry = entry;

            // "Action, Adventure, RPG · 2022 · Very Positive · 91%": the game's genres, or its top tags
            // when it has none of the main genres.
            var parts = new List<string>();
            List<string> genres;
            if (entry.Genres != null && entry.Genres.Count > 0)
            {
                genres = entry.Genres.Take(3).ToList();   // Hydra gives genre names directly
            }
            else
            {
                IEnumerable<int> ids = entry.TagIds;
                if (genreIds != null && genreIds.Count > 0 && entry.TagIds.Any(genreIds.Contains))
                    ids = entry.TagIds.Where(genreIds.Contains);
                genres = ids
                    .Select(id => tags != null && tags.TryGetValue(id, out var n) ? n : null)
                    .Where(n => n != null)
                    .Take(3)
                    .ToList();
            }
            if (genres.Count > 0) parts.Add(string.Join(", ", genres));
            if (entry.Year.HasValue) parts.Add(entry.Year.Value.ToString());
            if (!string.IsNullOrEmpty(entry.ReviewSummary)) parts.Add(entry.ReviewSummary);
            Subtitle = string.Join("  ·  ", parts);

            // The wide header looks best, but recent games keep it at a hashed address Steam's search doesn't
            // give; fall back to the small capsule from the search row, which always exists.
            var header = LoadImage(entry.HeaderUrl, () =>
            {
                if (!string.IsNullOrEmpty(entry.CapsuleUrl))
                    Cover = LoadImage(entry.CapsuleUrl, null);
            });
            if (_cover == null) Cover = header;   // unless the fallback already ran synchronously
        }

        private static ImageSource LoadImage(string url, Action onFailed)
        {
            try
            {
                // WPF downloads http images in the background; the card shows an empty frame until then.
                var img = new BitmapImage();
                img.BeginInit();
                img.UriSource = new Uri(url);
                img.DecodePixelWidth = 250;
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

    /// <summary>A collapsible filter group in the sidebar: title, count, filter box and checkbox list.</summary>
    public class FilterSection : INotifyPropertyChanged
    {
        public string Title { get; }
        public Brush Dot { get; }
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

        public FilterSection(string title, Color dot, bool singleSelect = false)
        {
            Title = title;
            Dot = new SolidColorBrush(dot);
            SingleSelect = singleSelect;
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

        private bool _isExpanded = true;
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
                return (n > 0 ? n : _options.Count).ToString("N0");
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

        public void Clear()
        {
            if (!HasSelection) return;
            _silent = true;
            foreach (var o in _options.Where(o => o.IsSelected)) o.IsSelected = false;
            _silent = false;
            RaiseCounts();
            Changed?.Invoke();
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

    /// <summary>
    /// Hydra-style catalogue: browse games (popular, newest, top rated, by name) from Hydra's catalogue
    /// database, filter by genre, tag, developer, publisher, release year and download source, and see
    /// which of the configured sources have a release of each game. Falls back to Steam's store search
    /// when Hydra's API can't be reached. Clicking a game searches the sources for it.
    /// </summary>
    public partial class CatalogueView : UserControl
    {
        private const int MinNewItemsPerLoad = 20;
        private const int MaxPagesPerLoad = 8;   // when filters hide most of a page, keep paging up to this

        private readonly HydraCatalogueService _hydra = new HydraCatalogueService();
        private readonly SteamCatalogueService _steam = new SteamCatalogueService();
        private readonly ObservableCollection<CatalogueGameItem> _items = new ObservableCollection<CatalogueGameItem>();
        private readonly HashSet<int> _shownAppIds = new HashSet<int>();

        // Sidebar filter groups, in display order.
        private readonly FilterSection _genres;
        private readonly FilterSection _tagsSection;
        private readonly FilterSection _sourcesSection;
        private readonly FilterSection _developers;
        private readonly FilterSection _publishers;
        private readonly HashSet<int> _genreIds = new HashSet<int>();

        private ScraperService _scrapers;
        private Action<string> _openInSearch;
        private IReadOnlyDictionary<int, string> _tagNames;
        private Task _sourcesReady;
        private Task _tagsLoaded = Task.CompletedTask;

        private CatalogueQuery _query = new CatalogueQuery();
        private CancellationTokenSource _cts = new CancellationTokenSource();
        private int _nextStart;
        private bool _hasMore = true;
        private int _total;
        private bool _loading;
        private bool _initialized;
        private bool _suppressFilterEvents;
        private bool _useSteam;   // this listing comes from Steam because Hydra's API failed

        private readonly DispatcherTimer _reloadDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };

        public CatalogueView()
        {
            InitializeComponent();
            lstCatalogue.ItemsSource = _items;

            // Same dot colours as Hydra's sidebar.
            _genres = new FilterSection(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueGenres"), Color.FromRgb(0x5B, 0x8D, 0xEF));
            _tagsSection = new FilterSection(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueTags"), Color.FromRgb(0x2E, 0xCC, 0x71));
            _sourcesSection = new FilterSection(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueSources"), Color.FromRgb(0xE6, 0x7E, 0x22));
            _developers = new FilterSection(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueDevelopers"), Color.FromRgb(0xE8, 0x43, 0x93));
            _publishers = new FilterSection(ResourceProvider.GetString("LOC_HydraTorrent_CataloguePublishers"), Color.FromRgb(0x9B, 0x59, 0xB6));
            var sections = new[] { _genres, _tagsSection, _sourcesSection, _developers, _publishers };
            foreach (var s in sections)
                s.Changed += ScheduleReload;
            lstFilterSections.ItemsSource = sections;

            _reloadDebounce.Tick += (s, e) => { _reloadDebounce.Stop(); _ = ReloadAsync(); };

            _suppressFilterEvents = true;
            cmbSort.SelectedIndex = 0;
            txtYearFrom.Text = "1970";
            txtYearTo.Text = DateTime.Now.Year.ToString();
            _suppressFilterEvents = false;
        }

        /// <param name="openInSearch">Called with a game name when the user picks a game.</param>
        public void Initialize(ScraperService scrapers, Action<string> openInSearch)
        {
            _scrapers = scrapers;
            _openInSearch = openInSearch;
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
            _ = LoadNamesAsync(_developers, "developers");
            _ = LoadNamesAsync(_publishers, "publishers");
            _ = ReloadAsync();
        }

        // ── Loading ────────────────────────────────────────────────────────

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

            // Steam search rows only carry tag ids; these tell which of them are genres (card subtitles).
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
            return LoadMoreAsync();
        }

        /// <summary>One page from Hydra; if Hydra fails on the first page, this listing switches to Steam.</summary>
        private async Task<CataloguePage> FetchPageAsync(CancellationToken ct)
        {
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

        private async Task LoadMoreAsync()
        {
            if (_loading || !_hasMore) return;
            _loading = true;
            var ct = _cts.Token;
            btnLoadMore.Visibility = Visibility.Collapsed;
            SetStatus(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueLoading"));

            // Picking sources implies "available": the game must be in at least one of them.
            var wantedSources = new HashSet<string>(_sourcesSection.Selected.Select(o => o.Key), StringComparer.OrdinalIgnoreCase);
            bool availableOnly = chkAvailableOnly.IsChecked == true || wantedSources.Count > 0;
            var (yearFrom, yearTo, yearFiltered) = YearRange();

            try
            {
                await _tagsLoaded;   // card subtitles need the tag names
                if (ct.IsCancellationRequested) return;

                if (availableOnly && !_sourcesReady.IsCompleted)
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
                        if (availableOnly && (sources == null || sources.Count == 0)) continue;
                        if (wantedSources.Count > 0 && !sources.Any(wantedSources.Contains)) continue;
                        var item = new CatalogueGameItem(entry, _tagNames, _genreIds);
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

        /// <summary>Cards added before the sources finished loading get their badges now.</summary>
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
                SetStatus(ResourceProvider.GetString(_hasMore
                    ? "LOC_HydraTorrent_CatalogueNothingYet"
                    : "LOC_HydraTorrent_CatalogueEmpty"));
                return;
            }
            SetStatus(string.Format(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueShowing"),
                _items.Count.ToString("N0"), _total.ToString("N0")));
        }

        private void SetStatus(string text) => txtCatalogueStatus.Text = text;

        // ── Filters ────────────────────────────────────────────────────────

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

        private void ScheduleReload()
        {
            if (_suppressFilterEvents || !_initialized) return;
            _reloadDebounce.Stop();
            _reloadDebounce.Start();
        }

        private void TxtCatalogueSearch_TextChanged(object sender, TextChangedEventArgs e) => ScheduleReload();

        private void TxtCatalogueSearch_KeyDown(object sender, KeyEventArgs e)
        {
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

        // ── Paging & opening ───────────────────────────────────────────────

        private void BtnLoadMore_Click(object sender, RoutedEventArgs e) => _ = LoadMoreAsync();

        private void LstCatalogue_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            // Infinite scroll: fetch the next page when the user nears the bottom.
            if (e.ExtentHeight > 0 && e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 300)
                _ = LoadMoreAsync();
        }

        private void Card_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is CatalogueGameItem item)
                _openInSearch?.Invoke(item.Name);
        }
    }
}
