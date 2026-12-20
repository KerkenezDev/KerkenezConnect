using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using KerkenezConnect.Models;
using KerkenezConnect.Services.Display.Driver;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class DisplayDriverTests
    {
        [Fact]
        public void VddSettingsXmlBuilder_ProducesExactModeHygieneAndZeroLogging()
        {
            string xml = VddSettingsXmlBuilder.Build(2560, 1600, 120, new[] { 48, 60, 96, 120, 60 });
            var doc = XDocument.Parse(xml);
            var root = doc.Root!;

            // monitors/count == 1
            Assert.Equal("1", root.Element("monitors")?.Element("count")?.Value);

            // Empty <global /> so MttVDD never emits bogus 165/240 Hz modes (KT-58)
            var global = root.Element("global");
            Assert.NotNull(global);
            Assert.Empty(global!.Elements());

            // Exact negotiated mode strictly at index 0, plus deduplicated device fallbacks only
            var resolutions = root.Element("resolutions")!.Elements("resolution").ToList();
            Assert.Equal(4, resolutions.Count);
            Assert.Equal("2560", resolutions[0].Element("width")!.Value);
            Assert.Equal("1600", resolutions[0].Element("height")!.Value);
            Assert.Equal("120", resolutions[0].Element("refresh_rate")!.Value);

            var rates = resolutions.Select(r => int.Parse(r.Element("refresh_rate")!.Value)).ToList();
            Assert.Equal(new[] { 120, 96, 60, 48 }, rates);
            Assert.DoesNotContain(144, rates);
            Assert.DoesNotContain(165, rates);
            Assert.DoesNotContain(240, rates);

            // Logging strictly disabled (KT-62)
            var logging = root.Element("logging")!;
            Assert.Equal("false", logging.Element("logging")!.Value);
            Assert.Equal("false", logging.Element("debuglogging")!.Value);
            Assert.Equal("false", logging.Element("SendLogsThroughPipe")!.Value);

            // Hardware cursor defaults to false (DWM-composited to prevent multi-monitor cursor-plane flicker)
            Assert.Equal("false", root.Element("cursor")!.Element("HardwareCursor")!.Value);
            Assert.Equal("true", root.Element("iddcx")!.Element("D3D12SwapChain")!.Value);

            // Explicit hardwareCursor=true still honored when requested
            string hwXml = VddSettingsXmlBuilder.Build(2560, 1600, 120, new[] { 60 }, enableHdr: false, hardwareCursor: true);
            var hwDoc = XDocument.Parse(hwXml);
            Assert.Equal("true", hwDoc.Root!.Element("cursor")!.Element("HardwareCursor")!.Value);
        }

        [Fact]
        public void VddSettingsXmlBuilder_ValidatesBrokerEnableRangesStrictly()
        {
            Assert.True(VddSettingsXmlBuilder.ValidateEnableRequest(new DisplayBrokerRequest
            {
                Command = "EnableDisplay",
                Width = 2560,
                Height = 1600,
                RefreshHz = 120
            }, out _));

            Assert.False(VddSettingsXmlBuilder.ValidateEnableRequest(new DisplayBrokerRequest
            {
                Command = "EnableDisplay",
                Width = 100,
                Height = 1600,
                RefreshHz = 120
            }, out string? wErr));
            Assert.NotNull(wErr);

            Assert.False(VddSettingsXmlBuilder.ValidateEnableRequest(new DisplayBrokerRequest
            {
                Command = "EnableDisplay",
                Width = 2560,
                Height = 1600,
                RefreshHz = 500
            }, out string? rErr));
            Assert.NotNull(rErr);

            Assert.Throws<ArgumentOutOfRangeException>(() => VddSettingsXmlBuilder.Build(9999, 1080, 60));
        }

        [Fact]
        public void VddInstallerService_MetadataRoundtripPreservesExternalCoexistenceState()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), $"kc_vdd_meta_{Guid.NewGuid():N}");
            try
            {
                var meta = new DisplayInstallMetadata
                {
                    DriverVersion = VddInstallerService.PinnedDriverVersion,
                    Architecture = "X64",
                    InstallPath = tmpDir,
                    HasExternalVdd = true,
                    OriginalVddPath = @"C:\CustomVdd",
                    OriginalSettingsXmlBackupPath = Path.Combine(tmpDir, "backup.xml"),
                    OemInfName = "oem42.inf",
                    InstallingUserSid = "S-1-5-21-1234",
                    InstalledAtUnixMs = 1700000000000L
                };

                VddInstallerService.SaveMetadata(tmpDir, meta);
                var loaded = VddInstallerService.LoadMetadata(tmpDir);

                Assert.NotNull(loaded);
                Assert.True(loaded!.HasExternalVdd);
                Assert.Equal(@"C:\CustomVdd", loaded.OriginalVddPath);
                Assert.Equal("oem42.inf", loaded.OemInfName);
                Assert.Equal(VddInstallerService.PinnedDriverVersion, loaded.DriverVersion);
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void VirtualDisplayConfigurator_DpiIndexLookupMatchesNearestStandardScale()
        {
            Assert.Equal(0, VirtualDisplayConfigurator.FindNearestDpiIndex(100));
            Assert.Equal(1, VirtualDisplayConfigurator.FindNearestDpiIndex(125));
            Assert.Equal(2, VirtualDisplayConfigurator.FindNearestDpiIndex(150));
            Assert.Equal(2, VirtualDisplayConfigurator.FindNearestDpiIndex(148));
            Assert.Equal(4, VirtualDisplayConfigurator.FindNearestDpiIndex(200));
        }
    }
}
