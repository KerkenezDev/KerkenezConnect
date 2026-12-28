using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.Services.Rclone;
using KerkenezConnect.Cryptography;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class RcloneTransferTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _safeRoot;
        private readonly string _hostShareDir;
        private readonly string _clientDestDir;

        public RcloneTransferTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "kc-rclone-xfer-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _safeRoot = Path.Combine(AppContext.BaseDirectory, "kc-rclone-xfer-safe-" + Guid.NewGuid().ToString("N"));
            _hostShareDir = Path.Combine(_safeRoot, "HostShare");
            _clientDestDir = Path.Combine(_safeRoot, "ClientDest");
            Directory.CreateDirectory(_hostShareDir);
            Directory.CreateDirectory(_clientDestDir);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
            try { if (Directory.Exists(_safeRoot)) Directory.Delete(_safeRoot, recursive: true); } catch { }
        }

        [Fact]
        public void SafeTrash_PullPrefersSameVolumeSibling_FallsBackToAppData()
        {
            string fallbackRoot = Path.Combine(_tempDir, "appdata-backups");

            // Writable non-root parent -> uses sibling .kc-backups
            var (dir1, usedSibling1) = RcloneTransferCoordinator.ResolvePullBackupDir(
                _clientDestDir, "job1", fallbackRoot, probeWritableOverride: _ => true);
            Assert.True(usedSibling1);
            Assert.StartsWith(Path.Combine(_safeRoot, ".kc-backups", "job1"), dir1, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Path.Combine(_clientDestDir, ".kc-backup"), dir1, StringComparison.OrdinalIgnoreCase);

            // Unwritable parent -> falls back to %AppData% backups root
            var (dir2, usedSibling2) = RcloneTransferCoordinator.ResolvePullBackupDir(
                _clientDestDir, "job2", fallbackRoot, probeWritableOverride: _ => false);
            Assert.False(usedSibling2);
            Assert.StartsWith(Path.Combine(fallbackRoot, "job2"), dir2, StringComparison.OrdinalIgnoreCase);

            // Direct child of drive root (parent is C:\) -> falls back
            var (dir3, usedSibling3) = RcloneTransferCoordinator.ResolvePullBackupDir(
                @"C:\MyFolder", "job3", fallbackRoot, probeWritableOverride: _ => true);
            Assert.False(usedSibling3);
            Assert.StartsWith(Path.Combine(fallbackRoot, "job3"), dir3, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void PresetStore_CrudAndExcludeTemplates_PersistsCleanly()
        {
            string file = Path.Combine(_tempDir, "presets.json");
            var store = new RclonePresetStore(file);

            var saved = store.AddOrUpdatePreset(new RclonePresetDto
            {
                Name = "Dev Sync",
                PeerDeviceId = "peer-1",
                ShareId = "proj",
                Direction = "Pull",
                Mode = "Sync",
                LocalPath = _clientDestDir,
                ExcludeRules = RcloneExcludeTemplates.Dev.Concat(RcloneExcludeTemplates.WindowsClutter).ToList(),
                VerifyChecksum = true,
                UseBackupDir = true
            });

            var reloaded = new RclonePresetStore(file);
            Assert.True(reloaded.TryGetPreset(saved.PresetId, out var loaded));
            Assert.Equal("Dev Sync", loaded!.Name);
            Assert.Contains("node_modules/**", loaded.ExcludeRules);
            Assert.Contains("Thumbs.db", loaded.ExcludeRules);
            Assert.True(reloaded.RemovePreset(saved.PresetId));
            Assert.Empty(reloaded.GetPresets());
        }

        [Fact]
        public void ClientSession_BuildEphemeralSftpFsString_UsesStrictlyAllowlistedKeys()
        {
            string fs = RcloneClientSession.BuildEphemeralSftpFsString(54321, "ephem-user", "OBSCURED-PASS", "sub/dir");
            Assert.StartsWith(":sftp,host=127.0.0.1,port=54321,user=ephem-user,pass=OBSCURED-PASS,skip_links=true:sub/dir", fs);
            Assert.DoesNotContain("links=true", fs.Replace("skip_links=true", ""));
            Assert.DoesNotContain("ssh=", fs);
            Assert.DoesNotContain("key_file=", fs);
            Assert.DoesNotContain("known_hosts_file=", fs);
            Assert.DoesNotContain("global.", fs);
        }

        private sealed class TransferMockRcHandler : HttpMessageHandler
        {
            public List<(string Path, string Body)> Calls { get; } = new();
            public int LoopbackBackendPort { get; set; }
            public bool JobFinished { get; set; }
            public bool JobStopCalled { get; private set; }
            public string? LastBwLimit { get; private set; }
            private long _jobIdSeq = 100;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string path = request.RequestUri?.AbsolutePath.TrimStart('/') ?? "";
                string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
                lock (Calls) Calls.Add((path, body));

                switch (path)
                {
                    case "core/obscure":
                        return JsonResp("{\"obscured\":\"OBSCURED_SECRET_TOKEN\"}");
                    case "serve/start":
                        return JsonResp($"{{\"id\":\"srv-1\",\"addr\":\"127.0.0.1:{LoopbackBackendPort}\"}}");
                    case "serve/stop":
                        return JsonResp("{}");
                    case "operations/list":
                        return JsonResp("{\"list\":[{\"Name\":\"docs\",\"Path\":\"docs\",\"Size\":0,\"IsDir\":true},{\"Name\":\"notes.md\",\"Path\":\"notes.md\",\"Size\":2048,\"ModTime\":\"2026-12-28T10:00:00Z\",\"IsDir\":false}]}");
                    case "sync/sync":
                        if (body.Contains("\"_async\":true", StringComparison.Ordinal))
                        {
                            long id = Interlocked.Increment(ref _jobIdSeq);
                            return JsonResp($"{{\"jobid\":{id}}}");
                        }
                        return JsonResp("{\"missingOnDst\":[\"new.txt\"],\"differ\":[\"edit.txt\"],\"missingOnSrc\":[\"old.txt\"]}");
                    case "sync/copy":
                        return JsonResp($"{{\"jobid\":{Interlocked.Increment(ref _jobIdSeq)}}}");
                    case "operations/check":
                        return JsonResp("{\"match\":[\"a.txt\",\"b.txt\"],\"differ\":[\"c.txt\"],\"missingOnSrc\":[\"d.txt\"],\"missingOnDst\":[]}");
                    case "core/stats":
                        return JsonResp("{\"bytes\":5242880,\"totalBytes\":10485760,\"speed\":2621440,\"eta\":2,\"transfers\":1,\"totalTransfers\":2,\"transferring\":[{\"name\":\"video.mp4\",\"bytes\":5242880,\"size\":10485760,\"percentage\":50,\"speed\":2621440}]}");
                    case "job/status":
                        return JsonResp(JobFinished ? "{\"id\":101,\"finished\":true,\"success\":true}" : "{\"id\":101,\"finished\":false,\"success\":false}");
                    case "job/stop":
                        JobStopCalled = true;
                        JobFinished = true;
                        return JsonResp("{}");
                    case "core/bwlimit":
                        using (var doc = JsonDocument.Parse(body))
                            LastBwLimit = doc.RootElement.GetProperty("rate").GetString();
                        return JsonResp("{\"bytesPerSecond\":52428800}");
                    default:
                        return JsonResp("{}");
                }
            }

            private static HttpResponseMessage JsonResp(string json) =>
                new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }

        [Fact]
        public async Task EndToEnd_TwoDaemonInstances_Pair_Browse_Copy_DryRunSync_Verify_BwLimit_Cancel_AndHeartbeat()
        {
            // Echo backend standing in for Host's loopback serve/sftp
            var echoListener = new TcpListener(IPAddress.Loopback, 0);
            echoListener.Start();
            int echoPort = ((IPEndPoint)echoListener.LocalEndpoint).Port;
            using var echoCts = new CancellationTokenSource();
            var echoTask = Task.Run(async () =>
            {
                while (!echoCts.IsCancellationRequested)
                {
                    try
                    {
                        var c = await echoListener.AcceptTcpClientAsync(echoCts.Token);
                        _ = Task.Run(async () =>
                        {
                            using (c) using (var s = c.GetStream())
                            {
                                byte[] buf = new byte[4096];
                                while (true)
                                {
                                    int n = await s.ReadAsync(buf, echoCts.Token);
                                    if (n <= 0) break;
                                    await s.WriteAsync(buf.AsMemory(0, n), echoCts.Token);
                                }
                            }
                        });
                    }
                    catch { break; }
                }
            });

            var hostRcMock = new TransferMockRcHandler { LoopbackBackendPort = echoPort };
            var clientRcMock = new TransferMockRcHandler();
            using var hostRc = new RcloneRcClient(12350, "u", "p", hostRcMock);
            using var clientRc = new RcloneRcClient(12351, "u", "p", clientRcMock);

            var hostCfg = new ConfigService();
            hostCfg.Settings.DeviceId = "host-pc";
            hostCfg.Settings.DeviceName = "HOST-PC";
            hostCfg.Settings.RcloneControlPort = GetFreeTcpPort();
            hostCfg.Settings.RcloneAutoDiscoverWhenInstalled = false;

            var clientCfg = new ConfigService();
            clientCfg.Settings.DeviceId = "client-pc";
            clientCfg.Settings.DeviceName = "CLIENT-PC";
            clientCfg.Settings.RcloneControlPort = GetFreeTcpPort();
            clientCfg.Settings.RcloneAutoDiscoverWhenInstalled = false;

            var hostCertSvc = new CertificateService(Path.Combine(_tempDir, "h-cert"));
            hostCertSvc.InitializeOrLoad("host-pc");
            var clientCertSvc = new CertificateService(Path.Combine(_tempDir, "c-cert"));
            clientCertSvc.InitializeOrLoad("client-pc");

            var hostTrust = new RclonePeerTrustStore(Path.Combine(_tempDir, "h-peers.dat"));
            var clientTrust = new RclonePeerTrustStore(Path.Combine(_tempDir, "c-peers.dat"));
            var hostShares = new RcloneShareStore(Path.Combine(_tempDir, "h-shares.json"));
            Assert.True(hostShares.AddOrUpdateShare(new RcloneShareConfigDto
            {
                ShareId = "media",
                Name = "Media",
                LocalPath = _hostShareDir,
                AccessMode = "ReadWrite"
            }, out _));

            int hostServes = 0;
            int clientJobs = 0;
            using var hostReg = new RcloneSessionRegistry();
            using var hostServing = new RcloneServingHost(
                _ => Task.FromResult(hostRc), hostReg,
                () => Interlocked.Increment(ref hostServes),
                () => Interlocked.Decrement(ref hostServes),
                () => WindowsNetworkCategory.Private);

            using var hostMgr = new RcloneDaemonManager(
                hostCfg, hostCertSvc, false,
                hostTrust, new RcloneEngineInstaller(Path.Combine(_tempDir, "h-eng")),
                new RcloneProcessHost(Path.Combine(_tempDir, "h-eng", "rclone-kc.exe")),
                hostShares, hostServing,
                new RclonePresetStore(Path.Combine(_tempDir, "h-presets.json")));

            using var clientXfer = new RcloneTransferCoordinator(
                _ => Task.FromResult(clientRc),
                () => Interlocked.Increment(ref clientJobs),
                () => Interlocked.Decrement(ref clientJobs),
                Path.Combine(_tempDir, "c-backups"));

            using var clientMgr = new RcloneDaemonManager(
                clientCfg, clientCertSvc, false,
                clientTrust, new RcloneEngineInstaller(Path.Combine(_tempDir, "c-eng")),
                new RcloneProcessHost(Path.Combine(_tempDir, "c-eng", "rclone-kc.exe")),
                new RcloneShareStore(Path.Combine(_tempDir, "c-shares.json")),
                null,
                new RclonePresetStore(Path.Combine(_tempDir, "c-presets.json")),
                clientXfer);

            try
            {
                Assert.True((await hostMgr.StartKcShareAsync("media")).Ok);
                int hostPort = hostMgr.BoundTcpPort;

                // 1. Pair Client -> Host using 6-digit PIN
                var (pin, _) = hostMgr.CreatePairingPin(TimeSpan.FromMinutes(1));
                var pairTask = clientMgr.PairWithPeerAsync("127.0.0.1", hostPort, pin);
                for (int i = 0; i < 40 && hostMgr.GetRuntimeSummary()?.PendingPairRequest == null; i++)
                {
                    await Task.Delay(50);
                }
                Assert.NotNull(hostMgr.GetRuntimeSummary()?.PendingPairRequest);
                hostMgr.RespondToPendingPairRequest(true);
                var pairRes = await pairTask;
                Assert.True(pairRes.Ok);
                Assert.True(clientTrust.TryGetById("host-pc", out _));
                Assert.True(hostTrust.TryGetById("client-pc", out _));

                // 2. List peer shares via RPC
                var listShares = await clientMgr.HandleRpcRequestAsync(new RcloneRpcRequest
                {
                    Method = "rclone_list_peer_shares",
                    PeerDeviceId = "host-pc"
                });
                Assert.True(listShares.Ok);
                Assert.Equal("media", Assert.Single(listShares.PeerShares!).ShareId);

                // 3. Browse remote folder via RPC
                var browse = await clientMgr.HandleRpcRequestAsync(new RcloneRpcRequest
                {
                    Method = "rclone_browse",
                    PeerDeviceId = "host-pc",
                    ShareId = "media",
                    RemotePath = "/"
                });
                Assert.True(browse.Ok);
                Assert.Equal(2, browse.Entries!.Count);
                Assert.Contains(browse.Entries, e => e.Name == "notes.md" && !e.IsDir);

                // 4. Dry-run preview (Pull) + verify unconfirmed Sync is rejected
                var previewPull = await clientMgr.HandleRpcRequestAsync(new RcloneRpcRequest
                {
                    Method = "rclone_sync_preview",
                    PeerDeviceId = "host-pc",
                    ShareId = "media",
                    LocalPath = _clientDestDir,
                    Direction = "Pull",
                    VerifyChecksum = true
                });
                Assert.True(previewPull.Ok);
                Assert.Equal(1, previewPull.SyncPreview!.AddCount);
                Assert.Equal(1, previewPull.SyncPreview.UpdateCount);
                Assert.Equal(1, previewPull.SyncPreview.DeleteCount);
                Assert.True(previewPull.SyncPreview.SafeTrashSupported);
                Assert.NotNull(previewPull.SyncPreview.PlannedBackupDir);

                var unconfirmed = await clientMgr.StartSyncJobAsync(
                    "host-pc", "media", null, _clientDestDir, "Pull", null, false, true, confirmedPreview: false);
                Assert.False(unconfirmed.Ok);
                Assert.Equal("preview_required", unconfirmed.ErrorCode);

                // 5. Confirmed Pull Sync includes external non-overlapping _config.BackupDir; Push Sync omits it
                clientRcMock.JobFinished = true;
                var pullSync = await clientMgr.StartSyncJobAsync(
                    "host-pc", "media", null, _clientDestDir, "Pull", RcloneExcludeTemplates.Dev.ToList(), false, useBackupDir: true, confirmedPreview: true);
                Assert.True(pullSync.Ok);
                var pullSyncCall = clientRcMock.Calls.Last(c => c.Path == "sync/sync" && c.Body.Contains("\"_async\":true"));
                using (var doc = JsonDocument.Parse(pullSyncCall.Body))
                {
                    string backupDir = doc.RootElement.GetProperty("_config").GetProperty("BackupDir").GetString()!;
                    Assert.Contains(".kc-backups", backupDir);
                    Assert.DoesNotContain(Path.Combine(_clientDestDir, ".kc-backup"), backupDir);
                }
                await Task.Delay(200);

                var pushSync = await clientMgr.StartSyncJobAsync(
                    "host-pc", "media", null, _clientDestDir, "Push", null, false, useBackupDir: true, confirmedPreview: true);
                Assert.True(pushSync.Ok);
                var pushSyncCall = clientRcMock.Calls.Last(c => c.Path == "sync/sync" && c.Body.Contains("\"_async\":true"));
                using (var doc = JsonDocument.Parse(pushSyncCall.Body))
                {
                    Assert.False(doc.RootElement.GetProperty("_config").TryGetProperty("BackupDir", out _));
                }
                await Task.Delay(200);

                // 6. Verify (operations/check)
                var verify = await clientMgr.HandleRpcRequestAsync(new RcloneRpcRequest
                {
                    Method = "rclone_verify",
                    PeerDeviceId = "host-pc",
                    ShareId = "media",
                    LocalPath = _clientDestDir
                });
                Assert.True(verify.Ok);
                Assert.Equal(2, verify.VerifyResult!.MatchedCount);
                Assert.Equal(1, verify.VerifyResult.DifferCount);
                Assert.Equal(1, verify.VerifyResult.MissingOnSrcCount);

                // 7. Long-running Copy Pull sends progress heartbeat to Host + supports live bwlimit & Cancel
                clientRcMock.JobFinished = false;
                var copyRes = await clientMgr.StartCopyJobAsync(
                    "host-pc", "media", null, _clientDestDir, "Pull", null, false);
                Assert.True(copyRes.Ok);
                Assert.True(clientMgr.HasActiveTransfers);

                // Wait for first heartbeat to reach Host
                for (int i = 0; i < 60; i++)
                {
                    var hs = hostMgr.GetRuntimeSummary()?.ActivePeerSessions.FirstOrDefault();
                    if (hs != null && hs.ReportedPercent is >= 49.0 && hs.ReportedCurrentFile == "video.mp4") break;
                    await Task.Delay(100);
                }
                var hostSess = Assert.Single(hostMgr.GetRuntimeSummary()!.ActivePeerSessions);
                Assert.Equal("video.mp4", hostSess.ReportedCurrentFile);
                Assert.Equal(50.0, hostSess.ReportedPercent);

                Assert.True(await clientMgr.SetBandwidthLimitAsync(50, persistSetting: false));
                Assert.Equal("50M", clientRcMock.LastBwLimit);

                Assert.True(await clientMgr.CancelTransferJobAsync(copyRes.JobId!));
                await Task.Delay(200);
                Assert.True(clientRcMock.JobStopCalled);
                Assert.False(clientMgr.HasActiveTransfers);
                Assert.Equal(0, clientJobs);
            }
            finally
            {
                await hostMgr.StopAllServesAsync();
                echoCts.Cancel();
                echoListener.Stop();
                await Task.WhenAny(echoTask, Task.Delay(500));
            }
        }

        private static int GetFreeTcpPort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }
    }
}
