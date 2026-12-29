using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using KerkenezConnect.Models;
using KerkenezConnect.Services.Display;
using KerkenezConnect.Services.Display.Broker;
using KerkenezConnect.Services.Display.Driver;
using KerkenezConnect.Services.Display.Native;
using KerkenezConnect.Services.Display.Session;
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

        [Fact]
        public void VirtualDisplayConfigurator_DpiScaleRelativeAndSelectionLogic()
        {
            // minScaleRel=-2 means recommended index 2 (150%); curScaleRel=+2 means index 4 (200%)
            Assert.Equal(200, VirtualDisplayConfigurator.ResolveDpiScalePercentFromRelative(-2, 2));
            Assert.Equal(150, VirtualDisplayConfigurator.ResolveDpiScalePercentFromRelative(-2, 0));
            Assert.Equal(100, VirtualDisplayConfigurator.ResolveDpiScalePercentFromRelative(-2, -2));

            // Explicit Android override wins
            Assert.Equal(175, VirtualDisplayConfigurator.SelectInitialDpiScale(savedWindowsScale: 200, androidRecommendedScale: 175, androidExplicit: true, currentWindowsScale: 150));
            // Saved Windows scale beats Android Auto 150%
            Assert.Equal(200, VirtualDisplayConfigurator.SelectInitialDpiScale(savedWindowsScale: 200, androidRecommendedScale: 150, androidExplicit: false, currentWindowsScale: 150));
            // Existing Windows scale > 100% is NOT clobbered when no saved scale yet
            Assert.Null(VirtualDisplayConfigurator.SelectInitialDpiScale(savedWindowsScale: null, androidRecommendedScale: 150, androidExplicit: false, currentWindowsScale: 175));
            // First-time Auto applies Android recommended
            Assert.Equal(150, VirtualDisplayConfigurator.SelectInitialDpiScale(savedWindowsScale: null, androidRecommendedScale: 150, androidExplicit: false, currentWindowsScale: 100));
        }

        [Fact]
        public void DisplayTrustStore_PersistsSavedDpiScalePerDeviceAndMode()
        {
            string tmpPath = Path.Combine(Path.GetTempPath(), $"kc_dpi_store_{Guid.NewGuid():N}.dat");
            try
            {
                var store = new DisplayTrustStore(tmpPath);
                store.AddOrUpdateDevice(new DisplayTrustedDevice
                {
                    DeviceId = "tab-dpi",
                    DeviceName = "Tab S8",
                    DeviceModel = "SM-X700",
                    CertFingerprintSha256 = "AABBCC"
                });

                Assert.Null(store.GetSavedDpiScale("tab-dpi", 2560, 1600));
                Assert.True(store.UpdateSavedDpiScale("tab-dpi", 2560, 1600, 200));
                Assert.False(store.UpdateSavedDpiScale("tab-dpi", 2560, 1600, 200)); // unchanged

                var reloaded = new DisplayTrustStore(tmpPath);
                Assert.Equal(200, reloaded.GetSavedDpiScale("tab-dpi", 2560, 1600));
                Assert.Equal(200, reloaded.GetSavedDpiScale("tab-dpi", 1920, 1080)); // fallback to last saved
            }
            finally
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }

        [Fact]
        public void VddInstallerService_DetectsOutdatedBrokerVersions()
        {
            Assert.True(VddInstallerService.IsBrokerVersionOutdated(null));
            Assert.True(VddInstallerService.IsBrokerVersionOutdated(new Version(1, 0, 0, 0)));
            Assert.True(VddInstallerService.IsBrokerVersionOutdated(new Version(1, 1, 2, 0)));
            Assert.True(VddInstallerService.IsBrokerVersionOutdated(new Version(1, 3, 0, 0)));
            Assert.True(VddInstallerService.IsBrokerVersionOutdated(new Version(1, 3, 1, 0)));
            Assert.False(VddInstallerService.IsBrokerVersionOutdated(new Version(1, 3, 2, 0)));
            Assert.False(VddInstallerService.IsBrokerVersionOutdated(new Version(1, 4, 0, 0)));
        }

        [Fact]
        public void DisplayBrokerService_ShouldDisableVddLogic()
        {
            Assert.True(DisplayBrokerService.ShouldDisableVdd(enabledByUs: true, hasLease: false, forceDisable: false, hasExternalConflict: false));
            Assert.True(DisplayBrokerService.ShouldDisableVdd(enabledByUs: false, hasLease: true, forceDisable: false, hasExternalConflict: false));
            // Explicit DisableDisplay disables even after reboot when broker memory flag is false
            Assert.True(DisplayBrokerService.ShouldDisableVdd(enabledByUs: false, hasLease: false, forceDisable: true, hasExternalConflict: false));
            // Respect external non-Kerkenez VDD
            Assert.False(DisplayBrokerService.ShouldDisableVdd(enabledByUs: false, hasLease: false, forceDisable: true, hasExternalConflict: true));
            Assert.False(DisplayBrokerService.ShouldDisableVdd(enabledByUs: false, hasLease: false, forceDisable: false, hasExternalConflict: false));
        }

        [Fact]
        public void DxgiScreenCapturer_RecognizesRecoverableUacAndDeviceResetErrors()
        {
            Assert.True(DxgiScreenCapturer.IsRecoverableAccessLostHr(DxgiD3D11Interop.DXGI_ERROR_ACCESS_LOST));
            Assert.True(DxgiScreenCapturer.IsRecoverableAccessLostHr(DxgiD3D11Interop.DXGI_ERROR_SESSION_DISCONNECTED));
            Assert.True(DxgiScreenCapturer.IsRecoverableAccessLostHr(DxgiD3D11Interop.E_ACCESSDENIED));
            Assert.True(DxgiScreenCapturer.IsRecoverableAccessLostHr(DxgiD3D11Interop.DXGI_ERROR_DEVICE_REMOVED));
            Assert.True(DxgiScreenCapturer.IsRecoverableAccessLostHr(DxgiD3D11Interop.DXGI_ERROR_DEVICE_RESET));
            Assert.False(DxgiScreenCapturer.IsRecoverableAccessLostHr(DxgiD3D11Interop.DXGI_ERROR_WAIT_TIMEOUT));
            Assert.False(DxgiScreenCapturer.IsRecoverableAccessLostHr(DxgiD3D11Interop.S_OK));
        }
    }
}
