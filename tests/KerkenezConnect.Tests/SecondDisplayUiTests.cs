using System;
using System.Collections.Generic;
using System.Threading;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.UI;
using KerkenezConnect.UI.Dialogs;
using KerkenezConnect.UI.Tabs;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class SecondDisplayUiTests
    {
        private static void RunOnSta(Action action)
        {
            Exception? captured = null;
            var thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception ex) { captured = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (captured != null) throw new AggregateException("STA UI test failed.", captured);
        }

        [Fact]
        public void SecondDisplayView_OverlayReadinessGateWarningBannerAndActiveCard()
        {
            RunOnSta(() =>
            {
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);

                // 1. Driver not installed -> overlay visible
                daemon.DisplayDaemonManager.ImportSnapshot(
                    driverStatus: new DisplayDriverStatusDto { IsInstalled = false },
                    devices: new(),
                    session: new DisplaySessionStateDto { State = DisplaySessionPhase.Idle },
                    pendingPair: null);

                using var view = new SecondDisplayView(daemon);
                _ = view.Handle;
                Assert.True(view.IsInstallOverlayVisible);
                Assert.False(view.IsActiveSessionCardVisible);

                // 2. Driver installed, paired device offline -> overlay dismissed, Connect button disabled
                var offlineDev = new DisplayDeviceDto
                {
                    DeviceId = "tab-1",
                    DeviceName = "Test Tablet",
                    DeviceModel = "GenericPad",
                    IsPaired = true,
                    IsUsbReady = false,
                    IsLanReady = false
                };
                daemon.DisplayDaemonManager.ImportSnapshot(
                    driverStatus: new DisplayDriverStatusDto { IsInstalled = true, DriverVersion = "26.12.3", Architecture = "X64" },
                    devices: new List<DisplayDeviceDto> { offlineDev },
                    session: new DisplaySessionStateDto { State = DisplaySessionPhase.Idle },
                    pendingPair: null);
                view.RefreshView();

                Assert.False(view.IsInstallOverlayVisible);
                Assert.False(view.IsConnectButtonEnabled("tab-1"));

                // 3. Device becomes USB-ready -> Connect button enables immediately
                offlineDev.IsUsbReady = true;
                offlineDev.IsUsbConnected = true;
                offlineDev.IsCompanionAppInstalled = true;
                view.RefreshView();
                Assert.True(view.IsConnectButtonEnabled("tab-1"));

                // 4. Handshake failure -> warning banner renders actionable error without active card
                daemon.DisplayDaemonManager.ImportSnapshot(
                    driverStatus: new DisplayDriverStatusDto { IsInstalled = true, DriverVersion = "26.12.3" },
                    devices: new List<DisplayDeviceDto> { offlineDev },
                    session: new DisplaySessionStateDto
                    {
                        State = DisplaySessionPhase.Error,
                        ErrorCode = DisplayErrorCodes.AppNotReady,
                        WarningMessage = "Companion app is not open."
                    },
                    pendingPair: null);
                view.RefreshView();
                Assert.Contains("APP_NOT_READY", view.WarningBannerText);
                Assert.Contains("Companion app is not open", view.WarningBannerText);
                Assert.False(view.IsActiveSessionCardVisible);

                // 5. Active session -> active card visible
                daemon.DisplayDaemonManager.ImportSnapshot(
                    driverStatus: new DisplayDriverStatusDto { IsInstalled = true, DriverVersion = "26.12.3" },
                    devices: new List<DisplayDeviceDto> { offlineDev },
                    session: new DisplaySessionStateDto
                    {
                        State = DisplaySessionPhase.Active,
                        DeviceId = "tab-1",
                        DeviceName = "Test Tablet",
                        Transport = "usb",
                        Width = 2560,
                        Height = 1600,
                        RefreshHz = 120,
                        Codec = "hevc",
                        EncoderName = "NVIDIA HEVC",
                        Fps = 119.5,
                        BitrateKbps = 24000,
                        RttMs = 2.4
                    },
                    pendingPair: null);
                view.RefreshView();
                Assert.True(view.IsActiveSessionCardVisible);
                Assert.Empty(view.WarningBannerText);
            });
        }

        [Fact]
        public void MainForm_LazilyCreatesSecondDisplayViewAndParsesCliTab()
        {
            Assert.Equal(SidebarTab.SecondDisplay, UiSubprocessHost.ParseSidebarTab("second-display"));
            Assert.Equal(SidebarTab.SecondDisplay, UiSubprocessHost.ParseSidebarTab("seconddisplay"));
            Assert.Equal(SidebarTab.SecondDisplay, UiSubprocessHost.ParseSidebarTab("SecondDisplay"));

            RunOnSta(() =>
            {
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                using var form = new MainForm(daemon) { ShowInTaskbar = false, Opacity = 0 };
                form.Show();

                Assert.Null(form.SecondDisplayViewIfLoaded);
                form.ShowTab(SidebarTab.SecondDisplay);
                Assert.Equal(SidebarTab.SecondDisplay, form.ActiveTab);
                Assert.NotNull(form.SecondDisplayViewIfLoaded);

                form.Close();
            });
        }

        [Fact]
        public void QrCodeRenderer_ProducesNonEmptyBitmapForKdispUri()
        {
            using var bmp = DisplayPairDialog.QrCodeRenderer.RenderBitmap(
                "kdisp1://pair?id=pc1&name=MyPC&fp=AABBCCDD&ip=192.168.1.10&port=1760&pin=123456");
            Assert.True(bmp.Width > 100);
            Assert.Equal(bmp.Width, bmp.Height);
        }

        [Fact]
        public void SecondDisplayView_ShowsOutdatedBrokerWarningBannerAndMenuState()
        {
            RunOnSta(() =>
            {
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                daemon.DisplayDaemonManager.ImportSnapshot(
                    driverStatus: new DisplayDriverStatusDto
                    {
                        IsInstalled = true,
                        IsBrokerInstalled = true,
                        IsBrokerOutdated = true,
                        BrokerVersion = "1.0.0",
                        DriverVersion = "26.12.3",
                        Architecture = "X64"
                    },
                    devices: new(),
                    session: new DisplaySessionStateDto { State = DisplaySessionPhase.Idle },
                    pendingPair: null);

                using var view = new SecondDisplayView(daemon);
                _ = view.Handle;
                view.RefreshView();

                Assert.Contains("Update", view.DriverMenuButton.Text);
                Assert.Contains("Display Broker", view.WarningBannerText);
            });
        }

        [Fact]
        public void SecondDisplayView_ForAndroidButtonLeftOfDriverMenu_AndDialogUrl()
        {
            RunOnSta(() =>
            {
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                using var view = new SecondDisplayView(daemon) { Size = new System.Drawing.Size(1024, 700) };
                _ = view.Handle;
                view.PerformLayout();

                Assert.NotNull(view.ForAndroidButton);
                Assert.NotNull(view.DriverMenuButton);
                Assert.Same(view.ForAndroidButton.Parent, view.DriverMenuButton.Parent);

                var parent = view.ForAndroidButton.Parent!;
                int androidIdx = parent.Controls.GetChildIndex(view.ForAndroidButton);
                int driverIdx = parent.Controls.GetChildIndex(view.DriverMenuButton);
                Assert.True(androidIdx < driverIdx, $"Expected For Android ({androidIdx}) before Driver menu ({driverIdx}).");

                using var dlg = new AndroidSetupGuideDialog();
                Assert.Equal(
                    "https://github.com/KerkenezDev/KerkenezConnect-Display-Android/releases/latest",
                    dlg.ReleaseUrl);
            });
        }
    }
}
