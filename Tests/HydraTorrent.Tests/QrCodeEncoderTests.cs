using HydraTorrent.Services.Steam;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace HydraTorrent.Tests
{
    [TestClass]
    public class QrCodeEncoderTests
    {
        [TestMethod]
        public void ReedSolomonMatchesTheIsoExample()
        {
            // ISO/IEC 18004 Annex I: "01234567", version 1-M.
            var data = new byte[] { 0x10, 0x20, 0x0C, 0x56, 0x61, 0x80, 0xEC, 0x11, 0xEC, 0x11, 0xEC, 0x11, 0xEC, 0x11, 0xEC, 0x11 };
            var ecc = QrCodeEncoder.ReedSolomonRemainder(data, QrCodeEncoder.ReedSolomonDivisor(10));
            CollectionAssert.AreEqual(new byte[] { 0xA5, 0x24, 0xD4, 0xC1, 0xED, 0x36, 0xC7, 0x87, 0x2C, 0x55 }, ecc);
        }

        [TestMethod]
        public void FormatAndVersionBitsMatchTheStandard()
        {
            // ISO example: level M, mask 101 → 100000011001110.
            Assert.AreEqual(Convert.ToInt32("100000011001110", 2), QrCodeEncoder.FormatInfo(QrErrorCorrection.Medium, 5));
            Assert.AreEqual(0x5412, QrCodeEncoder.FormatInfo(QrErrorCorrection.Medium, 0));
            Assert.AreEqual(0x07C94, QrCodeEncoder.VersionInfo(7));
        }

        [TestMethod]
        public void GaloisFieldBasics()
        {
            Assert.AreEqual(0, QrCodeEncoder.GfMultiply(0, 123));
            Assert.AreEqual(123, QrCodeEncoder.GfMultiply(1, 123));
            Assert.AreEqual(0x1D, QrCodeEncoder.GfMultiply(0x80, 2));   // x^8 reduces to the primitive polynomial
        }

        [TestMethod]
        public void CapacityAndAlignmentTables()
        {
            Assert.AreEqual(16, QrCodeEncoder.NumDataCodewords(1, QrErrorCorrection.Medium));
            Assert.AreEqual(64, QrCodeEncoder.NumDataCodewords(4, QrErrorCorrection.Medium));
            Assert.AreEqual(216, QrCodeEncoder.NumDataCodewords(10, QrErrorCorrection.Medium));
            CollectionAssert.AreEqual(new[] { 6, 22, 38 }, QrCodeEncoder.AlignmentPatternPositions(7));
            Assert.AreEqual(0, QrCodeEncoder.AlignmentPatternPositions(1).Length);
        }

        [TestMethod]
        public void SteamChallengeFitsASmallCode()
        {
            var m = QrCodeEncoder.Encode("https://s.team/q/1/1234567890123456789");
            // 38 bytes → 4 + 8 + 304 bits = 40 codewords, fits version 3-M (44).
            Assert.AreEqual(3 * 4 + 17, m.GetLength(0), "version 3 at level M");
            // Finder pattern corners are dark, their separators light.
            Assert.IsTrue(m[0, 0] && m[0, 28] && m[28, 0]);
            Assert.IsFalse(m[7, 7]);
            // Timing pattern alternates.
            for (int i = 8; i < 21; i++) Assert.AreEqual(i % 2 == 0, m[6, i]);
            Assert.IsTrue(m[29 - 8, 8], "always-dark module");
        }

        [TestMethod]
        public void TooLongTextThrows()
        {
            Assert.ThrowsException<ArgumentException>(() => QrCodeEncoder.Encode(new string('x', 400)));
        }

        /// <summary>
        /// End to end: render codes as images and have an independent decoder (OpenCV) read them back.
        /// Runs python windowless; inconclusive when python + OpenCV aren't installed.
        /// </summary>
        [TestMethod]
        public void IndependentDecoderReadsOurCodes()
        {
            var samples = new[]
            {
                "https://s.team/q/1/1234567890123456789",
                "HELLO",
                "https://s.team/q/2/" + new string('7', 60),              // version 5, two blocks
                "aurelia:" + string.Join("", Enumerable.Range(0, 140).Select(i => (char)('a' + i % 26)))   // version 7+: version info
            };
            var dir = Path.Combine(Path.GetTempPath(), "HydraTorrentTests", "qr-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                for (int i = 0; i < samples.Length; i++)
                    WriteBmp(Path.Combine(dir, i + ".bmp"), QrCodeEncoder.Encode(samples[i]), 8);

                var script = "import cv2,sys,os\n" +
                             "d=sys.argv[1]\n" +
                             "q=cv2.QRCodeDetector()\n" +
                             "for i in range(int(sys.argv[2])):\n" +
                             "    t,_,_=q.detectAndDecode(cv2.imread(os.path.join(d,str(i)+'.bmp')))\n" +
                             "    print(t)\n";
                File.WriteAllText(Path.Combine(dir, "decode.py"), script);

                string output;
                try
                {
                    var psi = new ProcessStartInfo("python", $"-I \"{Path.Combine(dir, "decode.py")}\" \"{dir}\" {samples.Length}")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    using (var p = Process.Start(psi))
                    {
                        output = p.StandardOutput.ReadToEnd();
                        var err = p.StandardError.ReadToEnd();
                        p.WaitForExit(60000);
                        if (p.ExitCode != 0)
                            Assert.Inconclusive("python/OpenCV not available: " + err.Split('\n').LastOrDefault(l => l.Trim().Length > 0));
                    }
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    Assert.Inconclusive("python is not installed");
                    return;
                }

                var decoded = output.Replace("\r", "").TrimEnd('\n').Split('\n');
                CollectionAssert.AreEqual(samples, decoded);
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        /// <summary>24-bit BMP with a 4-module white border.</summary>
        private static void WriteBmp(string path, bool[,] modules, int scale)
        {
            int n = modules.GetLength(0), quiet = 4;
            int size = (n + quiet * 2) * scale;
            int rowBytes = (size * 3 + 3) & ~3;
            using (var w = new BinaryWriter(File.Create(path)))
            {
                w.Write((byte)'B'); w.Write((byte)'M');
                w.Write(54 + rowBytes * size); w.Write(0); w.Write(54);
                w.Write(40); w.Write(size); w.Write(size); w.Write((short)1); w.Write((short)24);
                w.Write(0); w.Write(rowBytes * size); w.Write(2835); w.Write(2835); w.Write(0); w.Write(0);
                for (int y = size - 1; y >= 0; y--)   // bottom-up rows
                {
                    for (int x = 0; x < size; x++)
                    {
                        int my = y / scale - quiet, mx = x / scale - quiet;
                        bool dark = my >= 0 && my < n && mx >= 0 && mx < n && modules[my, mx];
                        byte v = dark ? (byte)0 : (byte)255;
                        w.Write(v); w.Write(v); w.Write(v);
                    }
                    for (int p = size * 3; p < rowBytes; p++) w.Write((byte)0);
                }
            }
        }
    }
}
