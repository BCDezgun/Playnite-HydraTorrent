using HydraTorrent.Services.Steam;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HydraTorrent.Tests
{
    /// <summary>Runs the real process plumbing against a fake aurelia (a batch script), with no windows.</summary>
    [TestClass]
    public class AureliaCliTests
    {
        internal static string FakePath =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Fakes", "fake-aurelia.cmd");

        private static AureliaCli Fake() => new AureliaCli(FakePath);

        [TestMethod]
        public void StartInfoIsWindowlessAndJson()
        {
            var psi = new AureliaCli(@"C:\tools\aurelia.exe", @"C:\cfg").BuildStartInfo(new[] { "install", "440" });
            Assert.IsTrue(psi.CreateNoWindow, "no console window");
            Assert.IsFalse(psi.UseShellExecute);
            Assert.AreEqual(ProcessWindowStyle.Hidden, psi.WindowStyle);
            Assert.IsFalse(psi.ErrorDialog);
            Assert.IsTrue(psi.RedirectStandardInput && psi.RedirectStandardOutput && psi.RedirectStandardError);
            Assert.AreEqual("--json install 440", psi.Arguments);
            Assert.AreEqual(@"C:\cfg", psi.EnvironmentVariables["AURELIA_CONFIG_DIR"]);
        }

        [TestMethod]
        public void QuotesArgumentsLikeTheCRuntime()
        {
            Assert.AreEqual("plain", AureliaCli.QuoteArgument("plain"));
            Assert.AreEqual("\"\"", AureliaCli.QuoteArgument(""));
            Assert.AreEqual("\"D:\\Steam Library\"", AureliaCli.QuoteArgument(@"D:\Steam Library"));
            Assert.AreEqual("\"D:\\Steam Library\\\\\"", AureliaCli.QuoteArgument(@"D:\Steam Library\"));
            Assert.AreEqual("\"say \\\"hi\\\"\"", AureliaCli.QuoteArgument("say \"hi\""));
            Assert.AreEqual(@"C:\no\spaces\", AureliaCli.QuoteArgument(@"C:\no\spaces\"));
        }

        [TestMethod]
        public void PlayArgumentsFollowTheLaunchMode()
        {
            CollectionAssert.AreEqual(new[] { "play", "10" }, AureliaCli.BuildPlayArgs(10, SteamLaunchMode.Automatic));
            CollectionAssert.AreEqual(new[] { "play", "10", "--steam-mode", "none" }, AureliaCli.BuildPlayArgs(10, SteamLaunchMode.Standalone));
            CollectionAssert.AreEqual(new[] { "play", "10", "--steam" }, AureliaCli.BuildPlayArgs(10, SteamLaunchMode.HostSteam));
        }

        [TestMethod]
        public void BridgingFallsBackToStandaloneWithoutASteamClient()
        {
            Assert.AreEqual(SteamLaunchMode.Standalone, AureliaCli.EffectiveLaunchMode(SteamLaunchMode.HostSteam, steamInstalled: false));
            Assert.AreEqual(SteamLaunchMode.HostSteam, AureliaCli.EffectiveLaunchMode(SteamLaunchMode.HostSteam, steamInstalled: true));
            Assert.AreEqual(SteamLaunchMode.Automatic, AureliaCli.EffectiveLaunchMode(SteamLaunchMode.Automatic, steamInstalled: false));
            Assert.AreEqual(SteamLaunchMode.Standalone, AureliaCli.EffectiveLaunchMode(SteamLaunchMode.Standalone, steamInstalled: true));
        }

        [TestMethod]
        public async Task MissingBinaryThrows()
        {
            var cli = new AureliaCli(Path.Combine(Path.GetTempPath(), "no-such-aurelia.exe"));
            Assert.IsFalse(cli.IsAvailable);
            await Assert.ThrowsExceptionAsync<FileNotFoundException>(() => cli.GetHealthAsync());
        }

        [TestMethod]
        public async Task InstallStreamsProgressFromStderrAndSucceeds()
        {
            var events = new ConcurrentQueue<AureliaProgress>();
            var r = await Fake().InstallAsync(440, @"D:\Steam Library", events.Enqueue, CancellationToken.None);
            Assert.IsTrue(r.Ok, r.Error?.ToString());
            Assert.AreEqual(2, events.Count);
            var first = events.First();
            Assert.AreEqual(0.4, first.Fraction, 1e-9);
            Assert.AreEqual(20, first.SpeedBytesPerSecond);
            Assert.AreEqual("verifying", events.Last().State);
            Assert.AreEqual("result", (string)r.Json["event"]);
        }

        [TestMethod]
        public async Task FailureCarriesTypedError()
        {
            var r = await Fake().InstallAsync(77, null, null, CancellationToken.None);
            Assert.IsFalse(r.Ok);
            Assert.AreEqual(77, r.ExitCode);
            Assert.AreEqual("auth_required", r.Error.Type);
        }

        [TestMethod]
        public async Task HealthLibraryAndInstallPath()
        {
            var cli = Fake();
            var health = await cli.GetHealthAsync();
            Assert.IsTrue(health.LoggedIn);
            Assert.AreEqual("tester", health.Account);

            var games = await cli.ListLibraryAsync();
            CollectionAssert.AreEqual(new[] { 570, 440 }, games.Select(g => g.AppId).ToArray());

            Assert.AreEqual(@"C:\Games\steamapps\common\Fake 620", await cli.GetInstallPathAsync(620));
        }

        [TestMethod]
        public async Task PasswordGoesThroughEnvironmentNotArguments()
        {
            var psi = Fake().BuildStartInfo(new[] { "login", "--username", "me" });
            Assert.IsFalse(psi.Arguments.Contains("hunter2"));

            string askedFor = null;
            var r = await Fake().LoginWithPasswordAsync("me", "hunter2", null,
                type => { askedFor = type; return "ABCDE"; }, null, CancellationToken.None);
            Assert.IsTrue(r.Ok, r.Error?.ToString());
            Assert.AreEqual("email", askedFor);
            // The fake echoes the password it got from AURELIA_PASSWORD and the code it read on stdin.
            Assert.AreEqual("hunter2-ABCDE", (string)r.Json["account"]);
        }

        [TestMethod]
        public async Task DecliningTheGuardPromptCancels()
        {
            var r = await Fake().LoginWithPasswordAsync("me", "pw", null, type => null, null, CancellationToken.None);
            Assert.IsFalse(r.Ok);
            Assert.AreEqual(83, r.ExitCode);
            Assert.AreEqual("cancelled", r.Error.Type);
        }

        [TestMethod]
        public async Task CancellationEndsTheProcessTree()
        {
            using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600)))
            {
                var clock = Stopwatch.StartNew();
                var r = await Fake().InstallAsync(99, null, null, cts.Token);   // the fake's slow install
                Assert.IsTrue(r.Cancelled);
                Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
            }
        }

        [TestMethod]
        public async Task PlayReportsTheProcessAndWaits()
        {
            int pid = 0;
            var clock = Stopwatch.StartNew();
            var r = await Fake().PlayAsync(10, p => pid = p.Id, CancellationToken.None, SteamLaunchMode.Standalone);
            Assert.IsTrue(r.Ok, r.Error?.ToString());
            Assert.AreNotEqual(0, pid);
            Assert.IsTrue(clock.Elapsed >= TimeSpan.FromMilliseconds(500), "play blocks for the session");
        }
    }
}
