using HydraTorrent.Services.Steam;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace HydraTorrent.Tests
{
    [TestClass]
    public class AureliaJsonTests
    {
        // Verbatim shape of Aurelia 0.5.8's emit_progress_json (src/app/commands/common.rs).
        private const string ProgressLine =
            "{\"event\":\"progress\",\"state\":\"downloading\",\"bytes_downloaded\":2500,\"reused_bytes\":500," +
            "\"fetch_bytes\":9500,\"total_bytes\":10000,\"percent\":25.0,\"depot_id\":731,\"depot_bytes_downloaded\":2500," +
            "\"depot_total_bytes\":10000,\"depot_percent\":25.0,\"speed_bps\":1048576,\"eta_seconds\":7,\"file\":\"bin/game.exe\"}";

        [TestMethod]
        public void ParsesProgressEvent()
        {
            var p = AureliaJson.ParseProgress(AureliaJson.TryParseObject(ProgressLine));
            Assert.IsNotNull(p);
            Assert.AreEqual("downloading", p.State);
            Assert.AreEqual(2500, p.BytesDownloaded);
            Assert.AreEqual(10000, p.TotalBytes);
            Assert.AreEqual(500, p.ReusedBytes);
            Assert.AreEqual(0.25, p.Fraction, 1e-9);
            Assert.AreEqual(1048576, p.SpeedBytesPerSecond);
            Assert.AreEqual(7L, p.EtaSeconds);
            Assert.AreEqual("bin/game.exe", p.File);
        }

        [TestMethod]
        public void ProgressWithoutTotalsFallsBackToPercentAndNullEta()
        {
            var p = AureliaJson.ParseProgress(JObject.Parse(
                "{\"event\":\"progress\",\"state\":\"queued\",\"total_bytes\":0,\"percent\":60,\"eta_seconds\":null}"));
            Assert.AreEqual(0.6, p.Fraction, 1e-9);
            Assert.IsNull(p.EtaSeconds);
        }

        [TestMethod]
        public void NonProgressEventsAreNotProgress()
        {
            Assert.IsNull(AureliaJson.ParseProgress(JObject.Parse("{\"event\":\"qr_scanned\"}")));
            Assert.IsNull(AureliaJson.ParseProgress(null));
        }

        [TestMethod]
        public void TryParseObjectIgnoresLogTextAndArrays()
        {
            Assert.IsNull(AureliaJson.TryParseObject("WARN something happened"));
            Assert.IsNull(AureliaJson.TryParseObject("[1,2]"));
            Assert.IsNull(AureliaJson.TryParseObject("{broken"));
            Assert.IsNull(AureliaJson.TryParseObject("   "));
            Assert.IsNotNull(AureliaJson.TryParseObject("  {\"a\":1}  "));
        }

        [TestMethod]
        public void ParsesErrorObjectAndFailedResult()
        {
            // Exactly what `aurelia --json account` printed while signed out.
            var e = AureliaJson.ParseError(JObject.Parse(
                "{\"error\":\"not logged in — run `aurelia login` first\",\"hint\":\"run `aurelia login`\",\"type\":\"auth_required\"}"));
            Assert.AreEqual("auth_required", e.Type);
            StringAssert.Contains(e.Message, "not logged in");
            Assert.AreEqual("run `aurelia login`", e.Hint);

            var r = AureliaJson.ParseError(JObject.Parse(
                "{\"event\":\"result\",\"schema\":1,\"app_id\":10,\"ok\":false,\"type\":\"disk_full\",\"error\":\"no space\"}"));
            Assert.AreEqual("disk_full", r.Type);

            Assert.IsNull(AureliaJson.ParseError(JObject.Parse("{\"event\":\"result\",\"schema\":1,\"ok\":true}")));
            Assert.IsNull(AureliaJson.ParseError(JObject.Parse("{\"logged_in\":true}")));
        }

        [TestMethod]
        public void ParsesHealthSignedOutAndSignedIn()
        {
            // Verbatim output of `aurelia --json login --health` with no session.
            var signedOut = AureliaJson.ParseHealth(JToken.Parse(
                "{\n  \"account\": null,\n  \"daemon\": false,\n  \"logged_in\": false,\n  \"steam_id\": null,\n  \"web_token\": false\n}"));
            Assert.IsFalse(signedOut.LoggedIn);
            Assert.IsNull(signedOut.Account);
            Assert.IsNull(signedOut.SteamId);

            var signedIn = AureliaJson.ParseHealth(JToken.Parse(
                "{\"account\":\"gabe\",\"daemon\":true,\"logged_in\":true,\"steam_id\":76561197960287930,\"web_token\":false}"));
            Assert.IsTrue(signedIn.LoggedIn);
            Assert.AreEqual("gabe", signedIn.Account);
            Assert.AreEqual("76561197960287930", signedIn.SteamId);
            Assert.IsTrue(signedIn.Daemon);
        }

        [TestMethod]
        public void ParsesLibraryEntries()
        {
            // Field names from Aurelia's tests/cli_json_shapes.rs and library.rs.
            var list = AureliaJson.ParseLibrary(JToken.Parse(@"[
              {""app_id"":570,""name"":""Dota 2"",""playtime_forever_minutes"":42,""is_installed"":true,
               ""install_path"":""C:\\SteamLibrary\\steamapps\\common\\dota 2 beta"",""is_owned"":true,""is_family_shared"":false,
               ""size_on_disk"":1000,""update_available"":true,""type"":""game"",
               ""assets"":{""header"":""https://cdn/570/header.jpg"",""capsule"":""c"",""hero"":""h"",""logo"":""l""},
               ""store_url"":""https://store.steampowered.com/app/570"",""collections"":[]},
              {""app_id"":440,""name"":""Team Fortress 2"",""is_installed"":false,""install_path"":null,""is_owned"":false,
               ""is_family_shared"":true,""size_on_disk"":null,""type"":null},
              {""app_id"":0,""name"":""broken""}
            ]"));
            Assert.AreEqual(2, list.Count);
            var dota = list[0];
            Assert.AreEqual(570, dota.AppId);
            Assert.IsTrue(dota.IsInstalled);
            Assert.AreEqual(@"C:\SteamLibrary\steamapps\common\dota 2 beta", dota.InstallPath);
            Assert.AreEqual(true, dota.IsOwned);
            Assert.AreEqual(1000L, dota.SizeOnDisk);
            Assert.IsTrue(dota.UpdateAvailable);
            Assert.AreEqual("https://cdn/570/header.jpg", dota.HeaderUrl);
            var tf2 = list[1];
            Assert.IsTrue(tf2.IsFamilyShared);
            Assert.AreEqual(false, tf2.IsOwned);
            Assert.IsNull(tf2.InstallPath);
            Assert.IsNull(tf2.SizeOnDisk);
        }

        [TestMethod]
        public void EmptyLibraryAndWrappedLibrary()
        {
            Assert.AreEqual(0, AureliaJson.ParseLibrary(JToken.Parse("[]")).Count);
            Assert.AreEqual(1, AureliaJson.ParseLibrary(JToken.Parse("{\"games\":[{\"app_id\":7,\"name\":\"x\"}]}")).Count);
            Assert.AreEqual(0, AureliaJson.ParseLibrary(null).Count);
        }

        [TestMethod]
        public void ParsesAvailableAndBacklog()
        {
            // Verbatim `aurelia --json available 440` for a game that isn't installed.
            Assert.IsNull(AureliaJson.ParseAvailablePath(JToken.Parse(
                "{\"app_id\":440,\"available\":false,\"install_path\":null,\"pinned\":false,\"pinned_manifests\":{}}")));
            Assert.AreEqual(@"D:\Games\X", AureliaJson.ParseAvailablePath(JToken.Parse(
                "{\"app_id\":1,\"available\":true,\"install_path\":\"D:\\\\Games\\\\X\"}")));

            var backlog = AureliaJson.ParseBacklog(JToken.Parse(
                "[{\"app_id\":42,\"name\":\"G\",\"state\":\"paused\",\"downloaded_bytes\":30,\"total_bytes\":120,\"percent\":25.0,\"is_downloading\":false}]"));
            Assert.AreEqual(1, backlog.Count);
            Assert.AreEqual("paused", backlog[0].State);
            Assert.AreEqual(0.25, backlog[0].Fraction, 1e-9);
        }

        [TestMethod]
        public void DocumentParserFindsResultAfterOtherLines()
        {
            var t = AureliaJson.TryParseDocument("{\"event\":\"pausing\",\"app_id\":1}\n{\"event\":\"result\",\"schema\":1,\"ok\":true}\n");
            Assert.AreEqual("result", (string)t["event"]);
            Assert.IsNull(AureliaJson.TryParseDocument(""));
        }

        [TestMethod]
        public void ExitCodesMapToDocumentedTypes()
        {
            Assert.IsNull(AureliaJson.ErrorTypeForExitCode(0));
            Assert.AreEqual("auth_required", AureliaJson.ErrorTypeForExitCode(77));
            Assert.AreEqual("cancelled", AureliaJson.ErrorTypeForExitCode(83));
            Assert.AreEqual("disk_full", AureliaJson.ErrorTypeForExitCode(85));
            Assert.AreEqual("steam_running", AureliaJson.ErrorTypeForExitCode(89));
            Assert.AreEqual("unknown", AureliaJson.ErrorTypeForExitCode(1));
        }
    }
}
