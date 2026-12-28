using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.UI;
using KerkenezConnect.UI.Dialogs;
using KerkenezConnect.UI.Tabs;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class RcloneUiTests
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
        public void RcloneView_OnboardingVsInstalledRendering_ShowsExactSizesAndLazyDiscoveryHint()
        {
            RunOnSta(() =>
            {
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                var dispatched = new List<DaemonIpcCommand>();

                // 1. Not installed -> onboarding overlay visible with exact v0.1.0 sizes
                daemon.RcloneDaemonManager.ImportSnapshot(new RcloneRuntimeSummaryDto
                {
                    Engine = new RcloneEngineStatusDto { IsInstalled = false }
                });

                using var view = new RcloneView(daemon, dispatched.Add);
                _ = view.Handle;
                Assert.True(view.IsOnboardingVisible);
                Assert.Contains("8.24 MB", view.OnboardingDescriptionText);
                Assert.Contains("20.83 MB", view.OnboardingDescriptionText);

                view.TriggerInstallEngine();
                Assert.Contains(dispatched, c => c.Command == "rclone_install_engine");

                // 2. Installed, no peers -> onboarding hidden, lazy discovery hint visible
                daemon.RcloneDaemonManager.ImportSnapshot(new RcloneRuntimeSummaryDto
                {
                    Engine = new RcloneEngineStatusDto { IsInstalled = true, InstalledVersion = "v0.1.0", UpstreamVersion = "v1.76.1" },
                    Peers = new List<RclonePeerDto>()
                });
                view.RefreshView();

                Assert.False(view.IsOnboardingVisible);
                Assert.Contains("Open the Rclone tab on the other PC", view.EmptyPeersHintText);

                // 3. Speed cap dispatches rclone_set_bwlimit
                view.TriggerBandwidthLimit(50);
                Assert.Contains(dispatched, c => c.Command == "rclone_set_bwlimit" && c.LimitMBs == 50);
            });
        }

        [Fact]
        public void RcloneView_AddShare_RejectsRestrictedOsPathsInlineAndDispatchesValidShareIpc()
        {
            RunOnSta(() =>
            {
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                var dispatched = new List<DaemonIpcCommand>();
                daemon.RcloneDaemonManager.ImportSnapshot(new RcloneRuntimeSummaryDto
                {
                    Engine = new RcloneEngineStatusDto { IsInstalled = true, InstalledVersion = "v0.1.0" }
                });

                using var view = new RcloneView(daemon, dispatched.Add);
                _ = view.Handle;

                // Blocked: C:\, C:\Windows, %UserProfile%
                Assert.False(view.TrySubmitAddShare(@"C:\", "Root", "ReadOnly"));
                Assert.NotEmpty(view.SharePathErrorText);
                Assert.Empty(dispatched);

                Assert.False(view.TrySubmitAddShare(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Win", "ReadOnly"));
                Assert.NotEmpty(view.SharePathErrorText);
                Assert.Empty(dispatched);

                Assert.False(view.TrySubmitAddShare(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Home", "ReadOnly"));
                Assert.NotEmpty(view.SharePathErrorText);
                Assert.Empty(dispatched);

                // Valid non-AppData folder succeeds and dispatches rclone_share_add
                string safePath = Path.Combine(AppContext.BaseDirectory, "ValidRcloneShare");
                Assert.True(view.TrySubmitAddShare(safePath, "Projects", "ReadOnly"));
                Assert.Empty(view.SharePathErrorText);
                var cmd = Assert.Single(dispatched);
                Assert.Equal("rclone_share_add", cmd.Command);
                Assert.Equal("Projects", cmd.Name);
                Assert.Equal("ReadOnly", cmd.Mode);
            });
        }

        [Fact]
        public void RcloneSyncPreviewDialog_PullEnablesExternalSafeTrash_PushDisablesWithWarning()
        {
            RunOnSta(() =>
            {
                var pullPreview = new RcloneSyncPreviewDto
                {
                    AddCount = 2,
                    UpdateCount = 1,
                    DeleteCount = 3,
                    SafeTrashSupported = true,
                    PlannedBackupDir = @"D:\.kc-backups\job1\20261228",
                    Items = new List<RcloneSyncPreviewItemDto>
                    {
                        new() { Path = "a.txt", Action = "add" },
                        new() { Path = "b.txt", Action = "update" },
                        new() { Path = "c.txt", Action = "delete" }
                    }
                };

                using (var pullDlg = new RcloneSyncPreviewDialog(pullPreview, "Pull", "Projects", @"D:\Projects"))
                {
                    _ = pullDlg.Handle;
                    Assert.True(pullDlg.IsSafeTrashEnabled);
                    Assert.True(pullDlg.IsSafeTrashChecked);
                    Assert.True(pullDlg.UseSafeTrash);
                    Assert.Contains("+ 2 Add", pullDlg.SummaryCountsText);
                    Assert.Contains("- 3 Delete", pullDlg.SummaryCountsText);
                    Assert.Equal(3, pullDlg.PreviewItemCount);
                    Assert.Contains(".kc-backups", pullDlg.SafeTrashWarningText);
                    Assert.DoesNotContain(@"\.kc-backup\", pullDlg.SafeTrashWarningText);
                }

                var pushPreview = new RcloneSyncPreviewDto
                {
                    AddCount = 1,
                    UpdateCount = 0,
                    DeleteCount = 1,
                    SafeTrashSupported = false,
                    SafeTrashWarning = "Safe Trash is unavailable for Push Mirror Sync."
                };

                using (var pushDlg = new RcloneSyncPreviewDialog(pushPreview, "Push", "Projects", @"D:\Projects"))
                {
                    _ = pushDlg.Handle;
                    Assert.False(pushDlg.IsSafeTrashEnabled);
                    Assert.False(pushDlg.IsSafeTrashChecked);
                    Assert.False(pushDlg.UseSafeTrash);
                    Assert.Contains("unavailable for Push Mirror Sync", pushDlg.SafeTrashWarningText);
                }
            });
        }

        [Fact]
        public void RcloneView_MirrorSync_CannotExecuteWithoutPreviewConfirmation()
        {
            RunOnSta(() =>
            {
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                var dispatched = new List<DaemonIpcCommand>();
                RcloneRpcRequest? capturedRpc = null;

                Func<RcloneRpcRequest, Task<RcloneRpcResponse?>> fakeRpc = req =>
                {
                    capturedRpc = req;
                    return Task.FromResult<RcloneRpcResponse?>(new RcloneRpcResponse
                    {
                        RequestId = req.RequestId,
                        Ok = true,
                        SyncPreview = new RcloneSyncPreviewDto
                        {
                            AddCount = 1,
                            DeleteCount = 1,
                            SafeTrashSupported = true
                        }
                    });
                };

                using var view = new RcloneView(daemon, dispatched.Add, fakeRpc);
                _ = view.Handle;
                Assert.False(view.CanExecuteSyncWithoutPreview);

                // Cancel preview -> zero IPC sync dispatched
                bool ranCancelled = view.StartMirrorSyncWithPreviewAsync(
                    "peer-1", "s1", "Projects", "/", @"D:\Dest", "Pull", _ => false).GetAwaiter().GetResult();
                Assert.False(ranCancelled);
                Assert.Equal("rclone_sync_preview", capturedRpc!.Method);
                Assert.Empty(dispatched);

                // Confirm preview -> dispatches rclone_transfer_sync with ConfirmedPreview = true
                bool ranConfirmed = view.StartMirrorSyncWithPreviewAsync(
                    "peer-1", "s1", "Projects", "/", @"D:\Dest", "Pull", _ => true).GetAwaiter().GetResult();
                Assert.True(ranConfirmed);
                var syncCmd = Assert.Single(dispatched);
                Assert.Equal("rclone_transfer_sync", syncCmd.Command);
                Assert.True(syncCmd.ConfirmedPreview);
                Assert.True(syncCmd.UseBackupDir);
            });
        }

        [Fact]
        public void MainForm_LazilyCreatesRcloneView_AndParsesCliTab()
        {
            Assert.Equal(SidebarTab.Rclone, UiSubprocessHost.ParseSidebarTab("rclone"));
            Assert.Equal(SidebarTab.Rclone, UiSubprocessHost.ParseSidebarTab("lan-share"));
            Assert.Equal(SidebarTab.Rclone, UiSubprocessHost.ParseSidebarTab("lanshare"));

            RunOnSta(() =>
            {
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                using var form = new MainForm(daemon) { SuppressFirstRunShortcutsPrompt = true };
                Assert.Null(form.RcloneViewIfLoaded);

                form.ShowTab(SidebarTab.Rclone);
                Assert.NotNull(form.RcloneViewIfLoaded);
                Assert.Equal(SidebarTab.Rclone, form.ActiveTab);
            });
        }

        [Fact]
        public void RcloneView_SectionNavigation_DefaultsToOverview_AndSwitchesCleanlyBetweenTabs()
        {
            RunOnSta(() =>
            {
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                daemon.RcloneDaemonManager.ImportSnapshot(new RcloneRuntimeSummaryDto
                {
                    Engine = new RcloneEngineStatusDto { IsInstalled = true, InstalledVersion = "v0.1.0" }
                });

                using var view = new RcloneView(daemon);
                _ = view.Handle;

                Assert.Equal("overview", view.ActiveSectionKey);
                Assert.Equal("Nearby & Paired PCs", view.OverviewPeersHeaderText);
                Assert.Equal("Browse & Sync", view.NavBrowseButtonText);

                view.SelectSection("browse");
                Assert.Equal("browse", view.ActiveSectionKey);

                view.SelectSection("advanced");
                Assert.Equal("advanced", view.ActiveSectionKey);

                view.SelectSection("overview");
                Assert.Equal("overview", view.ActiveSectionKey);
            });
        }

        [Fact]
        public void RcloneView_OverviewCards_ShowLiveBanner_PeerAndShareCards_AndOneStepQuickShare()
        {
            RunOnSta(() =>
            {
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                var dispatched = new List<DaemonIpcCommand>();

                // Idle state -> live banner hidden
                daemon.RcloneDaemonManager.ImportSnapshot(new RcloneRuntimeSummaryDto
                {
                    Engine = new RcloneEngineStatusDto { IsInstalled = true, InstalledVersion = "v0.1.0" },
                    Peers = new List<RclonePeerDto>
                    {
                        new() { DeviceId = "p1", DeviceName = "WORK-PC", IpAddress = "192.168.1.40", IsPaired = true, IsOnline = true }
                    },
                    Shares = new List<RcloneShareConfigDto>
                    {
                        new() { ShareId = "s1", Name = "Projects", LocalPath = @"D:\Projects", AccessMode = "ReadOnly", IsActive = false }
                    }
                });

                using var view = new RcloneView(daemon, dispatched.Add);
                _ = view.Handle;

                Assert.False(view.IsLiveActivityBannerVisible);
                Assert.Equal(1, view.OverviewPeerCardCount);
                Assert.Equal(1, view.OverviewShareCardCount);

                // Active share -> live banner visible
                daemon.RcloneDaemonManager.ImportSnapshot(new RcloneRuntimeSummaryDto
                {
                    Engine = new RcloneEngineStatusDto { IsInstalled = true, InstalledVersion = "v0.1.0" },
                    Shares = new List<RcloneShareConfigDto>
                    {
                        new() { ShareId = "s1", Name = "Projects", LocalPath = @"D:\Projects", AccessMode = "ReadOnly", IsActive = true, ActivePeerCount = 1 }
                    }
                });
                view.RefreshView();
                Assert.True(view.IsLiveActivityBannerVisible);

                // One-step Quick Share rejects restricted OS path
                Assert.False(view.TryQuickShareFolder(@"C:\", "Root"));
                Assert.NotEmpty(view.SharePathErrorText);
                Assert.Empty(dispatched);

                // One-step Quick Share dispatches rclone_share_add + rclone_share_start with matching ShareId
                string safePath = Path.Combine(AppContext.BaseDirectory, "QuickShareTestFolder");
                Assert.True(view.TryQuickShareFolder(safePath, "Media", "ReadOnly"));
                Assert.Equal(2, dispatched.Count);
                Assert.Equal("rclone_share_add", dispatched[0].Command);
                Assert.Equal("rclone_share_start", dispatched[1].Command);
                Assert.False(string.IsNullOrEmpty(dispatched[0].ShareId));
                Assert.Equal(dispatched[0].ShareId, dispatched[1].ShareId);
            });
        }

        [Fact]
        public void DevicesView_RefreshDevicesList_SkipsRebuildWhenUnchanged()
        {
            RunOnSta(() =>
            {
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                using var view = new DevicesView(daemon);
                _ = view.Handle;

                int initialRebuilds = view.RebuildCount;
                Assert.Equal(1, initialRebuilds);

                // Repeated refreshes & events with identical state must NOT rebuild cards (prevents scan flicker)
                view.RefreshDevicesList();
                view.RefreshDevicesList();
                EventBus.Publish(new DeviceDiscoveredEvent("dev-self-check", "SelfCheck", "phone", "127.0.0.1", 1716));
                EventBus.Publish(new DeviceConnectedEvent("", "", "", false));
                Assert.Equal(initialRebuilds, view.RebuildCount);

                // Changing visible device state triggers exactly one rebuild
                string testId = "test-phone-" + Guid.NewGuid().ToString("N");
                try
                {
                    daemon.PairingManager.RegisterOrUpdateDiscoveredDevice(
                        testId,
                        "Test Phone",
                        "phone",
                        "AABBCCDD",
                        "192.168.1.99",
                        1716);
                    Assert.Equal(initialRebuilds + 1, view.RebuildCount);

                    // Calling RefreshDevicesList again with same device state skips rebuild
                    view.RefreshDevicesList();
                    Assert.Equal(initialRebuilds + 1, view.RebuildCount);
                }
                finally
                {
                    daemon.PairingManager.RemoveDevice(testId);
                }
            });
        }
    }
}
