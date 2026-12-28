using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.Services.Rclone;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class RcloneTrayFlyoutTests
    {
        [Fact]
        public void TrayFlyout_DormantWhenUninstalledOrIdle_ShowsNothing()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            Assert.False(NativeTrayFlyout.ShouldShowRcloneCard(null));
            Assert.Null(NativeTrayFlyout.BuildRcloneCardModel(null, now));

            var uninstalled = new RcloneRuntimeSummaryDto
            {
                Engine = new RcloneEngineStatusDto { IsInstalled = false },
                Shares = new List<RcloneShareConfigDto> { new() { ShareId = "s1", Name = "Docs", IsActive = true } }
            };
            Assert.False(NativeTrayFlyout.ShouldShowRcloneCard(uninstalled));
            Assert.Null(NativeTrayFlyout.BuildRcloneCardModel(uninstalled, now));

            var installedIdle = new RcloneRuntimeSummaryDto
            {
                Engine = new RcloneEngineStatusDto { IsInstalled = true, InstalledVersion = "v0.1.0" },
                Shares = new List<RcloneShareConfigDto> { new() { ShareId = "s1", Name = "Docs", IsActive = false } },
                Transfers = new List<RcloneTransferStateDto> { new() { JobId = "j1", Status = "Completed" } }
            };
            Assert.False(NativeTrayFlyout.ShouldShowRcloneCard(installedIdle));
            Assert.Null(NativeTrayFlyout.BuildRcloneCardModel(installedIdle, now));
        }

        [Fact]
        public void TrayFlyout_ActiveKcServeAndPullingPeer_BuildsTopPinnedCardAndActionPills()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var summary = new RcloneRuntimeSummaryDto
            {
                Engine = new RcloneEngineStatusDto { IsInstalled = true, InstalledVersion = "v0.1.0" },
                Shares = new List<RcloneShareConfigDto> { new() { ShareId = "proj", Name = "Projects", AccessMode = "ReadOnly", IsActive = true, ActivePeerCount = 1 } },
                ActivePeerSessions = new List<RcloneActivePeerSessionDto>
                {
                    new()
                    {
                        SessionId = "sess-42",
                        PeerDeviceId = "peer-b",
                        PeerName = "DESKTOP-B",
                        ShareId = "proj",
                        ShareName = "Projects",
                        ReportedPercent = 60,
                        CurrentBytesPerSec = 85L * 1024L * 1024L
                    }
                }
            };

            Assert.True(NativeTrayFlyout.ShouldShowRcloneCard(summary));
            var model = NativeTrayFlyout.BuildRcloneCardModel(summary, now);
            Assert.NotNull(model);
            Assert.Equal("LAN Share • Serving", model!.Title);
            Assert.Contains("Projects", model.Subtitle);
            Assert.Contains("1 peer pulling", model.Subtitle);
            Assert.Contains("85.0 MB/s", model.RightMetric);
            Assert.Contains(model.DetailLines, l => l.Contains("DESKTOP-B") && l.Contains("60%"));

            var pills = NativeTrayFlyout.BuildRcloneActionPills(model);
            Assert.Contains(pills, p => p.Label == "Stop Serve");
            Assert.Contains(pills, p => p.Label == "Kick Peer" && p.Id == "sess-42");
            Assert.Contains(pills, p => p.Label == "Open Rclone");
            Assert.DoesNotContain(pills, p => p.Label == "Copy URL");
        }

        [Fact]
        public void TrayFlyout_ActiveWebServeAndTransfer_CapsDrawerHeightAndShowsCopyUrl()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var summary = new RcloneRuntimeSummaryDto
            {
                Engine = new RcloneEngineStatusDto { IsInstalled = true, InstalledVersion = "v0.1.0" },
                WebServes = new List<RcloneWebServeStatusDto>
                {
                    new()
                    {
                        ShareId = "w1",
                        ShareName = "Photos",
                        IsActive = true,
                        Url = "http://192.168.1.20:1771/s/abc123",
                        ExpiresAtUnixMs = now + 12 * 60_000,
                        ActiveClientCount = 2,
                        CurrentBytesPerSec = 10L * 1024L * 1024L
                    }
                },
                Transfers = new List<RcloneTransferStateDto>
                {
                    new()
                    {
                        JobId = "j1",
                        PeerName = "WORK-PC",
                        Direction = "Pull",
                        Mode = "Copy",
                        Status = "Running",
                        CurrentFile = "backup.zip",
                        Percent = 64,
                        BytesPerSec = 40L * 1024L * 1024L
                    }
                },
                ActivePeerSessions = new List<RcloneActivePeerSessionDto>
                {
                    new() { SessionId = "s1", PeerName = "P1", ShareName = "A", CurrentBytesPerSec = 1024 },
                    new() { SessionId = "s2", PeerName = "P2", ShareName = "B", CurrentBytesPerSec = 1024 },
                    new() { SessionId = "s3", PeerName = "P3", ShareName = "C", CurrentBytesPerSec = 1024 }
                }
            };

            var model = NativeTrayFlyout.BuildRcloneCardModel(summary, now);
            Assert.NotNull(model);
            Assert.Equal("LAN Share • Serving + Pulling", model!.Title);
            Assert.True(model.DetailLines.Count <= 3, "Expanded drawer must cap visible lines to <= 3.");
            Assert.True(NativeTrayFlyout.ComputeRcloneDrawerHeight(10) <= 96, "Drawer height must stay compact inside 264px viewport.");

            var pills = NativeTrayFlyout.BuildRcloneActionPills(model);
            Assert.Contains(pills, p => p.Label == "Stop All");
            Assert.Contains(pills, p => p.Label == "Copy URL" && p.Id == "http://192.168.1.20:1771/s/abc123");
            Assert.Contains(pills, p => p.Label == "Open Rclone");
        }

        [Fact]
        public void DaemonMemoryGate_IdleIsUnblocked_AndDaemonPathsHaveZeroWinForms()
        {
            using var daemon = new ConnectDaemonService(isUiSubprocess: false);
            Assert.False(daemon.RcloneDaemonManager.HasActiveWorkload);
            Assert.False(daemon.ShouldSkipWorkingSetTrim);

            // Source-level invariant check on pure-Win32 tray & daemon Rclone services
            string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            string flyoutPath = Path.Combine(repoRoot, "Services", "NativeTrayFlyout.cs");
            string flyoutSrc = File.ReadAllText(flyoutPath);
            Assert.DoesNotContain("using System.Windows.Forms", flyoutSrc);
            Assert.DoesNotContain("using System.Drawing", flyoutSrc);
            Assert.DoesNotContain("System.Windows.Forms.", flyoutSrc);
            Assert.DoesNotContain("System.Drawing.", flyoutSrc);

            string rcloneDir = Path.Combine(repoRoot, "Services", "Rclone");
            foreach (string cs in Directory.EnumerateFiles(rcloneDir, "*.cs"))
            {
                string src = File.ReadAllText(cs);
                Assert.DoesNotContain("using System.Windows.Forms", src);
                Assert.DoesNotContain("using System.Drawing", src);
                Assert.DoesNotContain("System.Windows.Forms.", src);
                Assert.DoesNotContain("System.Drawing.", src);
            }
        }

        [Fact]
        public async Task LiveEngineV010_IfInstalledLocally_BootsDiscoversPortQueriesKcInfoAndQuitsCleanly()
        {
            // Offline-safe gate: skip silently unless the pinned v0.1.0 rclone-kc.exe is installed locally
            string exePath = RclonePaths.EngineExePath;
            if (!File.Exists(exePath)) return;

            string sha256 = RcloneEngineInstaller.ComputeFileSha256(exePath);
            if (!string.Equals(sha256, RcloneEngineInstaller.PinnedExeSha256, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string tempCfgDir = Path.Combine(Path.GetTempPath(), "kc-live-rclone-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempCfgDir);
            try
            {
                using var host = new RcloneProcessHost(
                    exePathOverride: exePath,
                    configPathOverride: Path.Combine(tempCfgDir, "rclone.conf"),
                    cacheDirOverride: Path.Combine(tempCfgDir, "cache"),
                    idleGrace: TimeSpan.FromSeconds(30));

                var rc = await host.EnsureStartedAsync();
                Assert.True(host.IsRunning);
                Assert.True(host.EphemeralRcPort > 0);

                var info = await rc.GetKcInfoAsync();
                Assert.Equal("v0.1.0", info.KcVersion);
                Assert.StartsWith("v1.76", info.UpstreamRcloneVersion);

                string obscured = await rc.ObscureAsync("secret-pass");
                Assert.False(string.IsNullOrWhiteSpace(obscured));
                Assert.NotEqual("secret-pass", obscured);

                await host.StopAsync();
                Assert.False(host.IsRunning);
            }
            finally
            {
                try { if (Directory.Exists(tempCfgDir)) Directory.Delete(tempCfgDir, recursive: true); } catch { }
            }
        }
    }
}
