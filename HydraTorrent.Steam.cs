using HydraTorrent.Models;
using HydraTorrent.Services;
using HydraTorrent.Services.Downloads;
using HydraTorrent.Services.Steam;
using HydraTorrent.Views;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace HydraTorrent
{
    /// <summary>
    /// Steam without the Steam client: install, update, verify, launch and uninstall games the user owns
    /// on Steam through Aurelia (opt-in, Settings → Steam). Installs, updates and verifies go through the
    /// plugin's download queue like any other download.
    /// </summary>
    public partial class HydraTorrent
    {
        public const string SteamSourceName = "Steam (Aurelia)";
        private static readonly TimeSpan OwnedCacheAge = TimeSpan.FromMinutes(10);

        private List<AureliaLibraryEntry> _ownedSteamApps;
        private DateTime _ownedSteamAppsAt;
        private readonly SemaphoreSlim _ownedLock = new SemaphoreSlim(1, 1);

        /// <summary>The aurelia.exe to use: the user's own if set, otherwise the plugin's pinned copy.</summary>
        public string ResolveAureliaPath()
        {
            var custom = settings?.Settings?.AureliaPath;
            return !string.IsNullOrWhiteSpace(custom)
                ? custom.Trim().Trim('"')
                : AureliaInstaller.ManagedPath(GetPluginUserDataPath());
        }

        /// <summary>An Aurelia runner whether or not Steam support is on (the settings page signs in before enabling).</summary>
        public AureliaCli CreateAurelia() => new AureliaCli(ResolveAureliaPath());

        /// <summary>The Aurelia to use for Steam games, or null while Steam support is off.</summary>
        public AureliaCli GetAurelia() =>
            settings?.Settings?.EnableSteamBackend == true ? CreateAurelia() : null;

        public bool IsSteamBackendReady => GetAurelia()?.IsAvailable == true;

        /// <summary>Games on the signed-in Steam account (cached for a few minutes); empty when unavailable.</summary>
        public async Task<IReadOnlyList<AureliaLibraryEntry>> GetOwnedSteamLibraryAsync(bool refresh = false)
        {
            var cli = GetAurelia();
            if (cli == null || !cli.IsAvailable) return new List<AureliaLibraryEntry>();

            await _ownedLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!refresh && _ownedSteamApps != null && DateTime.UtcNow - _ownedSteamAppsAt < OwnedCacheAge)
                    return _ownedSteamApps;
                _ownedSteamApps = await cli.ListLibraryAsync().ConfigureAwait(false);
                _ownedSteamAppsAt = DateTime.UtcNow;
                logger.Info($"[Steam] {_ownedSteamApps.Count} games on the signed-in account");
                return _ownedSteamApps;
            }
            catch (Exception ex)
            {
                logger.Warn($"[Steam] Could not list the Steam library: {ex.Message}");
                return _ownedSteamApps ?? new List<AureliaLibraryEntry>();
            }
            finally
            {
                _ownedLock.Release();
            }
        }

        public void ForgetOwnedSteamApps() => _ownedSteamApps = null;

        /// <summary>The library game for a Steam app, if the plugin already added it.</summary>
        public Game FindSteamGame(int appId)
        {
            foreach (var g in PlayniteApi.Database.Games.Where(g => g.PluginId == Id).ToList())
            {
                var data = GetHydraData(g);
                if (data?.SteamAppId == appId) return g;
            }
            return null;
        }

        /// <summary>Adds an owned Steam game to the library (or returns the existing entry), with Steam metadata.</summary>
        public Game ImportSteamGame(int appId, string name)
        {
            var existing = FindSteamGame(appId);
            if (existing != null) return existing;

            var game = PlayniteApi.Database.ImportGame(new GameMetadata
            {
                Name = name,
                Source = new MetadataNameProperty(SteamSourceName),
                IsInstalled = false
            });
            if (game == null) return null;

            game.PluginId = Id;
            PlayniteApi.Database.Games.Update(game);
            SaveHydraData(game, new TorrentResult
            {
                Name = name,
                GameName = name,
                Source = SteamSourceName,
                SteamAppId = appId,
                Uris = new List<string> { SteamDownloader.BuildUri(SteamOperation.Install, appId) }
            });

            if (settings.Settings.AutoDownloadMetadata)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var fresh = PlayniteApi.Database.Games.Get(game.Id);
                        if (fresh != null && await new SteamMetadataService(PlayniteApi).ApplyMetadataForAppIdAsync(fresh, appId))
                            PlayniteApi.Database.Games.Update(fresh);
                    }
                    catch (Exception ex)
                    {
                        logger.Warn($"[Steam] Metadata for {name} failed: {ex.Message}");
                    }
                });
            }
            return game;
        }

        /// <summary>
        /// Puts a Steam install, update or verify into the download queue. An install of a game Aurelia
        /// already has on disk just marks it installed.
        /// </summary>
        public async Task QueueSteamOperationAsync(Game game, int appId, SteamOperation op)
        {
            var cli = GetAurelia();
            if (cli == null || !cli.IsAvailable)
            {
                PlayniteApi.Dialogs.ShowErrorMessage(
                    ResourceProvider.GetString("LOC_HydraTorrent_SteamNotReady"),
                    ResourceProvider.GetString("LOC_HydraTorrent_Error"));
                return;
            }

            if (op == SteamOperation.Install)
            {
                var path = await cli.GetInstallPathAsync(appId);
                if (path != null)
                {
                    MarkSteamGameInstalled(game, path);
                    PlayniteApi.Notifications.Add(new NotificationMessage("HydraTorrent-steam-" + appId,
                        string.Format(ResourceProvider.GetString("LOC_HydraTorrent_SteamAlreadyInstalled"), game.Name),
                        NotificationType.Info));
                    return;
                }
            }
            else
            {
                // A finished download hides live progress for its game; an update or verify needs it back.
                GetCompletedManager()?.RemoveFromCompleted(game.Id);
            }

            var data = GetHydraData(game) ?? new TorrentResult { Name = game.Name, GameName = game.Name, Source = SteamSourceName };
            data.SteamAppId = appId;
            data.Source = SteamSourceName;
            data.Uris = new List<string> { SteamDownloader.BuildUri(op, appId) };
            data.DownloadUris = new List<string>();
            data.QueueStatus = null;
            data.QueuePosition = -1;
            SaveHydraData(game, data);

            await Application.Current.Dispatcher.InvokeAsync(() => InstallGame(game, data));
        }

        /// <summary>Called by the monitor when a Steam download finishes.</summary>
        public async Task FinishSteamOperationAsync(TorrentResult item, DownloadStatus status)
        {
            if (!item.GameId.HasValue) return;
            var game = PlayniteApi.Database.Games.Get(item.GameId.Value);
            if (game == null) return;

            var path = status.ContentPath;
            if (string.IsNullOrEmpty(path) && SteamDownloader.TryGetAppId(status.Id, out var appId))
            {
                var cli = GetAurelia();
                if (cli != null) path = await cli.GetInstallPathAsync(appId);
            }

            item.IsConfigured = true;
            item.DetectedType = GameType.Portable;
            item.ExecutablePath = null;
            MarkSteamGameInstalled(game, path);
        }

        private void MarkSteamGameInstalled(Game game, string installPath)
        {
            game.IsInstalling = false;
            game.IsInstalled = true;
            if (!string.IsNullOrEmpty(installPath)) game.InstallDirectory = installPath;
            PlayniteApi.Database.Games.Update(game);
            ForgetOwnedSteamApps();
        }

        // ── Playnite integration: play, uninstall, menu ────────────────────

        public override IEnumerable<PlayController> GetPlayActions(GetPlayActionsArgs args)
        {
            if (args.Game.PluginId != Id) yield break;
            var data = GetHydraData(args.Game);
            if (data?.IsSteamBacked == true)
                yield return new AureliaPlayController(args.Game, this, data.SteamAppId.Value);
        }

        public override IEnumerable<UninstallController> GetUninstallActions(GetUninstallActionsArgs args)
        {
            if (args.Game.PluginId != Id) yield break;
            var data = GetHydraData(args.Game);
            if (data?.IsSteamBacked == true)
                yield return new AureliaUninstallController(args.Game, this, data.SteamAppId.Value);
        }

        public override IEnumerable<GameMenuItem> GetGameMenuItems(GetGameMenuItemsArgs args)
        {
            if (args.Games == null || args.Games.Count != 1) yield break;
            var game = args.Games[0];
            if (game.PluginId != Id || !game.IsInstalled) yield break;
            var data = GetHydraData(game);
            if (data?.IsSteamBacked != true) yield break;

            int appId = data.SteamAppId.Value;
            var section = ResourceProvider.GetString("LOC_HydraTorrent_SteamMenuSection");
            yield return new GameMenuItem
            {
                MenuSection = section,
                Description = ResourceProvider.GetString("LOC_HydraTorrent_SteamMenuUpdate"),
                Action = a => _ = QueueSteamOperationAsync(game, appId, SteamOperation.Update)
            };
            yield return new GameMenuItem
            {
                MenuSection = section,
                Description = ResourceProvider.GetString("LOC_HydraTorrent_SteamMenuVerify"),
                Action = a => _ = QueueSteamOperationAsync(game, appId, SteamOperation.Verify)
            };
        }

        private void NotifySteamError(string id, string format, string gameName, string error)
        {
            PlayniteApi.Notifications.Add(new NotificationMessage(id,
                string.Format(ResourceProvider.GetString(format), gameName, error),
                NotificationType.Error));
        }

        /// <summary>Installs through the download queue, then reports the install folder to Playnite.</summary>
        private class SteamInstallController : InstallController
        {
            private readonly HydraTorrent _plugin;
            private readonly int _appId;
            private System.Timers.Timer _timer;

            public SteamInstallController(Game game, HydraTorrent plugin, int appId) : base(game)
            {
                _plugin = plugin;
                _appId = appId;
                Name = ResourceProvider.GetString("LOC_HydraTorrent_SteamInstallAction");
            }

            public override void Install(InstallActionArgs args)
            {
                _ = _plugin.QueueSteamOperationAsync(Game, _appId, SteamOperation.Install);
                _timer = new System.Timers.Timer(2000) { AutoReset = true };
                _timer.Elapsed += (s, e) => Check();
                _timer.Start();
            }

            private void Check()
            {
                var game = _plugin.PlayniteApi.Database.Games.Get(Game.Id);
                if (game == null) { _timer?.Stop(); return; }

                if (game.IsInstalled)
                {
                    _timer?.Stop();
                    InvokeOnInstalled(new GameInstalledEventArgs(new GameInstallationData { InstallDirectory = game.InstallDirectory }));
                    return;
                }

                // Gave up (refused, cancelled or removed from the queue): stop watching.
                bool queued = _plugin.DownloadQueue.Any(q => q.GameId == Game.Id);
                if (!queued && !game.IsInstalling) _timer?.Stop();
            }

            public override void Dispose()
            {
                _timer?.Stop();
                _timer?.Dispose();
                base.Dispose();
            }
        }

        /// <summary>
        /// Starts the game with <c>aurelia play</c> (no console window) and reports the session to Playnite.
        /// Aurelia's play command stays alive until the game exits, so its lifetime is the play session.
        /// </summary>
        private class AureliaPlayController : PlayController
        {
            private readonly HydraTorrent _plugin;
            private readonly int _appId;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();

            public AureliaPlayController(Game game, HydraTorrent plugin, int appId) : base(game)
            {
                _plugin = plugin;
                _appId = appId;
                Name = ResourceProvider.GetString("LOC_HydraTorrent_SteamPlayAction");
            }

            public override void Play(PlayActionArgs args)
            {
                var cli = _plugin.GetAurelia();
                if (cli == null || !cli.IsAvailable)
                {
                    _plugin.PlayniteApi.Dialogs.ShowErrorMessage(
                        ResourceProvider.GetString("LOC_HydraTorrent_SteamNotReady"),
                        ResourceProvider.GetString("LOC_HydraTorrent_Error"));
                    InvokeOnStopped(new GameStoppedEventArgs());
                    return;
                }

                var configured = (SteamLaunchMode)_plugin.GetSettings().Settings.SteamLaunchModeIndex;
                bool steamInstalled = AureliaCli.IsSteamClientInstalled();
                var mode = AureliaCli.EffectiveLaunchMode(configured, steamInstalled);
                if (mode != configured)
                {
                    _plugin.PlayniteApi.Notifications.Add(new NotificationMessage("HydraTorrent-steam-nohost",
                        string.Format(ResourceProvider.GetString("LOC_HydraTorrent_SteamNoClientFallback"), Game.Name),
                        NotificationType.Info));
                }

                _ = Task.Run(async () =>
                {
                    var clock = Stopwatch.StartNew();
                    bool started = false;
                    AureliaRunResult r = null;
                    try
                    {
                        r = await cli.PlayAsync(_appId, p =>
                        {
                            started = true;
                            InvokeOnStarted(new GameStartedEventArgs { StartedProcessId = p.Id });
                        }, _cts.Token, mode);
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex, $"[Steam] Launch of {Game.Name} failed");
                    }

                    if (!started) InvokeOnStarted(new GameStartedEventArgs());
                    if (r == null || (!r.Ok && !r.Cancelled))
                    {
                        _plugin.NotifySteamError("HydraTorrent-steam-play-" + _appId, "LOC_HydraTorrent_SteamLaunchFailed",
                            Game.Name, r == null ? "?" : SteamDownloader.DescribeError(r));
                    }
                    InvokeOnStopped(new GameStoppedEventArgs { SessionLength = (ulong)clock.Elapsed.TotalSeconds });
                });
            }

            public override void Dispose()
            {
                _cts.Dispose();
                base.Dispose();
            }
        }

        private class AureliaUninstallController : UninstallController
        {
            private readonly HydraTorrent _plugin;
            private readonly int _appId;

            public AureliaUninstallController(Game game, HydraTorrent plugin, int appId) : base(game)
            {
                _plugin = plugin;
                _appId = appId;
                Name = ResourceProvider.GetString("LOC_HydraTorrent_SteamUninstallAction");
            }

            public override void Uninstall(UninstallActionArgs args)
            {
                var cli = _plugin.GetAurelia();
                if (cli == null || !cli.IsAvailable)
                {
                    _plugin.PlayniteApi.Dialogs.ShowErrorMessage(
                        ResourceProvider.GetString("LOC_HydraTorrent_SteamNotReady"),
                        ResourceProvider.GetString("LOC_HydraTorrent_Error"));
                    Game.IsUninstalling = false;
                    _plugin.PlayniteApi.Database.Games.Update(Game);
                    return;
                }

                _ = Task.Run(async () =>
                {
                    AureliaRunResult r = null;
                    try { r = await cli.UninstallAsync(_appId); }
                    catch (Exception ex) { logger.Error(ex, $"[Steam] Uninstall of {Game.Name} failed"); }

                    if (r?.Ok == true)
                    {
                        _plugin.ForgetOwnedSteamApps();
                        InvokeOnUninstalled(new GameUninstalledEventArgs());
                    }
                    else
                    {
                        _plugin.NotifySteamError("HydraTorrent-steam-uninstall-" + _appId, "LOC_HydraTorrent_SteamUninstallFailed",
                            Game.Name, r == null ? "?" : SteamDownloader.DescribeError(r));
                        var g = _plugin.PlayniteApi.Database.Games.Get(Game.Id);
                        if (g != null)
                        {
                            g.IsUninstalling = false;
                            _plugin.PlayniteApi.Database.Games.Update(g);
                        }
                    }
                });
            }
        }
    }
}
