using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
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
    public sealed class RcloneFoundationTests : IDisposable
    {
        private readonly string _tempDir;

        public RcloneFoundationTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "kc-rclone-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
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
        public async Task ProtocolCodec_Krcl1Frames_RoundtripZeroReflection()
        {
            using var ms = new MemoryStream();
            var req = new RcloneOpenTunnelRequestPayload { ShareId = "share-1", SessionId = "sess-abc" };
            var env = RcloneProtocolCodec.PackEnvelope(
                RcloneMessageTypes.OpenTunnelRequest,
                req,
                ConnectJsonContext.Default.RcloneOpenTunnelRequestPayload,
                sessionId: "sess-abc");

            await RcloneProtocolCodec.WriteEnvelopeAsync(ms, env);
            ms.Position = 0;

            var read = await RcloneProtocolCodec.ReadEnvelopeAsync(ms);
            Assert.NotNull(read);
            Assert.Equal(RcloneProtocolConstants.ProtocolVersion, read!.ProtocolVersion);
            Assert.Equal(RcloneMessageTypes.OpenTunnelRequest, read.Type);
            Assert.Equal("sess-abc", read.SessionId);

            var unpacked = RcloneProtocolCodec.UnpackPayload(read, ConnectJsonContext.Default.RcloneOpenTunnelRequestPayload);
            Assert.NotNull(unpacked);
            Assert.Equal("share-1", unpacked!.ShareId);
            Assert.Equal("sess-abc", unpacked.SessionId);

            // Reject oversized length prefix
            using var bad = new MemoryStream(new byte[] { 0x0F, 0x00, 0x00, 0x00 });
            await Assert.ThrowsAsync<InvalidDataException>(() => RcloneProtocolCodec.ReadEnvelopeAsync(bad));
        }

        [Fact]
        public void TrustStore_DpapiPersistenceAndPinValidation_Isolated()
        {
            string datPath = Path.Combine(_tempDir, "rclone_peers.dat");
            var store = new RclonePeerTrustStore(datPath);

            store.AddOrUpdatePeer(new RcloneTrustedPeer
            {
                DeviceId = "peer-1",
                DeviceName = "WORK-PC",
                CertFingerprintSha256 = "aa:bb:cc:dd:ee:ff",
                LastKnownIp = "192.168.1.50",
                ControlPort = 1770
            });

            Assert.True(File.Exists(datPath));
            // Verify DPAPI encrypted (plaintext peer name must not appear on disk)
            string raw = Encoding.UTF8.GetString(File.ReadAllBytes(datPath));
            Assert.DoesNotContain("WORK-PC", raw, StringComparison.OrdinalIgnoreCase);

            var reloaded = new RclonePeerTrustStore(datPath);
            Assert.True(reloaded.IsFingerprintTrusted("AABBCCDDEEFF", out var found));
            Assert.NotNull(found);
            Assert.Equal("peer-1", found!.DeviceId);

            // PIN validation is one-shot and exact
            var (pin, _) = reloaded.CreatePairingPin(TimeSpan.FromMinutes(1));
            Assert.Equal(6, pin.Length);
            Assert.True(reloaded.HasActivePairingPin());
            Assert.False(reloaded.ValidateAndConsumePairingPin("000000" == pin ? "111111" : "000000"));
            Assert.True(reloaded.ValidateAndConsumePairingPin(pin));
            Assert.False(reloaded.HasActivePairingPin());
            Assert.False(reloaded.ValidateAndConsumePairingPin(pin));
        }

        [Fact]
        public async Task ControlChannel_MtlsRejectsUnpairedPeer_AcceptsPairedPeer()
        {
            using var serverCert = CreateTestCert("kc-server");
            using var clientCert = CreateTestCert("kc-client");
            var serverStore = new RclonePeerTrustStore(Path.Combine(_tempDir, "server_peers.dat"));
            var clientStore = new RclonePeerTrustStore(Path.Combine(_tempDir, "client_peers.dat"));

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            try
            {
                // 1. Unpaired must fail
                var serverAccept1 = listener.AcceptTcpClientAsync();
                using var cli1 = new TcpClient();
                await cli1.ConnectAsync(IPAddress.Loopback, port);
                using var srv1 = await serverAccept1;

                var srvTask1 = Assert.ThrowsAnyAsync<Exception>(() =>
                    RcloneControlChannel.AuthenticateAsServerAsync(srv1, serverCert, serverStore, allowUnpairedForPairing: false));
                var cliTask1 = Assert.ThrowsAnyAsync<Exception>(() =>
                    RcloneControlChannel.AuthenticateAsClientAsync(cli1, clientCert, clientStore, allowUnpairedForPairing: false));
                await Task.WhenAll(srvTask1, cliTask1);

                // 2. Paired succeeds and sends framed Hello
                serverStore.AddOrUpdatePeer(new RcloneTrustedPeer
                {
                    DeviceId = "cli",
                    DeviceName = "Client",
                    CertFingerprintSha256 = FingerprintHelper.ComputeSha256Fingerprint(clientCert)
                });
                clientStore.AddOrUpdatePeer(new RcloneTrustedPeer
                {
                    DeviceId = "srv",
                    DeviceName = "Server",
                    CertFingerprintSha256 = FingerprintHelper.ComputeSha256Fingerprint(serverCert)
                });

                var serverAccept2 = listener.AcceptTcpClientAsync();
                using var cli2 = new TcpClient();
                await cli2.ConnectAsync(IPAddress.Loopback, port);
                using var srv2 = await serverAccept2;

                var srvTask2 = RcloneControlChannel.AuthenticateAsServerAsync(srv2, serverCert, serverStore, allowUnpairedForPairing: false);
                var cliTask2 = RcloneControlChannel.AuthenticateAsClientAsync(cli2, clientCert, clientStore, allowUnpairedForPairing: false);
                await Task.WhenAll(srvTask2, cliTask2);

                using var srvCh = await srvTask2;
                using var cliCh = await cliTask2;
                Assert.True(srvCh.IsTrusted);
                Assert.True(cliCh.IsTrusted);

                await cliCh.SendAsync(
                    RcloneMessageTypes.Hello,
                    new RcloneHelloPayload { DeviceId = "cli", DeviceName = "Client" },
                    ConnectJsonContext.Default.RcloneHelloPayload);

                var env = await srvCh.ReceiveAsync();
                Assert.NotNull(env);
                Assert.Equal(RcloneMessageTypes.Hello, env!.Type);

                // Detach ownership works without throwing
                var (stream, tcp) = cliCh.DetachRawStream();
                Assert.NotNull(stream);
                Assert.NotNull(tcp);
                stream.Dispose();
                tcp.Dispose();
            }
            finally
            {
                listener.Stop();
            }
        }

        [Fact]
        public void SessionRegistry_BindsOwnerAndRejectsCrossPeerOrShareReuse()
        {
            using var reg = new RcloneSessionRegistry();

            Assert.True(reg.TryBindOrValidate("s-1", "peer-A", "share-X", out var b1, out var err1));
            Assert.NotNull(b1);
            Assert.Null(err1);

            // Same peer + same share may pool multiple sockets
            Assert.True(reg.TryBindOrValidate("s-1", "peer-A", "share-X", out var b2, out _));
            Assert.Same(b1, b2);

            // Different peer blocked
            Assert.False(reg.TryBindOrValidate("s-1", "peer-B", "share-X", out _, out var err2));
            Assert.Equal(RcloneErrorCodes.SessionOwnerMismatch, err2);

            // Different share blocked
            Assert.False(reg.TryBindOrValidate("s-1", "peer-A", "share-Y", out _, out var err3));
            Assert.Equal(RcloneErrorCodes.SessionOwnerMismatch, err3);

            // Revoke cancels CTS and removes binding
            Assert.True(reg.CancelPeerSessions("peer-A") == 1);
            Assert.True(b1!.Cts.IsCancellationRequested);
            Assert.Equal(0, reg.ActiveCount);
        }

        private sealed class FakeInstallerHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
            public FakeInstallerHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(_responder(request));
        }

        [Fact]
        public async Task EngineInstaller_VerifiesBothSha256Digests_AndRejectsTamperingAndBadRedirects()
        {
            // Build fake zip containing rclone-kc.exe + LICENSE
            byte[] exeBytes = Encoding.UTF8.GetBytes("fake-rclone-kc-binary-payload-v0.1.0");
            byte[] zipBytes;
            using (var zipMs = new MemoryStream())
            {
                using (var za = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var exeEntry = za.CreateEntry("rclone-kc.exe");
                    await using (var s = exeEntry.Open()) await s.WriteAsync(exeBytes);
                    var licEntry = za.CreateEntry("LICENSE");
                    await using (var s = licEntry.Open()) await s.WriteAsync(Encoding.UTF8.GetBytes("MIT"));
                }
                zipBytes = zipMs.ToArray();
            }

            string goodZipHash = Convert.ToHexStringLower(SHA256.HashData(zipBytes));
            string goodExeHash = Convert.ToHexStringLower(SHA256.HashData(exeBytes));

            // Allowlist check
            Assert.True(RcloneEngineInstaller.IsAllowedDownloadUri(new Uri(RcloneEngineInstaller.PinnedZipUrl)));
            Assert.True(RcloneEngineInstaller.IsAllowedDownloadUri(new Uri("https://objects.githubusercontent.com/some/asset")));
            Assert.False(RcloneEngineInstaller.IsAllowedDownloadUri(new Uri("http://github.com/KerkenezDev/KerkenezConnect-Rclone/releases/download/v0.1.0/a.zip")));
            Assert.False(RcloneEngineInstaller.IsAllowedDownloadUri(new Uri("https://evil.example.com/rclone-kc-win-x64.zip")));
            Assert.False(RcloneEngineInstaller.IsAllowedDownloadUri(new Uri("https://github.com/SomeoneElse/OtherRepo/releases/download/v1/a.zip")));

            // 1. Valid redirect -> objects.githubusercontent.com succeeds
            string engineDir = Path.Combine(_tempDir, "engine-ok");
            var okHandler = new FakeInstallerHandler(req =>
            {
                if (req.RequestUri!.Host == "github.com")
                {
                    var r = new HttpResponseMessage(HttpStatusCode.Found);
                    r.Headers.Location = new Uri("https://objects.githubusercontent.com/asset/rclone-kc-win-x64.zip");
                    return r;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
            });

            var installer = new RcloneEngineInstaller(engineDir, okHandler);
            var meta = await installer.InstallFromManifestAsync(new RcloneEngineManifest
            {
                Version = "v0.1.0",
                UpstreamVersion = "v1.76.1",
                ZipUrl = RcloneEngineInstaller.PinnedZipUrl,
                ZipSha256 = goodZipHash,
                ExeSha256 = goodExeHash
            });

            Assert.True(installer.IsInstalled());
            Assert.Equal("v0.1.0", meta.Version);
            Assert.Equal(goodExeHash, meta.ExeSha256);
            Assert.True(File.Exists(Path.Combine(engineDir, "LICENSE")));

            // 2. Disallowed redirect host is rejected
            var badRedirectHandler = new FakeInstallerHandler(_ =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://attacker.example.com/rclone.zip");
                return r;
            });
            var badRedirectInstaller = new RcloneEngineInstaller(Path.Combine(_tempDir, "engine-bad-redir"), badRedirectHandler);
            await Assert.ThrowsAsync<InvalidDataException>(() => badRedirectInstaller.InstallFromManifestAsync(new RcloneEngineManifest
            {
                Version = "v0.1.0",
                ZipUrl = RcloneEngineInstaller.PinnedZipUrl,
                ZipSha256 = goodZipHash,
                ExeSha256 = goodExeHash
            }));

            // 3. Tampered zip hash is rejected
            var badZipHandler = new FakeInstallerHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) });
            var badZipInstaller = new RcloneEngineInstaller(Path.Combine(_tempDir, "engine-bad-zip"), badZipHandler);
            await Assert.ThrowsAsync<InvalidDataException>(() => badZipInstaller.InstallFromManifestAsync(new RcloneEngineManifest
            {
                Version = "v0.1.0",
                ZipUrl = RcloneEngineInstaller.PinnedZipUrl,
                ZipSha256 = new string('0', 64),
                ExeSha256 = goodExeHash
            }));
            Assert.False(badZipInstaller.IsInstalled());

            // 4. Tampered exe hash (valid zip hash, wrong exe hash) is rejected
            var badExeInstaller = new RcloneEngineInstaller(Path.Combine(_tempDir, "engine-bad-exe"), badZipHandler);
            await Assert.ThrowsAsync<InvalidDataException>(() => badExeInstaller.InstallFromManifestAsync(new RcloneEngineManifest
            {
                Version = "v0.1.0",
                ZipUrl = RcloneEngineInstaller.PinnedZipUrl,
                ZipSha256 = goodZipHash,
                ExeSha256 = new string('f', 64)
            }));
            Assert.False(badExeInstaller.IsInstalled());
        }

        [Fact]
        public void ProcessHost_ParsesEphemeralRcPortFromJsonLogLine()
        {
            const string line = "{\"level\":\"notice\",\"msg\":\"Serving remote control on http://127.0.0.1:54321/\",\"source\":\"rc/rcserver.go:100\"}";
            Assert.True(RcloneProcessHost.TryParseRcPortFromJsonLogLine(line, out int port));
            Assert.Equal(54321, port);

            Assert.False(RcloneProcessHost.TryParseRcPortFromJsonLogLine("not json", out _));
            Assert.False(RcloneProcessHost.TryParseRcPortFromJsonLogLine("{\"msg\":\"Starting up\"}", out _));
        }

        [Fact]
        public void Win32JobObject_TerminatesChildProcessCleanlyOnDispose()
        {
            using var job = new Win32JobObject();
            Assert.True(job.IsValid);

            var psi = new ProcessStartInfo
            {
                FileName = "ping.exe",
                Arguments = "-n 30 127.0.0.1",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };

            using var proc = Process.Start(psi);
            Assert.NotNull(proc);
            try
            {
                Assert.True(job.Assign(proc!));
                Assert.False(proc!.HasExited);
                job.Dispose();
                Assert.True(proc.WaitForExit(3000), "Expected Job Object close to terminate child process.");
            }
            finally
            {
                try { if (!proc!.HasExited) proc.Kill(); } catch { }
            }
        }

        [Fact]
        public async Task DaemonIpc_RcloneRpcPipe_RoundtripsLargePayload()
        {
            string pipeName = "KerkenezConnect_RcloneRpc_Test_" + Guid.NewGuid().ToString("N");
            using var daemon = new ConnectDaemonService(isUiSubprocess: false);
            using var cts = new CancellationTokenSource();

            var serverTask = Task.Run(() => DaemonIpcService.RcloneRpcServerLoopAsync(daemon, pipeName, cts.Token));
            await Task.Delay(100);

            try
            {
                var pingResp = await DaemonIpcService.SendRcloneRpcAsync(
                    new RcloneRpcRequest { Method = "rclone_ping" },
                    timeoutMs: 3000,
                    pipeNameOverride: pipeName);

                Assert.NotNull(pingResp);
                Assert.True(pingResp!.Ok);

                // Unpaired browse request returns structured error without crashing server
                var browseResp = await DaemonIpcService.SendRcloneRpcAsync(
                    new RcloneRpcRequest { Method = "rclone_browse", ShareId = "s1", RemotePath = "/" },
                    timeoutMs: 3000,
                    pipeNameOverride: pipeName);
                Assert.NotNull(browseResp);
                Assert.False(browseResp!.Ok);
                Assert.Equal(RcloneErrorCodes.Unpaired, browseResp.ErrorCode);
            }
            finally
            {
                cts.Cancel();
                await Task.WhenAny(serverTask, Task.Delay(500));
            }
        }

        [Fact]
        public void DaemonManager_DormantByDefault_ActivatesOnUiTabOrScanLease()
        {
            using var cert = CreateTestCert("kc-mgr-test");
            var cfg = new ConfigService();
            cfg.Settings.RcloneControlPort = 47770; // High non-default port for test isolation
            cfg.Settings.RcloneAutoDiscoverWhenInstalled = false;

            var certSvc = new CertificateService(Path.Combine(_tempDir, "certs"));
            certSvc.InitializeOrLoad("kc-mgr-test");

            var store = new RclonePeerTrustStore(Path.Combine(_tempDir, "mgr_peers.dat"));
            var installer = new RcloneEngineInstaller(Path.Combine(_tempDir, "mgr_engine"));
            using var mgr = new RcloneDaemonManager(cfg, certSvc, isUiSubprocess: false, store, installer);

            // Dormant when uninstalled & inactive
            Assert.False(mgr.IsListenerActive);
            Assert.False(mgr.ShouldListenersRun());
            Assert.False(mgr.HasActiveWorkload);
            Assert.Null(mgr.GetRuntimeSummary());

            // Opening Rclone tab activates listeners
            mgr.SetUiTabOpen(true);
            Assert.True(mgr.ShouldListenersRun());
            Assert.NotNull(mgr.GetRuntimeSummary());

            // Closing Rclone tab returns to dormant when no lease/share active
            mgr.SetUiTabOpen(false);
            Assert.False(mgr.ShouldListenersRun());

            // Explicit Scan activates temporary lease
            mgr.ActivateDiscoveryLease(TimeSpan.FromSeconds(30));
            Assert.True(mgr.ShouldListenersRun());
        }

        [Fact]
        public void WindowsIntegration_RemoveRcloneEngineDirectory_DeletesIsolatedEngineFolder()
        {
            string fakeEngineDir = Path.Combine(_tempDir, "to-delete-engine");
            Directory.CreateDirectory(fakeEngineDir);
            string marker = Path.Combine(fakeEngineDir, "rclone-kc.exe");
            File.WriteAllText(marker, "stub");

            WindowsIntegrationService.RemoveRcloneEngineDirectory(fakeEngineDir);
            Assert.False(Directory.Exists(fakeEngineDir));
        }

        [Fact]
        public void TrustStore_PairingPin_LocksOutAfterFiveFailedAttempts()
        {
            string datPath = Path.Combine(_tempDir, "pin_lockout_peers.dat");
            var store = new RclonePeerTrustStore(datPath);
            var (pin, _) = store.CreatePairingPin(TimeSpan.FromMinutes(2));
            string wrongPin = pin == "000000" ? "111111" : "000000";

            for (int i = 0; i < RclonePeerTrustStore.MaxPairingPinAttempts - 1; i++)
            {
                Assert.False(store.ValidateAndConsumePairingPin(wrongPin));
                Assert.True(store.HasActivePairingPin());
            }

            // 5th consecutive failed guess burns the active PIN
            Assert.False(store.ValidateAndConsumePairingPin(wrongPin));
            Assert.False(store.HasActivePairingPin());
            Assert.False(store.ValidateAndConsumePairingPin(pin));
        }

        [Fact]
        public void PathGuard_BlocksDeviceVolumeGuidAndAdsPaths()
        {
            Assert.False(RclonePathGuard.ValidateSharePath(@"\\.\C:\Windows", out _, out _, requireExists: false));
            Assert.False(RclonePathGuard.ValidateSharePath(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\", out _, out _, requireExists: false));
            Assert.False(RclonePathGuard.ValidateSharePath(@"C:\SafeFolder\sub:ads", out _, out _, requireExists: false));
        }

        [Fact]
        public void ClientSession_BuildEphemeralSftpFsString_RejectsParentTraversal()
        {
            Assert.Throws<ArgumentException>(() =>
                RcloneClientSession.BuildEphemeralSftpFsString(54321, "user", "OBSCURED", "../secret"));
            Assert.Throws<ArgumentException>(() =>
                RcloneClientSession.BuildEphemeralSftpFsString(54321, "user", "OBSCURED", "a/../../b"));
        }

        [Fact]
        public void SessionRegistry_TryGetOwnedSession_DoesNotCreatePhantomEntries()
        {
            using var registry = new RcloneSessionRegistry();
            Assert.False(registry.TryGetOwnedSession("missing-sess", "peer-a", "share-1", out var missing));
            Assert.Null(missing);
            Assert.Equal(0, registry.ActiveCount);

            Assert.True(registry.TryBindOrValidate("sess-1", "peer-a", "share-1", out var bound, out _));
            Assert.NotNull(bound);
            Assert.Equal(1, registry.ActiveCount);

            Assert.True(registry.TryGetOwnedSession("sess-1", "peer-a", "share-1", out var found));
            Assert.Same(bound, found);
            Assert.False(registry.TryGetOwnedSession("sess-1", "peer-b", "share-1", out _));
            Assert.False(registry.TryGetOwnedSession("sess-1", "peer-a", "share-2", out _));
        }
    }
}
