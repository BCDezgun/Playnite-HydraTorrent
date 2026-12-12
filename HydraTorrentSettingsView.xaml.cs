using HydraTorrent.Models;
using HydraTorrent.Services;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace HydraTorrent
{
    public partial class HydraTorrentSettingsView : UserControl
    {
        private readonly HydraTorrentSettingsViewModel viewModel;
        private readonly List<SourceRow> _sourceRows = new List<SourceRow>();

        public HydraTorrentSettingsView(HydraTorrentSettingsViewModel vm)
        {
            viewModel = vm;
            InitializeComponent();
            DataContext = vm;

            // Связываем View и ViewModel для корректного сохранения
            viewModel.SettingsView = this;

            LoadSources();
            CheckWebView2Status();
            ShowEngineStatus();
            _ = RefreshSteamStatusAsync();
        }

        // ────────────────────────────────────────────────────────────────
        // Steam (Aurelia)
        // ────────────────────────────────────────────────────────────────

        private static readonly System.Windows.Media.Brush Good =
            new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(46, 204, 113));

        private async Task RefreshSteamStatusAsync()
        {
            var plugin = HydraTorrent.Instance;
            if (plugin == null) return;
            var cli = plugin.CreateAurelia();
            bool managed = string.IsNullOrWhiteSpace(viewModel.Settings.AureliaPath);

            txtSteamClientStatus.Text = ResourceProvider.GetString(Services.Steam.AureliaCli.IsSteamClientInstalled()
                ? "LOC_HydraTorrent_SteamClientFound" : "LOC_HydraTorrent_SteamClientMissing");

            if (!cli.IsAvailable)
            {
                txtAureliaStatus.Text = ResourceProvider.GetString("LOC_HydraTorrent_SteamAureliaMissing");
                txtAureliaStatus.Foreground = System.Windows.Media.Brushes.Orange;
                btnDownloadAurelia.Visibility = managed ? Visibility.Visible : Visibility.Collapsed;
                txtSteamAccount.Text = "";
                btnSteamSignIn.IsEnabled = btnSteamSignOut.IsEnabled = false;
                return;
            }

            bool current = !managed || await Task.Run(() =>
                Services.Steam.AureliaInstaller.IsManagedCopyCurrent(plugin.GetPluginUserDataPath()));
            txtAureliaStatus.Text = string.Format(ResourceProvider.GetString(managed
                    ? "LOC_HydraTorrent_SteamAureliaManaged" : "LOC_HydraTorrent_SteamAureliaCustom"),
                Services.Steam.AureliaInstaller.PinnedVersion, cli.ExePath);
            txtAureliaStatus.Foreground = current ? Good : System.Windows.Media.Brushes.Orange;
            btnDownloadAurelia.Visibility = managed && !current ? Visibility.Visible : Visibility.Collapsed;

            txtSteamAccount.Text = ResourceProvider.GetString("LOC_HydraTorrent_SteamChecking");
            try
            {
                var health = await Task.Run(() => cli.GetHealthAsync());
                txtSteamAccount.Text = health.LoggedIn
                    ? string.Format(ResourceProvider.GetString("LOC_HydraTorrent_SteamSignedInAs"), health.Account ?? health.SteamId)
                    : ResourceProvider.GetString("LOC_HydraTorrent_SteamSignedOut");
                txtSteamAccount.Foreground = health.LoggedIn ? Good : System.Windows.Media.Brushes.Orange;
                btnSteamSignIn.IsEnabled = true;
                btnSteamSignOut.IsEnabled = health.LoggedIn;
            }
            catch (Exception ex)
            {
                txtSteamAccount.Text = ex.Message;
                txtSteamAccount.Foreground = System.Windows.Media.Brushes.OrangeRed;
            }
        }

        private async void BtnDownloadAurelia_Click(object sender, RoutedEventArgs e)
        {
            var plugin = HydraTorrent.Instance;
            if (plugin == null) return;
            btnDownloadAurelia.IsEnabled = false;
            try
            {
                var progress = new Progress<double>(p => txtAureliaStatus.Text = string.Format(
                    ResourceProvider.GetString("LOC_HydraTorrent_SteamAureliaDownloading"), (p * 100).ToString("F0")));
                await Task.Run(() => Services.Steam.AureliaInstaller.DownloadAsync(plugin.GetPluginUserDataPath(), progress));
            }
            catch (Exception ex)
            {
                HydraTorrent.logger.Error(ex, "[Steam] Aurelia download failed");
                API.Instance.Dialogs.ShowErrorMessage(ex.Message, ResourceProvider.GetString("LOC_HydraTorrent_Error"));
            }
            finally
            {
                btnDownloadAurelia.IsEnabled = true;
                await RefreshSteamStatusAsync();
            }
        }

        private void BrowseAurelia_Click(object sender, RoutedEventArgs e)
        {
            var path = API.Instance.Dialogs.SelectFile("aurelia|aurelia*.exe|*.exe|*.exe");
            if (string.IsNullOrEmpty(path)) return;
            viewModel.Settings.AureliaPath = path;
            txtAureliaPath.Text = path;
            _ = RefreshSteamStatusAsync();
        }

        private void AureliaPath_LostFocus(object sender, RoutedEventArgs e) => _ = RefreshSteamStatusAsync();

        private void BrowseSteamLibrary_Click(object sender, RoutedEventArgs e)
        {
            var path = API.Instance.Dialogs.SelectFolder();
            if (string.IsNullOrEmpty(path)) return;
            viewModel.Settings.SteamLibraryPath = path;
            txtSteamLibrary.Text = path;
        }

        private async void BtnSteamSignIn_Click(object sender, RoutedEventArgs e)
        {
            var plugin = HydraTorrent.Instance;
            if (plugin == null) return;
            var view = new Views.SteamLoginView(plugin.CreateAurelia());
            var window = API.Instance.Dialogs.CreateWindow(new WindowCreationOptions { ShowMinimizeButton = false, ShowMaximizeButton = false });
            window.Title = ResourceProvider.GetString("LOC_HydraTorrent_SteamLoginTitle");
            window.Content = view;
            window.SizeToContent = SizeToContent.WidthAndHeight;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            view.RequestClose += () => window.Dispatcher.Invoke(window.Close);
            window.ShowDialog();
            plugin.ForgetOwnedSteamApps();
            await RefreshSteamStatusAsync();
        }

        private async void BtnSteamSignOut_Click(object sender, RoutedEventArgs e)
        {
            var plugin = HydraTorrent.Instance;
            if (plugin == null) return;
            btnSteamSignOut.IsEnabled = false;
            try
            {
                var r = await Task.Run(() => plugin.CreateAurelia().LogoutAsync());
                if (!r.Ok && r.Error != null) txtSteamAccount.Text = r.Error.ToString();
            }
            catch (Exception ex)
            {
                txtSteamAccount.Text = ex.Message;
            }
            plugin.ForgetOwnedSteamApps();
            await RefreshSteamStatusAsync();
        }

        private void BtnSteamRefresh_Click(object sender, RoutedEventArgs e) => _ = RefreshSteamStatusAsync();

        // ────────────────────────────────────────────────────────────────
        // Download engine status
        // ────────────────────────────────────────────────────────────────

        private void ShowEngineStatus()
        {
            var downloads = HydraTorrent.Instance?.Downloads;
            if (downloads != null && downloads.IsRunning)
            {
                txtEngineStatus.Text = string.Format(
                    ResourceProvider.GetString("LOC_HydraTorrent_EngineRunning"),
                    downloads.TorrentListenPort, downloads.DhtNodeCount, downloads.GetAll().Count);
                txtEngineStatus.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(46, 204, 113));
            }
            else
            {
                txtEngineStatus.Text = ResourceProvider.GetString("LOC_HydraTorrent_EngineStopped");
                txtEngineStatus.Foreground = System.Windows.Media.Brushes.Orange;
            }

            var sevenZip = ArchiveExtractor.FindSevenZip();
            txtExtractorStatus.Text = sevenZip != null
                ? string.Format(ResourceProvider.GetString("LOC_HydraTorrent_SevenZipFound"), sevenZip)
                : ResourceProvider.GetString("LOC_HydraTorrent_SevenZipMissing");
        }

        // ────────────────────────────────────────────────────────────────
        // События элементов управления
        // ────────────────────────────────────────────────────────────────

        private void BrowseDefaultPath_Click(object sender, RoutedEventArgs e)
        {
            var path = API.Instance.Dialogs.SelectFolder();
            if (!string.IsNullOrEmpty(path))
            {
                viewModel.Settings.DefaultDownloadPath = path;
                DefaultPathText.Text = path;
            }
        }

        private void SteamGridDbLink_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = e.Uri.AbsoluteUri,
                UseShellExecute = true
            });
            e.Handled = true;
        }

        // ────────────────────────────────────────────────────────────────
        // Управление источниками
        // ────────────────────────────────────────────────────────────────

        private void LoadSources()
        {
            SourcesPanel.Children.Clear();
            _sourceRows.Clear();

            foreach (var source in viewModel.Settings.Sources)
            {
                AddSourceRow(source);
            }

            if (_sourceRows.Count == 0)
            {
                AddSourceRow(new SourceEntry());
            }
        }

        private void AddSource_Click(object sender, RoutedEventArgs e)
        {
            AddSourceRow(new SourceEntry());
        }

        private void AddSourceRow(SourceEntry entry)
        {
            var row = new SourceRow(entry, RemoveRow);
            SourcesPanel.Children.Add(row);
            _sourceRows.Add(row);
        }

        private void RemoveRow(SourceRow row)
        {
            SourcesPanel.Children.Remove(row);
            _sourceRows.Remove(row);
        }

        public void SaveSources()
        {
            viewModel.Settings.Sources.Clear();

            foreach (var row in _sourceRows)
            {
                var entry = row.GetEntry();
                if (!string.IsNullOrWhiteSpace(entry.Url))
                {
                    viewModel.Settings.Sources.Add(entry);
                }
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Вспомогательный класс строки источника
        // ────────────────────────────────────────────────────────────────

        private class SourceRow : Grid
        {
            private readonly TextBox _urlBox;
            private readonly TextBlock _nameBlock;
            private readonly Button _removeBtn;
            private readonly SourceEntry _entry;
            private readonly DispatcherTimer _typingTimer;

            public SourceRow(SourceEntry entry, Action<SourceRow> onRemove)
            {
                _entry = entry;
                Margin = new Thickness(0, 5, 0, 5);

                // Таймер задержки для авто-загрузки имени (700 мс)
                _typingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
                _typingTimer.Tick += async (s, e) =>
                {
                    _typingTimer.Stop();
                    await LoadNameAsync();
                };

                // Колонки: URL (растягивается), Имя (авто), Кнопка удаления
                ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                _urlBox = new TextBox
                {
                    Text = entry.Url,
                    Margin = new Thickness(0, 0, 10, 0),
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Tag = Playnite.SDK.ResourceProvider.GetString("LOC_HydraTorrent_SourceHint")
                };

                _urlBox.TextChanged += (s, e) =>
                {
                    _typingTimer.Stop();
                    _typingTimer.Start();
                };

                Grid.SetColumn(_urlBox, 0);

                _nameBlock = new TextBlock
                {
                    Text = entry.Name ?? "",
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = System.Windows.Media.Brushes.SpringGreen,
                    Margin = new Thickness(5, 0, 10, 0),
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };

                Grid.SetColumn(_nameBlock, 1);

                _removeBtn = new Button
                {
                    Content = "✕",
                    Width = 30,
                    Height = 25,
                    Foreground = System.Windows.Media.Brushes.Red,
                    ToolTip = Playnite.SDK.ResourceProvider.GetString("LOC_HydraTorrent_RemoveSource")
                };

                _removeBtn.Click += (s, e) => onRemove(this);
                Grid.SetColumn(_removeBtn, 2);

                Children.Add(_urlBox);
                Children.Add(_nameBlock);
                Children.Add(_removeBtn);

                // Если URL уже есть — пробуем подтянуть имя сразу
                if (!string.IsNullOrEmpty(entry.Url))
                {
                    Task.Run(async () => await LoadNameAsync());
                }
            }

            private async Task LoadNameAsync()
            {
                await Application.Current.Dispatcher.InvokeAsync(async () =>
                {
                    var url = _urlBox.Text.Trim();
                    if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http"))
                    {
                        _nameBlock.Text = "";
                        return;
                    }

                    _nameBlock.Text = "⏳";

                    try
                    {
                        // Сначала пробуем загрузить напрямую
                        using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) })
                        {
                            try
                            {
                                var json = await client.GetStringAsync(url);
                                var data = JObject.Parse(json);
                                string name = data["name"]?.ToString() ?? "OK";
                                _nameBlock.Text = name;
                                _entry.Name = name;
                                return;
                            }
                            catch (HttpRequestException ex) when (ex.Message.Contains("403"))
                            {
                                // Cloudflare блокирует - пробуем WebView2
                            }
                            catch (TaskCanceledException)
                            {
                                // Таймаут - пробуем WebView2
                            }
                        }

                        // Fallback на WebView2
                        if (CloudflareBypassService.IsWebView2Available())
                        {
                            _nameBlock.Text = "⏳🔄";

                            try
                            {
                                var cfService = CloudflareBypassService.Instance;
                                var result = await cfService.FetchJsonAsync<FitGirlRoot>(url);

                                if (result != null)
                                {
                                    string name = result.Name ?? "OK";
                                    _nameBlock.Text = name;
                                    _entry.Name = name;
                                    return;
                                }
                            }
                            catch (Exception ex)
                            {
                                System.Diagnostics.Debug.WriteLine($"[Settings] WebView2 error: {ex.Message}");
                            }
                        }

                        _nameBlock.Text = "⚠️";
                        _entry.Name = "";
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[Settings] Error loading source: {ex.Message}");
                        _nameBlock.Text = "⚠️";
                        _entry.Name = "";
                    }
                });
            }

            public SourceEntry GetEntry()
            {
                _entry.Url = _urlBox.Text.Trim();
                return _entry;
            }
        }
        private void CheckWebView2Status()
        {
            WebView2StatusPanel.Children.Clear();

            var version = CloudflareBypassService.GetWebView2Version();

            if (version != null)
            {
                var statusText = new TextBlock
                {
                    Text = $"✅ WebView2 Runtime: v{version}",
                    Foreground = System.Windows.Media.Brushes.SpringGreen,
                    Margin = new Thickness(0, 0, 0, 5)
                };
                WebView2StatusPanel.Children.Add(statusText);

                var descText = new TextBlock
                {
                    Text = ResourceProvider.GetString("LOC_HydraTorrent_WebView2Available"),
                    FontSize = 11,
                    Foreground = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0x88, 0x88, 0x88)),
                    TextWrapping = TextWrapping.Wrap
                };
                WebView2StatusPanel.Children.Add(descText);
            }
            else
            {
                var statusText = new TextBlock
                {
                    Text = "⚠️ WebView2 Runtime " + ResourceProvider.GetString("LOC_HydraTorrent_WebView2NotFound"),
                    Foreground = System.Windows.Media.Brushes.Orange,
                    Margin = new Thickness(0, 0, 0, 5)
                };
                WebView2StatusPanel.Children.Add(statusText);

                var descText = new TextBlock
                {
                    Text = ResourceProvider.GetString("LOC_HydraTorrent_WebView2RequiredDesc"),
                    FontSize = 11,
                    Foreground = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0x88, 0x88, 0x88)),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 10)
                };
                WebView2StatusPanel.Children.Add(descText);

                var downloadBtn = new Button
                {
                    Content = ResourceProvider.GetString("LOC_HydraTorrent_WebView2Download"),
                    Padding = new Thickness(15, 5, 15, 5),
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                downloadBtn.Click += (s, e) =>
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "https://developer.microsoft.com/en-us/microsoft-edge/webview2/",
                        UseShellExecute = true
                    });
                };
                WebView2StatusPanel.Children.Add(downloadBtn);
            }
        }
    }
}