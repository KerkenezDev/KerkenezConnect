using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Cryptography;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.Services.NearbyShare;
using KerkenezConnect.Services.NearbyShare.LocalSend;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class NativeTrayFlyoutTests
    {
        [Theory]
        [InlineData("Dark", true, true)]
        [InlineData("Dark", false, true)]
        [InlineData("Light", true, false)]
        [InlineData("Light", false, false)]
        [InlineData("System", true, false)]
        [InlineData("System", false, true)]
        [InlineData("", true, false)]
        [InlineData(null, false, true)]
        public void ResolveIsDarkTheme_RespectsSettingAndSystemFlag(string? setting, bool systemLight, bool expectedDark)
        {
            Assert.Equal(expectedDark, NativeTrayFlyout.ResolveIsDarkTheme(setting, systemLight));
        }

        [Fact]
        public void ComputeRelativeLuminance_MatchesRec709()
        {
            Assert.Equal(0.0, NativeTrayFlyout.ComputeRelativeLuminance(0, 0, 0), precision: 4);
            Assert.Equal(1.0, NativeTrayFlyout.ComputeRelativeLuminance(255, 255, 255), precision: 4);
            Assert.Equal(0.2126, NativeTrayFlyout.ComputeRelativeLuminance(255, 0, 0), precision: 4);
            Assert.Equal(0.7152, NativeTrayFlyout.ComputeRelativeLuminance(0, 255, 0), precision: 4);
            Assert.Equal(0.0722, NativeTrayFlyout.ComputeRelativeLuminance(0, 0, 255), precision: 4);
        }

        [Fact]
        public void ComputeRegionLuminance_SamplesSubRectAccurately()
        {
            int w = 20;
            int h = 20;
            int[] pixels = new int[w * h];
            // Fill left half black, right half white
            for (int y = 0; y < h; y++)
            {
                for (int x = 10; x < w; x++)
                {
                    pixels[y * w + x] = unchecked((int)0xFFFFFFFF);
                }
            }

            Assert.Equal(0.0, NativeTrayFlyout.ComputeRegionLuminance(pixels, w, 0, 0, 10, 20), precision: 3);
            Assert.Equal(1.0, NativeTrayFlyout.ComputeRegionLuminance(pixels, w, 10, 0, 10, 20), precision: 3);
            double mid = NativeTrayFlyout.ComputeRegionLuminance(pixels, w, 0, 0, 20, 20);
            Assert.InRange(mid, 0.35, 0.65);
        }

        [Fact]
        public void ComputeAdaptiveTintAlpha_BoostsOpacityOnOppositeBackgrounds()
        {
            byte darkOnBlack = NativeTrayFlyout.ComputeAdaptiveTintAlpha(isDarkTheme: true, backgroundLuminance: 0.05);
            byte darkOnWhite = NativeTrayFlyout.ComputeAdaptiveTintAlpha(isDarkTheme: true, backgroundLuminance: 0.95);
            Assert.Equal(128, darkOnBlack);
            Assert.Equal(224, darkOnWhite);
            Assert.True(darkOnWhite > darkOnBlack);

            byte lightOnWhite = NativeTrayFlyout.ComputeAdaptiveTintAlpha(isDarkTheme: false, backgroundLuminance: 0.95);
            byte lightOnBlack = NativeTrayFlyout.ComputeAdaptiveTintAlpha(isDarkTheme: false, backgroundLuminance: 0.05);
            Assert.Equal(176, lightOnWhite);
            Assert.Equal(238, lightOnBlack);
            Assert.True(lightOnBlack > lightOnWhite);
        }

        [Fact]
        public void NextVisibilityMode_CyclesOff_10Min_AlwaysOn_Off()
        {
            Assert.Equal(NearbyVisibilityMode.Everyone10Min, NativeTrayFlyout.NextVisibilityMode(false, NearbyVisibilityMode.Off));
            Assert.Equal(NearbyVisibilityMode.Everyone10Min, NativeTrayFlyout.NextVisibilityMode(false, NearbyVisibilityMode.AlwaysEveryone));
            Assert.Equal(NearbyVisibilityMode.Everyone10Min, NativeTrayFlyout.NextVisibilityMode(true, NearbyVisibilityMode.Off));
            Assert.Equal(NearbyVisibilityMode.AlwaysEveryone, NativeTrayFlyout.NextVisibilityMode(true, NearbyVisibilityMode.Everyone10Min));
            Assert.Equal(NearbyVisibilityMode.Off, NativeTrayFlyout.NextVisibilityMode(true, NearbyVisibilityMode.AlwaysEveryone));
        }

        [Theory]
        [InlineData(false, DisplaySessionPhase.Idle, false, NativeTrayFlyout.DisplayFooterButtonState.GrayedOut)]
        [InlineData(false, DisplaySessionPhase.Idle, true, NativeTrayFlyout.DisplayFooterButtonState.GrayedOut)]
        [InlineData(true, DisplaySessionPhase.Idle, false, NativeTrayFlyout.DisplayFooterButtonState.GrayedOut)]
        [InlineData(true, DisplaySessionPhase.Idle, true, NativeTrayFlyout.DisplayFooterButtonState.Ready)]
        [InlineData(true, DisplaySessionPhase.Handshaking, false, NativeTrayFlyout.DisplayFooterButtonState.Active)]
        [InlineData(true, DisplaySessionPhase.StartingDriver, true, NativeTrayFlyout.DisplayFooterButtonState.Active)]
        [InlineData(true, DisplaySessionPhase.Active, true, NativeTrayFlyout.DisplayFooterButtonState.Active)]
        public void ResolveDisplayFooterState_MatchesDriverReadinessAndSessionPhase(
            bool driverInstalled,
            DisplaySessionPhase phase,
            bool hasReadyPairedDevice,
            NativeTrayFlyout.DisplayFooterButtonState expected)
        {
            Assert.Equal(expected, NativeTrayFlyout.ResolveDisplayFooterState(driverInstalled, phase, hasReadyPairedDevice));
        }

        [Fact]
        public void SelectPreferredReadyDevice_PrioritizesPairedUsbOverAlphabeticallyEarlierLan()
        {
            var devices = new[]
            {
                new DisplayDeviceDto { DeviceId = "lan-1", DeviceName = "Alpha Tablet", IsPaired = true, IsLanReady = true, IsUsbReady = false },
                new DisplayDeviceDto { DeviceId = "unpaired-usb", DeviceName = "Aaa Unpaired", IsPaired = false, IsLanReady = false, IsUsbReady = true },
                new DisplayDeviceDto { DeviceId = "usb-1", DeviceName = "Zeta Tablet", IsPaired = true, IsLanReady = true, IsUsbReady = true }
            };

            var chosen = Services.Display.DisplayDaemonManager.SelectPreferredReadyDevice(devices);
            Assert.NotNull(chosen);
            Assert.Equal("usb-1", chosen!.DeviceId);

            // Falls back to paired LAN when no paired USB is ready
            var lanOnly = new[]
            {
                new DisplayDeviceDto { DeviceId = "unpaired-usb", DeviceName = "Aaa Unpaired", IsPaired = false, IsUsbReady = true },
                new DisplayDeviceDto { DeviceId = "lan-1", DeviceName = "Alpha Tablet", IsPaired = true, IsLanReady = true }
            };
            Assert.Equal("lan-1", Services.Display.DisplayDaemonManager.SelectPreferredReadyDevice(lanOnly)?.DeviceId);
        }

        [Fact]
        public void CalculateFlyoutBounds_AnchorsDirectlyToCursorAndPreservesPinnedBottom()
        {
            // Bottom-right taskbar: opens directly above cursor, clamped horizontally inside workArea
            var wa = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
            var rBottom = NativeTrayFlyout.CalculateFlyoutBounds(1900, 1055, 360, 400, wa, 10);
            Assert.Equal(1920 - 360 - 10, rBottom.Left);
            Assert.Equal(1040 - 400 - 10, rBottom.Top);
            Assert.Equal(1910, rBottom.Right);
            Assert.Equal(1030, rBottom.Bottom);

            // Overflow tray popup (cursor high above taskbar): opens directly ABOVE the cursor, NOT stuck at bottom!
            var rOverflow = NativeTrayFlyout.CalculateFlyoutBounds(1500, 900, 304, 380, wa, 8);
            Assert.Equal(1500 - 152, rOverflow.Left);
            Assert.Equal(900 - 8 - 380, rOverflow.Top);
            Assert.Equal(900 - 8, rOverflow.Bottom);

            // Expanding keeps pinnedBottomY anchored right above cursor
            var rExpanded = NativeTrayFlyout.CalculateFlyoutBounds(1500, 900, 304, 440, wa, 8, pinnedBottomY: rOverflow.Bottom);
            Assert.Equal(rOverflow.Bottom, rExpanded.Bottom);
            Assert.Equal(rOverflow.Bottom - 440, rExpanded.Top);

            // Top taskbar: opens directly below cursor
            var waTop = new NativeMethods.RECT { Left = 0, Top = 40, Right = 1920, Bottom = 1080 };
            var rTop = NativeTrayFlyout.CalculateFlyoutBounds(500, 20, 360, 400, waTop, 10);
            Assert.Equal(500 - 180, rTop.Left);
            Assert.Equal(50, rTop.Top);

            // Negative-coordinate secondary monitor (left of primary)
            var waNeg = new NativeMethods.RECT { Left = -1920, Top = 0, Right = 0, Bottom = 1040 };
            var rNeg = NativeTrayFlyout.CalculateFlyoutBounds(-1910, 1050, 360, 400, waNeg, 10);
            Assert.Equal(-1920 + 10, rNeg.Left);
            Assert.Equal(1040 - 400 - 10, rNeg.Top);
        }

        [Fact]
        public void ComputeDeviceViewportHeight_EnforcesMinHeightAndCapsForScrolling()
        {
            Assert.Equal(196, NativeTrayFlyout.ComputeDeviceViewportHeight(102, 196, 264));
            Assert.Equal(230, NativeTrayFlyout.ComputeDeviceViewportHeight(230, 196, 264));
            Assert.Equal(264, NativeTrayFlyout.ComputeDeviceViewportHeight(420, 196, 264));
        }

        [Fact]
        public void ShouldDismissOnOutsideMouseDown_DismissesOutsideClicksOnly()
        {
            var card = new NativeMethods.RECT { Left = 100, Top = 200, Right = 400, Bottom = 600 };

            // Outside clicks dismiss
            Assert.True(NativeTrayFlyout.ShouldDismissOnOutsideMouseDown(NativeMethods.WM_LBUTTONDOWN, 50, 300, card));
            Assert.True(NativeTrayFlyout.ShouldDismissOnOutsideMouseDown(NativeMethods.WM_RBUTTONDOWN, 450, 300, card));
            Assert.True(NativeTrayFlyout.ShouldDismissOnOutsideMouseDown(NativeMethods.WM_MBUTTONDOWN, 250, 650, card));
            Assert.True(NativeTrayFlyout.ShouldDismissOnOutsideMouseDown(NativeMethods.WM_NCLBUTTONDOWN, 250, 100, card));
            Assert.True(NativeTrayFlyout.ShouldDismissOnOutsideMouseDown(NativeMethods.WM_NCRBUTTONDOWN, 400, 300, card));

            // Inside clicks do NOT dismiss
            Assert.False(NativeTrayFlyout.ShouldDismissOnOutsideMouseDown(NativeMethods.WM_LBUTTONDOWN, 250, 400, card));
            Assert.False(NativeTrayFlyout.ShouldDismissOnOutsideMouseDown(NativeMethods.WM_RBUTTONDOWN, 100, 200, card));

            // Non-click mouse movement outside does NOT dismiss
            Assert.False(NativeTrayFlyout.ShouldDismissOnOutsideMouseDown(NativeMethods.WM_MOUSEMOVE, 10, 10, card));
        }

        [Fact]
        public void ShouldSuppressReopen_DebouncesImmediateTrayReopen()
        {
            Assert.False(NativeTrayFlyout.ShouldSuppressReopen(0, 1000));
            Assert.True(NativeTrayFlyout.ShouldSuppressReopen(1000, 1100));
            Assert.True(NativeTrayFlyout.ShouldSuppressReopen(1000, 1249));
            Assert.False(NativeTrayFlyout.ShouldSuppressReopen(1000, 1250));
            Assert.False(NativeTrayFlyout.ShouldSuppressReopen(1000, 2000));
        }

        [Fact]
        public void LoadAppIconHandle_ReturnsValidHandle()
        {
            IntPtr hIcon = NativeMethods.LoadAppIconHandle(24);
            try
            {
                Assert.NotEqual(IntPtr.Zero, hIcon);
            }
            finally
            {
                if (hIcon != IntPtr.Zero)
                {
                    NativeMethods.DestroyIcon(hIcon);
                }
            }
        }

        [Fact]
        public void TryLoadResampledAppIconPremulBgra_ProducesHighResPremultipliedIcon()
        {
            Assert.True(NativeMethods.TryLoadResampledAppIconPremulBgra(36, out var pixels));
            Assert.Equal(36 * 36, pixels.Length);

            bool hasTransparent = false;
            bool hasOpaque = false;
            foreach (int c in pixels)
            {
                byte a = (byte)((c >> 24) & 0xFF);
                byte r = (byte)((c >> 16) & 0xFF);
                byte g = (byte)((c >> 8) & 0xFF);
                byte b = (byte)(c & 0xFF);

                Assert.True(r <= a && g <= a && b <= a, $"Premultiplied invariant violated: a={a}, r={r}, g={g}, b={b}");
                if (a == 0) hasTransparent = true;
                if (a == 255) hasOpaque = true;
            }

            Assert.True(hasTransparent);
            Assert.True(hasOpaque);
        }

        [Fact]
        public async Task LocalSendProvider_SupportsVisibilityTimer_AndTransitionsAllThreeModes()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "kc_ls_timer_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var cfg = new ConfigService();
                cfg.Settings.LocalSendPort = 0; // ephemeral
                var cert = new CertificateService(tempDir);
                cert.InitializeOrLoad("ls-timer-test");
                using var provider = new LocalSendProvider(cfg, cert, IPAddress.Loopback, enableMulticast: false);
                using var manager = new NearbyShareManager(cfg, isUiSubprocess: false, temporaryVisibilityDuration: TimeSpan.FromMilliseconds(200));
                manager.RegisterProvider(provider);

                Assert.True(provider.SupportsVisibilityTimer);

                await manager.SetProviderModeAsync("localsend", NearbyVisibilityMode.Everyone10Min);
                Assert.True(provider.IsRunning);
                Assert.Equal(NearbyVisibilityMode.Everyone10Min, provider.VisibilityMode);
                Assert.NotNull(provider.VisibilityExpiresAtUtc);

                // Upgrade to AlwaysEveryone clears expiry
                await manager.SetProviderModeAsync("localsend", NearbyVisibilityMode.AlwaysEveryone);
                Assert.True(provider.IsRunning);
                Assert.Equal(NearbyVisibilityMode.AlwaysEveryone, provider.VisibilityMode);
                Assert.Null(provider.VisibilityExpiresAtUtc);

                // Cycle back to Off stops provider
                await manager.SetProviderModeAsync("localsend", NearbyVisibilityMode.Off);
                Assert.False(provider.IsRunning);
                Assert.Equal(NearbyVisibilityMode.Off, provider.VisibilityMode);
                Assert.Null(provider.VisibilityExpiresAtUtc);

                // Everyone10Min auto-stops after TemporaryVisibilityDuration
                await manager.SetProviderModeAsync("localsend", NearbyVisibilityMode.Everyone10Min);
                Assert.True(provider.IsRunning);
                await Task.Delay(600);
                Assert.False(provider.IsRunning);
                Assert.Equal(NearbyVisibilityMode.Off, provider.VisibilityMode);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
