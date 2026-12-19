using System;
using System.IO;
using System.Threading;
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
    }
}
