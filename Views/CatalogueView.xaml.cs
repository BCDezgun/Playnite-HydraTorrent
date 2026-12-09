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
            IEnumerable<int> ids = entry.TagIds;
            if (genreIds != null && genreIds.Count > 0 && entry.TagIds.Any(genreIds.Contains))
                ids = entry.TagIds.Where(genreIds.Contains);
            var genres = ids
                .Select(id => tags != null && tags.TryGetValue(id, out var n) ? n : null)
                .Where(n => n != null)
                .Take(3)
                .ToList();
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
        public string Hint { get; }
        /// <summary>Only one option at a time (Steam takes a single developer).</summary>
        public bool SingleSelect { get; }

        private List<FilterOption> _options = new List<FilterOption>();
        public IReadOnlyList<FilterOption> Options => _options;

        private ListCollectionView _view;
        public ICollectionView View => _view;

        /// <summary>Raised when the user changes the selection.</summary>
        public event Action Changed;
        private bool _silent;

        public FilterSection(string title, Color dot, bool singleSelect = false, string hint = null)
        {
            Title = title;
            Dot = new SolidColorBrush(dot);
            SingleSelect = singleSelect;
            Hint = hint;
            SetOptions(Enumerable.Empty<FilterOption>());
        }

        private string _filterText = "";
        public string FilterText
        {
            get => _filterText;
            set
            {
                _filterText = value ?? "";
                _view.Refresh();
                OnChanged();
            }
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
            _view = new ListCollectionView(_options) { Filter = Matches };
            OnChanged(nameof(Options));
            OnChanged(nameof(View));
            RaiseCounts();
        }

        private bool Matches(object o) =>
            _filterText.Length == 0 ||
            ((FilterOption)o).Name.IndexOf(_filterText.Trim(), StringComparison.CurrentCultureIgnoreCase) >= 0;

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
    /// Hydra-style catalogue: browse Steam's games (popular, newest, top rated, by name), filter by
    /// genre and release year, and see which of the configured sources have a release of each game.
    /// Clicking a game searches the sources for it.
    /// </summary>
    public partial class CatalogueView : UserControl
    {
        private const int MinNewItemsPerLoad = 20;
        private const int MaxPagesPerLoad = 8;   // when filters hide most of a page, keep paging up to this

        private readonly SteamCatalogueService _steam = new SteamCatalogueService();
        private readonly ObservableCollection<CatalogueGameItem> _items = new ObservableCollection<CatalogueGameItem>();
        private readonly HashSet<int> _shownAppIds = new HashSet<int>();

        // Sidebar filter groups, in display order.
        private readonly FilterSection _genres;
        private readonly FilterSection _tagsSection;
        private readonly FilterSection _sourcesSection;
        private readonly FilterSection _developers;
        private readonly HashSet<int> _genreIds = new HashSet<int>();

        // How many browsed games each developer made; the developer list is ordered by it.
        private readonly Dictionary<string, int> _developerCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly HashSet<int> _developerAppIds = new HashSet<int>();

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

        private readonly DispatcherTimer _reloadDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };

        public CatalogueView()
        {
            InitializeComponent();
            lstCatalogue.ItemsSource = _items;

            // Same dot colours as Hydra's sidebar.
            _genres = new FilterSection(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueGenres"), Color.FromRgb(0x5B, 0x8D, 0xEF));
            _tagsSection = new FilterSection(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueTags"), Color.FromRgb(0x2E, 0xCC, 0x71));
            _sourcesSection = new FilterSection(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueSources"), Color.FromRgb(0xE6, 0x7E, 0x22));
            _developers = new FilterSection(ResourceProvider.GetString("LOC_HydraTorrent_CatalogueDevelopers"), Color.FromRgb(0xE8, 0x43, 0x93),
                singleSelect: true, hint: ResourceProvider.GetString("LOC_HydraTorrent_CatalogueDevelopersHint"));
            _tagsSection.IsExpanded = false;
            foreach (var s in new[] { _genres, _tagsSection, _sourcesSection, _developers })
                s.Changed += ScheduleReload;
            lstFilterSections.ItemsSource = new[] { _genres, _tagsSection, _sourcesSection, _developers };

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

            _tagsLoaded = LoadTagsAsync();
            _ = SeedDevelopersAsync();
            _ = ReloadAsync();
        }

        /// <summary>
        /// Steam has no list of developers, so the list is built from the games seen: the 300 best
        /// sellers up front, then every game the catalogue shows.
        /// </summary>
        private async Task SeedDevelopersAsync()
        {
            try
            {
                var ids = new List<int>();
                for (int start = 0; start < 300; start += SteamCatalogueService.PageSize)
                {
                    var page = await _steam.SearchAsync(new CatalogueQuery(), start);
                    ids.AddRange(page.Items.Select(e => e.AppId));
                    if (!page.HasMore) break;
                }
                await AddDevelopersAsync(ids);
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Warn($"[Catalogue] Could not load developers: {ex.Message}");
            }
        }

        private async Task AddDevelopersAsync(IEnumerable<int> appIds)
        {
            var fresh = appIds.Where(id => _developerAppIds.Add(id)).ToList();
            if (fresh.Count == 0) return;
            try
            {
                var devs = await _steam.GetDevelopersAsync(fresh);
                foreach (var name in devs.Values.SelectMany(d => d))
                    _developerCounts[name] = _developerCounts.TryGetValue(name, out var c) ? c + 1 : 1;

                var picked = _developers.Selected.FirstOrDefault()?.Key;
                _developers.SetOptions(_developerCounts
                    .OrderByDescending(kv => kv.Key == picked)   // the chosen one stays on top as the list grows
                    .ThenByDescending(kv => kv.Value)
                    .ThenBy(kv => kv.Key, StringComparer.CurrentCultureIgnoreCase)
                    .Select(kv => new FilterOption(kv.Key, kv.Key)));
            }
            catch (Exception ex)
            {
                foreach (var id in fresh) _developerAppIds.Remove(id);   // retry them with the next page
                HydraTorrent.logger.Warn($"[Catalogue] Developer lookup failed: {ex.Message}");
            }
        }

        // ── Loading ────────────────────────────────────────────────────────

        private async Task LoadTagsAsync()
        {
            try
            {
                _tagNames = await _steam.GetTagsAsync();

                // Genres are the main Steam genres (themselves tags); Tags is every tag, A–Z like Hydra.
                var byName = _steam.TagsByPopularity
                    .GroupBy(t => t.Value, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().Key, StringComparer.OrdinalIgnoreCase);
                var genres = SteamCatalogueService.GenreNames
                    .Where(byName.ContainsKey)
                    .Select(n => new FilterOption(byName[n].ToString(), _tagNames[byName[n]]))
                    .ToList();
                foreach (var g in genres) _genreIds.Add(int.Parse(g.Key));
                _genres.SetOptions(genres);

                _tagsSection.SetOptions(_steam.TagsByPopularity
                    .OrderBy(t => t.Value, StringComparer.CurrentCultureIgnoreCase)
                    .Select(t => new FilterOption(t.Key.ToString(), t.Value)));
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Warn($"[Catalogue] Could not load Steam tags: {ex.Message}");
            }
        }

        private Task ReloadAsync()
        {
            _cts.Cancel();
            _cts = new CancellationTokenSource();

            _query = new CatalogueQuery
            {
                Term = txtCatalogueSearch.Text,
                Sort = SelectedSort(),
                // Steam requires every chosen tag, so genres and tags narrow the list together.
                TagIds = _genres.Selected.Concat(_tagsSection.Selected)
                    .Select(o => int.Parse(o.Key)).Distinct().ToList(),
                Developer = _developers.Selected.FirstOrDefault()?.Key
            };
            _items.Clear();
            _shownAppIds.Clear();
            _nextStart = 0;
            _total = 0;
            _hasMore = true;
            _loading = false;
            return LoadMoreAsync();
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
                    var page = await _steam.SearchAsync(_query, _nextStart, ct);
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

                    _ = AddDevelopersAsync(page.Items.Select(e => e.AppId));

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
