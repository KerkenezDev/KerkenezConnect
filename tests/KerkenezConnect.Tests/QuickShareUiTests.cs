using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.UI;
using KerkenezConnect.UI.Tabs;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class QuickShareUiTests
    {
        private static void RunOnSta(Action action)
        {
            Exception? captured = null;
            var thread = new Thread(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    captured = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (captured != null)
            {
                throw new AggregateException("STA UI test failed.", captured);
            }
        }

        [Fact]
        public void QuickShareView_StagedDrawer_LifecycleAndProtocolSwitchPersistence()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "kc_qs_ui_" + Guid.NewGuid().ToString("N"));
            string file1 = Path.Combine(tempDir, "photo.jpg");
            string file2 = Path.Combine(tempDir, "notes.txt");
            string folder = Path.Combine(tempDir, "TripFolder");
            Directory.CreateDirectory(folder);
            File.WriteAllText(file1, "img-data");
            File.WriteAllText(file2, "note-data");

            try
            {
                RunOnSta(() =>
                {
                    using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                    daemon.NearbyShareManager.ImportSnapshot(
                        providers: new()
                        {
                            new NearbyProviderStatusDto { ProtocolId = "quickshare", DisplayName = "Quick Share", SupportsVisibilityTimer = true },
                            new NearbyProviderStatusDto { ProtocolId = "localsend", DisplayName = "LocalSend", IsRunning = true, VisibilityMode = NearbyVisibilityMode.AlwaysEveryone }
                        },
                        peers: new(),
                        transfers: new());

                    using var view = new QuickShareView(daemon);
                    _ = view.Handle; // ensure WinForms handle exists so Visible reflects true state

                    // Hidden by default when nothing is staged
                    Assert.False(view.IsStagedDrawerVisible);
                    Assert.Empty(view.StagedPaths);

                    // Staging files + folders opens drawer and deduplicates repeated entries
                    view.StagePaths(new[] { file1, folder, file1.ToUpperInvariant() });
                    Assert.True(view.IsStagedDrawerVisible);
                    Assert.Equal(2, view.StagedPaths.Count);

                    // Staged items persist across protocol filter switches
                    view.SelectProtocolFilter("localsend");
                    Assert.Equal("localsend", view.SelectedProtocolKey);
                    Assert.True(view.IsStagedDrawerVisible);
                    Assert.Equal(2, view.StagedPaths.Count);

                    view.SelectProtocolFilter("all");
                    Assert.Equal(2, view.StagedPaths.Count);

                    // Adding another file keeps drawer open and appends
                    view.StagePaths(new[] { file2 });
                    Assert.Equal(3, view.StagedPaths.Count);

                    // Removing single item keeps drawer open while items remain
                    view.RemoveStagedPath(file1);
                    Assert.True(view.IsStagedDrawerVisible);
                    Assert.Equal(2, view.StagedPaths.Count);

                    // Removing remaining items collapses drawer automatically
                    view.RemoveStagedPath(folder);
                    Assert.True(view.IsStagedDrawerVisible);
                    view.RemoveStagedPath(file2);
                    Assert.False(view.IsStagedDrawerVisible);
                    Assert.Empty(view.StagedPaths);

                    // ClearStagedPaths collapses drawer cleanly
                    view.StagePaths(new[] { file1, file2 });
                    Assert.True(view.IsStagedDrawerVisible);
                    view.ClearStagedPaths();
                    Assert.False(view.IsStagedDrawerVisible);
                    Assert.Empty(view.StagedPaths);
                });
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void MainForm_OpenNearbySend_SwitchesToQuickShareAndStagesPaths()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "kc_mf_qs_" + Guid.NewGuid().ToString("N"));
            string file = Path.Combine(tempDir, "doc.pdf");
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(file, "pdf-bytes");

            try
            {
                RunOnSta(() =>
                {
                    using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                    using var mainForm = new MainForm(daemon)
                    {
                        ShowInTaskbar = false,
                        Opacity = 0
                    };
                    mainForm.Show();

                    mainForm.OpenNearbySend(new[] { file });

                    Assert.Equal(SidebarTab.QuickShare, mainForm.ActiveTab);
                    Assert.NotNull(mainForm.QuickShareViewIfLoaded);
                    Assert.True(mainForm.QuickShareViewIfLoaded!.IsStagedDrawerVisible);
                    Assert.Single(mainForm.QuickShareViewIfLoaded.StagedPaths);
                    mainForm.Close();
                });
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void QuickShareView_CardsDoNotCollapse_MnemonicDisabled_AndTogglesUpdateInPlace()
        {
            RunOnSta(() =>
            {
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                long expires1 = DateTimeOffset.UtcNow.AddMinutes(9).AddSeconds(43).ToUnixTimeMilliseconds();
                long expires2 = DateTimeOffset.UtcNow.AddMinutes(9).AddSeconds(42).ToUnixTimeMilliseconds();

                var providers = new List<NearbyProviderStatusDto>
                {
                    new()
                    {
                        ProtocolId = "quickshare",
                        DisplayName = "Quick Share",
                        SupportsVisibilityTimer = true,
                        IsRunning = true,
                        VisibilityMode = NearbyVisibilityMode.Everyone10Min,
                        ExpiresAtUnixMs = expires1
                    },
                    new()
                    {
                        ProtocolId = "localsend",
                        DisplayName = "LocalSend",
                        IsRunning = false,
                        VisibilityMode = NearbyVisibilityMode.Off
                    }
                };

                var peer = new NearbyPeerDto
                {
                    PeerId = "EWRC",
                    ProtocolId = "quickshare",
                    DisplayName = "Android (EWRC) & Test",
                    DeviceType = "phone",
                    IpAddress = "192.168.3.237",
                    Port = 53318,
                    Model = "Galaxy S24 Ultra",
                    LastSeenUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };

                var tx = new NearbyTransferDto
                {
                    TransferId = "tx-1",
                    ProtocolId = "quickshare",
                    Direction = NearbyTransferDirection.Send,
                    PeerName = "Android (EWRC)",
                    Status = NearbyTransferStatus.Transferring,
                    FileNames = new List<string> { "Screenshot 2026-11-25 134656.png" },
                    TotalBytes = 1024,
                    TransferredBytes = 256
                };

                daemon.NearbyShareManager.ImportSnapshot(providers, new List<NearbyPeerDto> { peer }, new List<NearbyTransferDto> { tx });

                using var host = new Form
                {
                    ClientSize = new Size(920, 680),
                    ShowInTaskbar = false,
                    Opacity = 0
                };
                using var view = new QuickShareView(daemon);
                host.Controls.Add(view);
                host.Show();
                host.PerformLayout();
                view.PerformLayout();

                // 1. Transfers header must disable mnemonic so '&' renders literally
                var allLabels = Descendants<Label>(view).ToList();
                var transfersHeader = allLabels.FirstOrDefault(l => l.Text.StartsWith("Active & Recent Transfers", StringComparison.Ordinal));
                Assert.NotNull(transfersHeader);
                Assert.False(transfersHeader!.UseMnemonic);

                // 2. Peer card must keep full width (never collapse) and use TableLayoutPanel
                var peerNameLbl = allLabels.FirstOrDefault(l => l.Text == peer.DisplayName);
                Assert.NotNull(peerNameLbl);
                Assert.False(peerNameLbl!.UseMnemonic);

                Control? peerCard = peerNameLbl.Parent;
                while (peerCard != null && peerCard.Height != 72)
                {
                    peerCard = peerCard.Parent;
                }
                Assert.NotNull(peerCard);
                Assert.True(peerCard!.Width >= 460, $"Expected peer card width >= 460, got {peerCard.Width}");
                Assert.False(peerCard.AutoSize);

                // 3. Toggle pill buttons stay the exact same instances across refreshes / countdown ticks
                var allButtons = Descendants<Button>(view).ToList();
                var qsToggleBefore = allButtons.First(b => b.Text.StartsWith("Quick Share:", StringComparison.Ordinal));
                var lsToggleBefore = allButtons.First(b => b.Text.StartsWith("LocalSend:", StringComparison.Ordinal));
                Assert.True(qsToggleBefore.MinimumSize.Width >= 168);

                var txProgressBefore = Descendants<ProgressBar>(view).Single();
                Assert.Equal(25, txProgressBefore.Value);

                // Simulate countdown tick + transfer progress update
                providers[0].ExpiresAtUnixMs = expires2;
                tx.TransferredBytes = 768;
                daemon.NearbyShareManager.ImportSnapshot(providers, new List<NearbyPeerDto> { peer }, new List<NearbyTransferDto> { tx });
                view.RefreshView();

                var allButtonsAfter = Descendants<Button>(view).ToList();
                var qsToggleAfter = allButtonsAfter.First(b => b.Text.StartsWith("Quick Share:", StringComparison.Ordinal));
                var lsToggleAfter = allButtonsAfter.First(b => b.Text.StartsWith("LocalSend:", StringComparison.Ordinal));
                Assert.Same(qsToggleBefore, qsToggleAfter);
                Assert.Same(lsToggleBefore, lsToggleAfter);
                Assert.False(qsToggleAfter.IsDisposed);

                // Peer card and ProgressBar updated in place (same object instances)
                var peerNameLblAfter = Descendants<Label>(view).First(l => l.Text == peer.DisplayName);
                Control? peerCardAfter = peerNameLblAfter.Parent;
                while (peerCardAfter != null && peerCardAfter.Height != 72)
                {
                    peerCardAfter = peerCardAfter.Parent;
                }
                Assert.Same(peerCard, peerCardAfter);

                var txProgressAfter = Descendants<ProgressBar>(view).Single();
                Assert.Same(txProgressBefore, txProgressAfter);
                Assert.Equal(75, txProgressAfter.Value);

                host.Close();
            });
        }

        private static IEnumerable<T> Descendants<T>(Control root) where T : Control
        {
            foreach (Control child in root.Controls)
            {
                if (child is T match) yield return match;
                foreach (var nested in Descendants<T>(child))
                {
                    yield return nested;
                }
            }
        }
    }
}
