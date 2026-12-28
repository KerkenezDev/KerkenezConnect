using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Cryptography;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.Services.Rclone;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class RcloneServingTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _safeShareDir;

        public RcloneServingTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "kc-rclone-serve-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            // Place the allowed share folder outside %UserProfile%\AppData so RclonePathGuard accepts it
            _safeShareDir = Path.Combine(AppContext.BaseDirectory, "kc-rclone-safe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_safeShareDir);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
            try { if (Directory.Exists(_safeShareDir)) Directory.Delete(_safeShareDir, recursive: true); } catch { }
        }

        private static X509Certificate2 CreateTestCert(string cn)
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest($"CN={cn}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2") }, false));
            using var selfSigned = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            return X509CertificateLoader.LoadPkcs12(selfSigned.Export(X509ContentType.Pfx, "test"), "test", X509KeyStorageFlags.Exportable);
        }

        [Fact]
        public void PathGuard_BlocksOsRootsAncestorsUncAndSystemDirs_AllowsNormalFolder()
        {
            // Blocked: empty, relative, UNC, drive root
            Assert.False(RclonePathGuard.ValidateSharePath("", out _, out _, requireExists: false));
            Assert.False(RclonePathGuard.ValidateSharePath("relative\\path", out _, out _, requireExists: false));
            Assert.False(RclonePathGuard.ValidateSharePath(@"\\server\share", out _, out _, requireExists: false));
            Assert.False(RclonePathGuard.ValidateSharePath(@"C:\", out _, out _, requireExists: false));

            // Blocked: Windows, ProgramFiles, ProgramFiles(x86), ProgramData, AppData, SuiteFolder
            Assert.False(RclonePathGuard.ValidateSharePath(Environment.GetFolderPath(Environment.SpecialFolder.Windows), out _, out _, requireExists: false));
            Assert.False(RclonePathGuard.ValidateSharePath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), out _, out _, requireExists: false));
            Assert.False(RclonePathGuard.ValidateSharePath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), out _, out _, requireExists: false));
            Assert.False(RclonePathGuard.ValidateSharePath(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), out _, out _, requireExists: false));
            Assert.False(RclonePathGuard.ValidateSharePath(ConfigService.SuiteFolder, out _, out _, requireExists: false));

            // Blocked: ancestors of %AppData%\Kerkenez (e.g., C:\Users\<user>, %AppData%) and AppData\Local\Temp
            Assert.False(RclonePathGuard.ValidateSharePath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), out _, out _, requireExists: false));
            Assert.False(RclonePathGuard.ValidateSharePath(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), out _, out _, requireExists: false));
            Assert.False(RclonePathGuard.ValidateSharePath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), out _, out _, requireExists: false));
            Assert.False(RclonePathGuard.ValidateSharePath(Path.GetTempPath(), out _, out _, requireExists: false));

            // Allowed normal directory + :local,skip_links=true: fs string
            Assert.True(RclonePathGuard.ValidateSharePath(_safeShareDir, out string normalized, out string? err));
            Assert.Null(err);
            Assert.Equal($":local,skip_links=true:{normalized}", RclonePathGuard.BuildLocalFsString(normalized));

            // Test symlink pointing into ConfigService.SuiteFolder if OS allows creating symlinks without admin
            string linkPath = Path.Combine(_tempDir, "SneakyLink");
            bool symlinkCreated = false;
            try
            {
                Directory.CreateSymbolicLink(linkPath, ConfigService.SuiteFolder);
                symlinkCreated = true;
            }
            catch { }

            if (symlinkCreated)
            {
                Assert.False(RclonePathGuard.ValidateSharePath(linkPath, out _, out _));
            }
        }

        [Fact]
        public void ShareStore_CrudAndAclEnforcement_PersistsCleanly()
        {
            string file = Path.Combine(_tempDir, "shares.json");
            var store = new RcloneShareStore(file);

            // Rejects restricted path
            Assert.False(store.AddOrUpdateShare(new RcloneShareConfigDto
            {
                ShareId = "bad",
                Name = "Bad",
                LocalPath = Environment.GetFolderPath(Environment.SpecialFolder.Windows)
            }, out string? err));
            Assert.NotNull(err);

            // Adds valid share with ReadOnly default
            Assert.True(store.AddOrUpdateShare(new RcloneShareConfigDto
            {
                ShareId = "s1",
                Name = "Projects",
                LocalPath = _safeShareDir,
                AllowedPeerIds = new List<string> { "peer-allowed" }
            }, out _));

            var reloaded = new RcloneShareStore(file);
            Assert.True(reloaded.TryGetShare("s1", out var s));
            Assert.Equal("ReadOnly", s!.AccessMode);
            Assert.True(RcloneShareStore.IsPeerAllowed(s, "peer-allowed"));
            Assert.False(RcloneShareStore.IsPeerAllowed(s, "peer-denied"));

            // Empty allowlist allows all paired peers
            Assert.True(reloaded.AddOrUpdateShare(new RcloneShareConfigDto
            {
                ShareId = "s2",
                Name = "OpenToPaired",
                LocalPath = _safeShareDir
            }, out _));
            Assert.True(reloaded.TryGetShare("s2", out var s2));
            Assert.True(RcloneShareStore.IsPeerAllowed(s2!, "any-paired-peer"));
        }

        private sealed class MockRcHandler : HttpMessageHandler
        {
            public List<(string Path, string Body)> Calls { get; } = new();
            public int LoopbackBackendPort { get; set; }
            public int StopCount { get; private set; }
            private int _startCounter;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string path = request.RequestUri?.AbsolutePath.TrimStart('/') ?? "";
                string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
                lock (Calls) Calls.Add((path, body));

                if (path == "serve/start")
                {
                    int idNum = Interlocked.Increment(ref _startCounter);
                    string json = JsonSerializer.Serialize(new { id = $"srv-{idNum}", addr = $"127.0.0.1:{LoopbackBackendPort}" });
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
                }
                if (path == "serve/stop")
                {
                    StopCount++;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            }
        }

        [Fact]
        public async Task KcServing_LoopbackMtlsTunnel_EnforcesAcl_PoolsMultiSockets_MetersBytes_AndInstantKick()
        {
            // Spin up a loopback echo server simulating rclone serve sftp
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
                            using (c)
                            using (var s = c.GetStream())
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

            var mockRc = new MockRcHandler { LoopbackBackendPort = echoPort };
            using var rcClient = new RcloneRcClient(12345, "u", "p", mockRc);

            var cfg = new ConfigService();
            cfg.Settings.RcloneControlPort = GetFreeTcpPort();
            cfg.Settings.RcloneAutoDiscoverWhenInstalled = false;

            var hostCertSvc = new CertificateService(Path.Combine(_tempDir, "host-cert"));
            var hostCert = hostCertSvc.InitializeOrLoad("host-1");
            using var allowedClientCert = CreateTestCert("peer-allowed");
            using var deniedClientCert = CreateTestCert("peer-denied");

            var hostTrust = new RclonePeerTrustStore(Path.Combine(_tempDir, "host_peers.dat"));
            hostTrust.AddOrUpdatePeer(new RcloneTrustedPeer
            {
                DeviceId = "peer-allowed",
                DeviceName = "DESKTOP-B",
                CertFingerprintSha256 = FingerprintHelper.ComputeSha256Fingerprint(allowedClientCert)
            });
            hostTrust.AddOrUpdatePeer(new RcloneTrustedPeer
            {
                DeviceId = "peer-denied",
                DeviceName = "INTRUDER",
                CertFingerprintSha256 = FingerprintHelper.ComputeSha256Fingerprint(deniedClientCert)
            });

            var clientTrust = new RclonePeerTrustStore(Path.Combine(_tempDir, "client_peers.dat"));
            clientTrust.AddOrUpdatePeer(new RcloneTrustedPeer
            {
                DeviceId = "host-1",
                DeviceName = "HOST",
                CertFingerprintSha256 = FingerprintHelper.ComputeSha256Fingerprint(hostCert)
            });

            var shareStore = new RcloneShareStore(Path.Combine(_tempDir, "shares.json"));
            Assert.True(shareStore.AddOrUpdateShare(new RcloneShareConfigDto
            {
                ShareId = "proj",
                Name = "Projects",
                LocalPath = _safeShareDir,
                AccessMode = "ReadOnly",
                AllowedPeerIds = new List<string> { "peer-allowed" }
            }, out _));

            int serves = 0;
            using var sessionReg = new RcloneSessionRegistry();
            using var servingHost = new RcloneServingHost(
                _ => Task.FromResult(rcClient),
                sessionReg,
                () => Interlocked.Increment(ref serves),
                () => Interlocked.Decrement(ref serves),
                () => WindowsNetworkCategory.Private);

            using var hostMgr = new RcloneDaemonManager(
                cfg, hostCertSvc, false,
                hostTrust,
                new RcloneEngineInstaller(Path.Combine(_tempDir, "eng")),
                new RcloneProcessHost(Path.Combine(_tempDir, "eng", "rclone-kc.exe")),
                shareStore,
                servingHost);

            // Start KC share -> verify canonical serve/start keys
            var startRes = await hostMgr.StartKcShareAsync("proj");
            Assert.True(startRes.Ok);
            Assert.Equal(1, serves);
            Assert.True(hostMgr.HasActiveShares);
            Assert.True(hostMgr.IsListenerActive);
            int hostPort = hostMgr.BoundTcpPort;
            Assert.True(hostPort > 0);

            var startCall = mockRc.Calls.First(c => c.Path == "serve/start");
            using (var doc = JsonDocument.Parse(startCall.Body))
            {
                Assert.Equal("sftp", doc.RootElement.GetProperty("type").GetString());
                Assert.Equal("127.0.0.1:0", doc.RootElement.GetProperty("addr").GetString());
                Assert.StartsWith(":local,skip_links=true:", doc.RootElement.GetProperty("fs").GetString());
                Assert.True(doc.RootElement.GetProperty("vfsOpt").GetProperty("ReadOnly").GetBoolean());
            }

            try
            {
                // 1. Denied paired peer gets access_denied on OpenTunnelRequest
                using (var deniedTcp = new TcpClient())
                {
                    await deniedTcp.ConnectAsync(IPAddress.Loopback, hostPort);
                    using var deniedCh = await RcloneControlChannel.AuthenticateAsClientAsync(deniedTcp, deniedClientCert, clientTrust, false);
                    await deniedCh.SendAsync(
                        RcloneMessageTypes.OpenTunnelRequest,
                        new RcloneOpenTunnelRequestPayload { ShareId = "proj", SessionId = "sess-1" },
                        ConnectJsonContext.Default.RcloneOpenTunnelRequestPayload);
                    var errEnv = await deniedCh.ReceiveAsync();
                    Assert.NotNull(errEnv);
                    Assert.Equal(RcloneMessageTypes.Error, errEnv!.Type);
                    var errPayload = RcloneProtocolCodec.UnpackPayload(errEnv, ConnectJsonContext.Default.RcloneErrorPayload);
                    Assert.Equal(RcloneErrorCodes.AccessDenied, errPayload!.Code);
                }

                // 2. Allowed peer opens 2 concurrent pooled sockets under shared SessionId "sess-pool"
                using var tcpA = new TcpClient();
                using var tcpB = new TcpClient();
                await tcpA.ConnectAsync(IPAddress.Loopback, hostPort);
                await tcpB.ConnectAsync(IPAddress.Loopback, hostPort);
                using var chA = await RcloneControlChannel.AuthenticateAsClientAsync(tcpA, allowedClientCert, clientTrust, false);
                using var chB = await RcloneControlChannel.AuthenticateAsClientAsync(tcpB, allowedClientCert, clientTrust, false);

                await chA.SendAsync(RcloneMessageTypes.OpenTunnelRequest, new RcloneOpenTunnelRequestPayload { ShareId = "proj", SessionId = "sess-pool" }, ConnectJsonContext.Default.RcloneOpenTunnelRequestPayload);
                await chB.SendAsync(RcloneMessageTypes.OpenTunnelRequest, new RcloneOpenTunnelRequestPayload { ShareId = "proj", SessionId = "sess-pool" }, ConnectJsonContext.Default.RcloneOpenTunnelRequestPayload);

                var respA = RcloneProtocolCodec.UnpackPayload((await chA.ReceiveAsync())!, ConnectJsonContext.Default.RcloneOpenTunnelResponsePayload)!;
                var respB = RcloneProtocolCodec.UnpackPayload((await chB.ReceiveAsync())!, ConnectJsonContext.Default.RcloneOpenTunnelResponsePayload)!;
                Assert.True(respA.Accepted);
                Assert.True(respB.Accepted);
                Assert.Equal(respA.Password, respB.Password);

                var (streamA, rawTcpA) = chA.DetachRawStream();
                var (streamB, rawTcpB) = chB.DetachRawStream();
                using (rawTcpA) using (rawTcpB) using (streamA) using (streamB)
                {
                    byte[] payloadA = Encoding.UTF8.GetBytes("HELLO-POOL-SOCKET-A");
                    byte[] payloadB = Encoding.UTF8.GetBytes("HELLO-POOL-SOCKET-B");
                    await streamA.WriteAsync(payloadA);
                    await streamB.WriteAsync(payloadB);
                    await streamA.FlushAsync();
                    await streamB.FlushAsync();

                    byte[] recvA = new byte[payloadA.Length];
                    byte[] recvB = new byte[payloadB.Length];
                    Assert.True(await RcloneProtocolCodec.ReadExactAsync(streamA, recvA));
                    Assert.True(await RcloneProtocolCodec.ReadExactAsync(streamB, recvB));
                    Assert.Equal(payloadA, recvA);
                    Assert.Equal(payloadB, recvB);

                    // Heartbeat updates host runtime summary (clean TLS close avoids TCP RST on Windows Schannel)
                    using (var hbTcp = new TcpClient())
                    {
                        await hbTcp.ConnectAsync(IPAddress.Loopback, hostPort);
                        using var hbCh = await RcloneControlChannel.AuthenticateAsClientAsync(hbTcp, allowedClientCert, clientTrust, false);
                        await hbCh.SendAsync(RcloneMessageTypes.ProgressHeartbeat, new RcloneProgressHeartbeatPayload
                        {
                            SessionId = "sess-pool",
                            ShareId = "proj",
                            CurrentFile = "archive.zip",
                            Percent = 62.5,
                            BytesPerSec = 50_000_000
                        }, ConnectJsonContext.Default.RcloneProgressHeartbeatPayload);
                        await hbCh.CompleteOneWaySendAsync();
                    }

                    RcloneRuntimeSummaryDto? summary = null;
                    for (int i = 0; i < 50; i++)
                    {
                        summary = hostMgr.GetRuntimeSummary();
                        var cur = summary?.ActivePeerSessions.FirstOrDefault();
                        if (cur != null && cur.ReportedCurrentFile == "archive.zip" && cur.ReportedPercent == 62.5)
                        {
                            break;
                        }
                        await Task.Delay(100);
                    }
                    Assert.NotNull(summary);
                    var sessDto = Assert.Single(summary!.ActivePeerSessions);
                    Assert.True(sessDto.BytesReceived >= payloadA.Length + payloadB.Length);
                    Assert.True(sessDto.BytesSent >= payloadA.Length + payloadB.Length);
                    Assert.Equal("archive.zip", sessDto.ReportedCurrentFile);
                    Assert.Equal(62.5, sessDto.ReportedPercent);

                    // Stress check: 10 back-to-back heartbeats all arrive cleanly with zero drops
                    for (int h = 0; h < 10; h++)
                    {
                        string expectedFile = $"file-{h}.bin";
                        double expectedPct = 10.0 + h * 5.0;
                        using var hbTcp = new TcpClient();
                        await hbTcp.ConnectAsync(IPAddress.Loopback, hostPort);
                        using var hbCh = await RcloneControlChannel.AuthenticateAsClientAsync(hbTcp, allowedClientCert, clientTrust, false);
                        await hbCh.SendAsync(RcloneMessageTypes.ProgressHeartbeat, new RcloneProgressHeartbeatPayload
                        {
                            SessionId = "sess-pool",
                            ShareId = "proj",
                            CurrentFile = expectedFile,
                            Percent = expectedPct,
                            BytesPerSec = 10_000_000
                        }, ConnectJsonContext.Default.RcloneProgressHeartbeatPayload);
                        await hbCh.CompleteOneWaySendAsync();

                        RcloneActivePeerSessionDto? latest = null;
                        for (int w = 0; w < 30; w++)
                        {
                            latest = hostMgr.GetRuntimeSummary()?.ActivePeerSessions.FirstOrDefault();
                            if (latest?.ReportedCurrentFile == expectedFile && latest.ReportedPercent == expectedPct)
                            {
                                break;
                            }
                            await Task.Delay(50);
                        }
                        Assert.NotNull(latest);
                        Assert.Equal(expectedFile, latest!.ReportedCurrentFile);
                        Assert.Equal(expectedPct, latest.ReportedPercent);
                    }

                    // Kick immediately terminates ALL pooled sockets for sess-pool
                    Assert.True(hostMgr.KickPeerSession("sess-pool"));
                    using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    int eofA = await streamA.ReadAsync(new byte[16], readTimeout.Token);
                    int eofB = await streamB.ReadAsync(new byte[16], readTimeout.Token);
                    Assert.Equal(0, eofA);
                    Assert.Equal(0, eofB);
                }
            }
            finally
            {
                await hostMgr.StopAllServesAsync();
                Assert.Equal(0, serves);
                echoCts.Cancel();
                echoListener.Stop();
                await Task.WhenAny(echoTask, Task.Delay(500));
            }
        }

        [Fact]
        public async Task OpenWebServe_LoopbackHttpBridge_EnforcesReadOnlyTokenDisableZipPublicWifiGuardAndAutoExpiry()
        {
            // Minimal loopback HTTP server simulating rclone serve http
            var httpListener = new TcpListener(IPAddress.Loopback, 0);
            httpListener.Start();
            int backendPort = ((IPEndPoint)httpListener.LocalEndpoint).Port;
            using var backendCts = new CancellationTokenSource();
            var backendTask = Task.Run(async () =>
            {
                while (!backendCts.IsCancellationRequested)
                {
                    try
                    {
                        var c = await httpListener.AcceptTcpClientAsync(backendCts.Token);
                        _ = Task.Run(async () =>
                        {
                            using (c)
                            using (var s = c.GetStream())
                            {
                                byte[] reqBuf = new byte[1024];
                                _ = await s.ReadAsync(reqBuf, backendCts.Token);
                                byte[] resp = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 14\r\nConnection: close\r\n\r\nhello-web-test");
                                await s.WriteAsync(resp, backendCts.Token);
                                await s.FlushAsync(backendCts.Token);
                            }
                        });
                    }
                    catch { break; }
                }
            });

            var mockRc = new MockRcHandler { LoopbackBackendPort = backendPort };
            using var rcClient = new RcloneRcClient(12346, "u", "p", mockRc);
            using var sessionReg = new RcloneSessionRegistry();

            var category = WindowsNetworkCategory.Public;
            int serves = 0;
            using var servingHost = new RcloneServingHost(
                _ => Task.FromResult(rcClient),
                sessionReg,
                () => Interlocked.Increment(ref serves),
                () => Interlocked.Decrement(ref serves),
                () => category);

            var share = new RcloneShareConfigDto
            {
                ShareId = "web1",
                Name = "Docs",
                LocalPath = _safeShareDir,
                AccessMode = "ReadWrite" // Even if share is RW, Open LAN Web Serve MUST force ReadOnly!
            };

            try
            {
                // 1. Blocked on Public Wi-Fi without explicit confirmation
                var blocked = await servingHost.StartWebServeAsync(share, IPAddress.Loopback, 0, TimeSpan.FromSeconds(5), disableZip: true, allowOnPublicNetwork: false);
                Assert.False(blocked.Ok);
                Assert.Equal("public_network_blocked", blocked.ErrorCode);

                // 2. Allowed with explicit confirmation; verify loopback addr, ReadOnly=true, /s/<token>, disable_zip=true
                var started = await servingHost.StartWebServeAsync(share, IPAddress.Loopback, 0, TimeSpan.FromMilliseconds(900), disableZip: true, allowOnPublicNetwork: true);
                Assert.True(started.Ok);
                Assert.NotNull(started.Status);
                Assert.Contains("/s/", started.Status!.Url);
                Assert.True(started.Status.DisableZip);
                Assert.Equal(1, serves);

                var startCall = mockRc.Calls.First(c => c.Path == "serve/start");
                using (var doc = JsonDocument.Parse(startCall.Body))
                {
                    Assert.Equal("http", doc.RootElement.GetProperty("type").GetString());
                    Assert.Equal("127.0.0.1:0", doc.RootElement.GetProperty("addr").GetString());
                    Assert.True(doc.RootElement.GetProperty("vfsOpt").GetProperty("ReadOnly").GetBoolean());
                    Assert.True(doc.RootElement.GetProperty("disable_zip").GetBoolean());
                    Assert.StartsWith("/s/", doc.RootElement.GetProperty("baseurl").GetString());
                }

                // 3. Bridge forwards real HTTP GET and meters bytes sent
                using (var http = new HttpClient())
                {
                    string body = await http.GetStringAsync(started.Status.Url);
                    Assert.Equal("hello-web-test", body);
                }

                var metered = Assert.Single(servingHost.GetWebServeStatuses());
                Assert.True(metered.BytesSent > 0);

                // 4. Auto-expiry stops web serve and decrements active serve count to 0
                await Task.Delay(1300);
                Assert.Equal(0, serves);
                Assert.Empty(servingHost.GetWebServeStatuses());
                Assert.True(mockRc.StopCount >= 1);
            }
            finally
            {
                await servingHost.StopAllAsync();
                backendCts.Cancel();
                httpListener.Stop();
                await Task.WhenAny(backendTask, Task.Delay(500));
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
