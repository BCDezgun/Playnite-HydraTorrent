using HydraTorrent.Models;
using HydraTorrent.Services.Downloads;
using HydraTorrent.Services.Steam;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace HydraTorrent.Tests
{
    [TestClass]
    public class SteamDownloaderTests
    {
        private string _dir;

        [TestInitialize]
        public void Setup()
        {
            _dir = Path.Combine(Path.GetTempPath(), "HydraTorrentTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        private SteamDownloader Downloader(string exe = null) =>
            new SteamDownloader(_dir, () => new AureliaCli(exe ?? AureliaCliTests.FakePath), null)
            {
                PauseGracePeriod = TimeSpan.FromMilliseconds(500)
            };

        private static async Task<DownloadStatus> WaitFor(SteamDownloader d, string id, Func<DownloadStatus, bool> done, int seconds = 20)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(seconds))
            {
                var s = d.Get(id);
                if (s != null && done(s)) return s;
                await Task.Delay(100);
            }
            Assert.Fail($"timed out; last state {d.Get(id)?.State}");
            return null;
        }

        [TestMethod]
        public void UrisAndIdsRoundTrip()
        {
            Assert.AreEqual("aurelia:install/570", SteamDownloader.BuildUri(SteamOperation.Install, 570));
            Assert.IsTrue(SteamDownloader.TryParseUri("aurelia:verify/42", out var op, out var app));
            Assert.AreEqual(SteamOperation.Verify, op);
            Assert.AreEqual(42, app);
            Assert.IsFalse(SteamDownloader.TryParseUri("aurelia:install/abc", out _, out _));
            Assert.IsFalse(SteamDownloader.TryParseUri("magnet:?xt=urn:btih:abc", out _, out _));

            Assert.AreEqual("steam_570", SteamDownloader.GetId(570));
            Assert.IsTrue(SteamDownloader.TryGetAppId("steam_570", out var id) && id == 570);
            Assert.IsFalse(SteamDownloader.IsSteamId("dl_abcdef"));
        }

        [TestMethod]
        public void DownloadManagerPredictsSteamIds()
        {
            Assert.AreEqual("steam_440", DownloadManager.PredictId(new[] { "aurelia:update/440" }));
            Assert.IsNull(DownloadManager.PredictId(new[] { "aurelia:bogus/440" }));
        }

        [TestMethod]
        public void SteamLinkIsItsOwnDownloadOption()
        {
            var options = DownloadOption.FromUris(new[] { "aurelia:install/10", "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567" });
            Assert.AreEqual(1, options.Count);
            Assert.AreEqual(DownloadMethod.Steam, options[0].Method);
            Assert.AreEqual("Steam (Aurelia)", options[0].Label);
            Assert.AreEqual("Steam", DownloadOption.DescribeLinkTypes(new[] { "aurelia:install/10" }));
        }

        [TestMethod]
        public async Task InstallRunsToCompletionAndFindsTheFolder()
        {
            var d = Downloader();
            await d.StartAsync();
            var id = await d.AddAsync(new DownloadRequest { Uris = { "aurelia:install/620" }, DisplayName = "Portal 2", SavePath = @"D:\Lib" });
            Assert.AreEqual("steam_620", id);

            var s = await WaitFor(d, id, x => x.IsComplete || x.State == DownloadState.Error);
            Assert.AreEqual(DownloadState.Completed, s.State, s.Error);
            Assert.AreEqual(1.0, s.Progress);
            Assert.AreEqual(DownloadKind.Steam, s.Kind);
            Assert.AreEqual(@"C:\Games\steamapps\common\Fake 620", s.ContentPath);
            Assert.AreEqual(@"D:\Lib", s.SavePath);
            Assert.AreEqual(100L, s.TotalSize);
        }

        [TestMethod]
        public async Task QueuedItemsStayPausedUntilResumed()
        {
            var d = Downloader();
            await d.StartAsync();
            var id = await d.AddAsync(new DownloadRequest { Uris = { "aurelia:install/30" }, StartPaused = true });
            Assert.AreEqual(DownloadState.Paused, d.Get(id).State);
            Assert.IsTrue(d.Get(id).IsPaused);

            await d.ResumeAsync(id);
            var s = await WaitFor(d, id, x => x.IsComplete);
            Assert.AreEqual(DownloadState.Completed, s.State);
        }

        [TestMethod]
        public async Task FailedInstallReportsAFriendlyError()
        {
            var d = Downloader();
            await d.StartAsync();
            var id = await d.AddAsync(new DownloadRequest { Uris = { "aurelia:install/77" } });
            var s = await WaitFor(d, id, x => x.State == DownloadState.Error);
            StringAssert.Contains(s.Error, "Not signed in");
        }

        [TestMethod]
        public async Task PauseStopsARunningInstall()
        {
            var d = Downloader();
            await d.StartAsync();
            var id = await d.AddAsync(new DownloadRequest { Uris = { "aurelia:install/99" } });   // never finishes by itself
            await WaitFor(d, id, x => x.State == DownloadState.Downloading);

            var clock = Stopwatch.StartNew();
            await d.PauseAsync(id);
            Assert.AreEqual(DownloadState.Paused, d.Get(id).State);
            Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(15), $"pause took {clock.Elapsed}");
        }

        [TestMethod]
        public async Task RegistrySurvivesARestartAsPaused()
        {
            var d = Downloader();
            await d.StartAsync();
            var id = await d.AddAsync(new DownloadRequest { Uris = { "aurelia:install/5" }, DisplayName = "Kept", StartPaused = true });

            var again = Downloader();
            await again.StartAsync();
            var s = again.Get(id);
            Assert.IsNotNull(s);
            Assert.AreEqual("Kept", s.Name);
            Assert.AreEqual(DownloadState.Paused, s.State);

            await again.RemoveAsync(id, false);
            Assert.IsFalse(again.Contains(id));
        }

        [TestMethod]
        public async Task RefusesWhenAureliaIsMissing()
        {
            var d = Downloader(Path.Combine(_dir, "missing.exe"));
            await d.StartAsync();
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
                d.AddAsync(new DownloadRequest { Uris = new List<string> { "aurelia:install/1" } }));
        }

        [TestMethod]
        public void DescribeErrorIsUserFacing()
        {
            var r = new AureliaRunResult { ExitCode = 85, Error = new AureliaError { Type = "disk_full", Message = "x" } };
            StringAssert.Contains(SteamDownloader.DescribeError(r), "free space");
        }
    }
}
