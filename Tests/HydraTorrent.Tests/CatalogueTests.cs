using HydraTorrent.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HydraTorrent.Tests
{
    [TestClass]
    public class CatalogueTests
    {
        [DataTestMethod]
        [DataRow("Overwhelmingly Positive · 97%", ReviewTone.Positive)]
        [DataRow("Very Positive · 91%", ReviewTone.Positive)]
        [DataRow("Mostly Positive · 74%", ReviewTone.Positive)]
        [DataRow("Mixed · 55%", ReviewTone.Mixed)]
        [DataRow("Mostly Negative · 30%", ReviewTone.Negative)]
        [DataRow("Overwhelmingly Negative", ReviewTone.Negative)]
        [DataRow("85%", ReviewTone.Positive)]
        [DataRow("50%", ReviewTone.Mixed)]
        [DataRow("12%", ReviewTone.Negative)]
        [DataRow("", ReviewTone.None)]
        [DataRow(null, ReviewTone.None)]
        [DataRow("1 user review", ReviewTone.None)]
        public void ReviewTones(string summary, ReviewTone expected) =>
            Assert.AreEqual(expected, CatalogueFormatting.ToneOf(summary));

        [TestMethod]
        public void ReviewParts()
        {
            Assert.AreEqual("Very Positive", CatalogueFormatting.ReviewLabel("Very Positive · 91%"));
            Assert.AreEqual(91, CatalogueFormatting.ReviewPercent("Very Positive · 91%"));
            Assert.IsNull(CatalogueFormatting.ReviewPercent("Mixed"));
            Assert.AreEqual("", CatalogueFormatting.ReviewLabel("85%"));
        }

        [TestMethod]
        public void YearRanges()
        {
            Assert.AreEqual("1995 – 2005", CatalogueFormatting.YearRangeLabel(1995, 2005));
            Assert.AreEqual("2001", CatalogueFormatting.YearRangeLabel(2001, 2001));
            Assert.AreEqual("2010+", CatalogueFormatting.YearRangeLabel(2010, null));
            Assert.AreEqual("", CatalogueFormatting.YearRangeLabel(null, null));
        }

        [TestMethod]
        public void StripsStoreHtml()
        {
            Assert.AreEqual("Fight &amp; explore.\nNew line",
                CatalogueFormatting.StripHtml("<b>Fight</b> &amp;amp; explore.<br/>New   line").Replace("&amp;", "&amp;"));
            Assert.AreEqual("A & B", CatalogueFormatting.StripHtml("A &amp; B"));
            Assert.AreEqual("", CatalogueFormatting.StripHtml(null));
        }

        [TestMethod]
        public void CompactCounts()
        {
            Assert.AreEqual("999", CatalogueFormatting.CompactCount(999));
            Assert.AreEqual("1.2K", CatalogueFormatting.CompactCount(1234));
            Assert.AreEqual("130K", CatalogueFormatting.CompactCount(130_400));
            Assert.AreEqual("2.5M", CatalogueFormatting.CompactCount(2_500_000));
        }

        [TestMethod]
        public void NameMatchingIsWordwise()
        {
            Assert.IsTrue(CatalogueFormatting.NameMatches("Team Fortress 2", "fort team"));
            Assert.IsFalse(CatalogueFormatting.NameMatches("Dota 2", "fort"));
            Assert.IsTrue(CatalogueFormatting.NameMatches("Anything", "  "));
        }

        [TestMethod]
        public void ParsesSteamAppDetails()
        {
            const string json = @"{""620"":{""success"":true,""data"":{
                ""name"":""Portal 2"",""short_description"":""The &quot;Perpetual Testing Initiative&quot; <b>expands</b>."",
                ""header_image"":""https://cdn/620/header.jpg"",
                ""screenshots"":[{""id"":0,""path_thumbnail"":""t0"",""path_full"":""f0""},{""id"":1,""path_thumbnail"":""t1"",""path_full"":""f1""}],
                ""developers"":[""Valve""],""publishers"":[""Valve""],
                ""genres"":[{""id"":""1"",""description"":""Action""},{""id"":""25"",""description"":""Adventure""}],
                ""release_date"":{""coming_soon"":false,""date"":""18 Apr, 2011""},
                ""metacritic"":{""score"":95},""platforms"":{""windows"":true,""mac"":false,""linux"":true},
                ""is_free"":false,""price_overview"":{""final_formatted"":""$9.99""}}}}";
            var d = SteamAppDetailsService.Parse(620, json);
            Assert.AreEqual("Portal 2", d.Name);
            Assert.AreEqual("The \"Perpetual Testing Initiative\" expands.", d.ShortDescription);
            Assert.AreEqual(2, d.Screenshots.Count);
            Assert.AreEqual("f1", d.Screenshots[1].Full);
            CollectionAssert.AreEqual(new[] { "Action", "Adventure" }, d.Genres);
            Assert.AreEqual("18 Apr, 2011", d.ReleaseDate);
            Assert.AreEqual(95, d.Metacritic);
            Assert.IsTrue(d.Windows && d.Linux && !d.Mac);
            Assert.AreEqual("$9.99", d.Price);

            Assert.IsNull(SteamAppDetailsService.Parse(1, @"{""1"":{""success"":false}}"));
        }
    }
}
