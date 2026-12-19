using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Cryptography;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.Services.NearbyShare.LocalSend;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class LocalSendTests
    {
        private sealed class LoopbackPair : IDisposable
        {
            public string TempRoot { get; }
            public string SourceDir { get; }
            public string ReceiveDir { get; }
            public ConfigService SenderConfig { get; }
            public ConfigService ReceiverConfig { get; }
            public CertificateService SenderCert { get; }
            public CertificateService ReceiverCert { get; }
            public LocalSendProvider Sender { get; }
            public LocalSendProvider Receiver { get; }
            public ConcurrentQueue<NearbyTransferDto> SenderUpdates { get; } = new();
            public ConcurrentQueue<NearbyTransferDto> ReceiverUpdates { get; } = new();
            public ConcurrentQueue<NearbyTransferDto> ReceiverIncoming { get; } = new();
            public NearbyPeerDto ReceiverPeer { get; private set; } = null!;

            public LoopbackPair(bool requirePin = false, string pin = "")
            {
                TempRoot = Path.Combine(Path.GetTempPath(), "kc_ls_test_" + Guid.NewGuid().ToString("N"));
                SourceDir = Path.Combine(TempRoot, "src");
                ReceiveDir = Path.Combine(TempRoot, "recv");
                Directory.CreateDirectory(SourceDir);
                Directory.CreateDirectory(ReceiveDir);

                SenderConfig = new ConfigService();
                SenderConfig.Settings.DeviceName = "SenderPC";
                SenderConfig.Settings.LocalSendAlias = "SenderPC";
                SenderConfig.Settings.LocalSendPort = GetFreeTcpPort();
                SenderConfig.Settings.NearbyIncomingFilesPath = Path.Combine(TempRoot, "sender_recv");

                ReceiverConfig = new ConfigService();
                ReceiverConfig.Settings.DeviceName = "ReceiverPC";
                ReceiverConfig.Settings.LocalSendAlias = "ReceiverPC";
                ReceiverConfig.Settings.LocalSendPort = GetFreeTcpPort();
                ReceiverConfig.Settings.NearbyIncomingFilesPath = ReceiveDir;
                ReceiverConfig.Settings.LocalSendRequirePin = requirePin;
                ReceiverConfig.Settings.LocalSendPin = pin;

                SenderCert = new CertificateService(Path.Combine(TempRoot, "cert_sender"));
                SenderCert.InitializeOrLoad("sender-test-id");
                ReceiverCert = new CertificateService(Path.Combine(TempRoot, "cert_receiver"));
                ReceiverCert.InitializeOrLoad("receiver-test-id");

                Sender = new LocalSendProvider(SenderConfig, SenderCert, IPAddress.Loopback, enableMulticast: false);
                Receiver = new LocalSendProvider(ReceiverConfig, ReceiverCert, IPAddress.Loopback, enableMulticast: false);

                Sender.TransferUpdated += dto => SenderUpdates.Enqueue(dto);
                Receiver.TransferUpdated += dto => ReceiverUpdates.Enqueue(dto);
                Receiver.IncomingTransferRequested += dto => ReceiverIncoming.Enqueue(dto);
            }

            public async Task StartAsync()
            {
                await Sender.StartAsync(NearbyVisibilityMode.AlwaysEveryone);
                await Receiver.StartAsync(NearbyVisibilityMode.AlwaysEveryone);
                Assert.True(Sender.IsRunning, Sender.LastError);
                Assert.True(Receiver.IsRunning, Receiver.LastError);

                ReceiverPeer = new NearbyPeerDto
                {
                    PeerId = FingerprintHelper.NormalizeFingerprint(ReceiverCert.CertificateSha256Fingerprint),
                    ProtocolId = "localsend",
                    DisplayName = "ReceiverPC",
                    DeviceType = "desktop",
                    IpAddress = "127.0.0.1",
                    Port = Receiver.ActivePort,
                    Fingerprint = FingerprintHelper.NormalizeFingerprint(ReceiverCert.CertificateSha256Fingerprint),
                    LastSeenUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    SupportsFolders = true
                };
                Sender.InjectPeerForTesting(ReceiverPeer);
            }

            public void Dispose()
            {
                Sender.Dispose();
                Receiver.Dispose();
                try { Directory.Delete(TempRoot, recursive: true); } catch { }
            }
        }

        [Theory]
        [InlineData("../evil.exe")]
        [InlineData("..\\evil.exe")]
        [InlineData(@"C:\Windows\foo.dll")]
        [InlineData(@"a\..\b.txt")]
        [InlineData("foo:bar")]
        [InlineData("/etc/passwd")]
        [InlineData(@"\\server\share\file.txt")]
        [InlineData("sub/../../escape.txt")]
        [InlineData("CON")]
        [InlineData("folder/aux.txt")]
        [InlineData("folder/trailing. ")]
        [InlineData("folder/trailing.")]
        [InlineData("")]
        [InlineData("a//b.txt")]
        public void PathHelper_RejectsUnsafeTraversalAndReservedPaths(string incomingName)
        {
            string root = Path.Combine(Path.GetTempPath(), "kc_safe_root");
            bool ok = LocalSendPathHelper.TryResolveSafeTargetPath(root, incomingName, out string resolved, out string? reason);
            Assert.False(ok, $"Expected unsafe path '{incomingName}' to be rejected, but resolved to '{resolved}'.");
            Assert.False(string.IsNullOrEmpty(reason));
        }

        [Fact]
        public void PathHelper_AcceptsValidRelativeFolderPaths()
        {
            string root = Path.Combine(Path.GetTempPath(), "kc_safe_root");
            bool ok = LocalSendPathHelper.TryResolveSafeTargetPath(root, "Photos/Vacation 2026/beach.jpg", out string resolved, out string? reason);
            Assert.True(ok, reason);
            Assert.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, resolved, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith(Path.Combine("Photos", "Vacation 2026", "beach.jpg"), resolved, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task Loopback_SingleFile_MultiFile_AndNestedFolder_TransferAccurately()
        {
            using var pair = new LoopbackPair();
            await pair.StartAsync();

            // Auto-accept incoming transfers on receiver
            pair.Receiver.IncomingTransferRequested += dto =>
            {
                _ = pair.Receiver.RespondToIncomingAsync(dto.TransferId, accept: true);
            };

            // 1. Single file
            string singlePath = Path.Combine(pair.SourceDir, "single.bin");
            byte[] singleData = RandomNumberGenerator.GetBytes(128 * 1024);
            await File.WriteAllBytesAsync(singlePath, singleData);

            string txSingle = await pair.Sender.SendFilesAsync(pair.ReceiverPeer.PeerId, new[] { singlePath });
            await WaitForStatusAsync(pair.SenderUpdates, txSingle, NearbyTransferStatus.Completed);

            string receivedSingle = Path.Combine(pair.ReceiveDir, "single.bin");
            Assert.True(File.Exists(receivedSingle));
            Assert.Equal(singleData, await File.ReadAllBytesAsync(receivedSingle));

            // 2. Multi-file
            string f1 = Path.Combine(pair.SourceDir, "one.txt");
            string f2 = Path.Combine(pair.SourceDir, "two.txt");
            await File.WriteAllTextAsync(f1, "alpha-content");
            await File.WriteAllTextAsync(f2, "beta-content");

            string txMulti = await pair.Sender.SendFilesAsync(pair.ReceiverPeer.PeerId, new[] { f1, f2 });
            await WaitForStatusAsync(pair.SenderUpdates, txMulti, NearbyTransferStatus.Completed);
            Assert.Equal("alpha-content", await File.ReadAllTextAsync(Path.Combine(pair.ReceiveDir, "one.txt")));
            Assert.Equal("beta-content", await File.ReadAllTextAsync(Path.Combine(pair.ReceiveDir, "two.txt")));

            // 3. Nested folder preserving structure
            string nestedRoot = Path.Combine(pair.SourceDir, "MyBundle");
            string nestedSub = Path.Combine(nestedRoot, "sub", "deep");
            Directory.CreateDirectory(nestedSub);
            await File.WriteAllTextAsync(Path.Combine(nestedRoot, "root.txt"), "root-file");
            await File.WriteAllTextAsync(Path.Combine(nestedSub, "leaf.txt"), "leaf-file");

            string txFolder = await pair.Sender.SendFilesAsync(pair.ReceiverPeer.PeerId, new[] { nestedRoot });
            await WaitForStatusAsync(pair.SenderUpdates, txFolder, NearbyTransferStatus.Completed);

            Assert.Equal("root-file", await File.ReadAllTextAsync(Path.Combine(pair.ReceiveDir, "MyBundle", "root.txt")));
            Assert.Equal("leaf-file", await File.ReadAllTextAsync(Path.Combine(pair.ReceiveDir, "MyBundle", "sub", "deep", "leaf.txt")));
            Assert.Empty(Directory.EnumerateFiles(pair.ReceiveDir, "*.part", SearchOption.AllDirectories));
        }

        [Fact]
        public async Task Loopback_PlainText_UsesNoContentAndPreservesPreview()
        {
            using var pair = new LoopbackPair();
            await pair.StartAsync();

            NearbyTransferDto? incoming = null;
            pair.Receiver.IncomingTransferRequested += dto =>
            {
                incoming = dto;
                _ = pair.Receiver.RespondToIncomingAsync(dto.TransferId, accept: true);
            };

            const string message = "https://github.com/KerkenezDev/KerkenezConnect";
            string txId = await pair.Sender.SendTextAsync(pair.ReceiverPeer.PeerId, message);
            await WaitForStatusAsync(pair.SenderUpdates, txId, NearbyTransferStatus.Completed);

            Assert.NotNull(incoming);
            Assert.Equal(message, incoming!.TextPreview);
            await WaitForStatusAsync(pair.ReceiverUpdates, incoming.TransferId, NearbyTransferStatus.Completed);
        }

        [Fact]
        public async Task Loopback_PinProtected_RejectsUnauthorizedThenSucceedsWithPin()
        {
            using var pair = new LoopbackPair(requirePin: true, pin: "4242");
            await pair.StartAsync();

            pair.Receiver.IncomingTransferRequested += dto =>
            {
                _ = pair.Receiver.RespondToIncomingAsync(dto.TransferId, accept: true);
            };

            string file = Path.Combine(pair.SourceDir, "secret.txt");
            await File.WriteAllTextAsync(file, "top-secret-payload");

            string txId = await pair.Sender.SendFilesAsync(pair.ReceiverPeer.PeerId, new[] { file });
            await WaitUntilAsync(() =>
                pair.SenderUpdates.Any(u => u.TransferId == txId && u.RequiresPinInput && u.Status == NearbyTransferStatus.PendingApproval));

            await pair.Sender.RespondToIncomingAsync(txId, accept: true, pin: "4242");
            await WaitForStatusAsync(pair.SenderUpdates, txId, NearbyTransferStatus.Completed);
            Assert.Equal("top-secret-payload", await File.ReadAllTextAsync(Path.Combine(pair.ReceiveDir, "secret.txt")));
        }

        [Fact]
        public async Task Loopback_UserDecline_ReturnsForbiddenAndWritesNoFile()
        {
            using var pair = new LoopbackPair();
            await pair.StartAsync();

            pair.Receiver.IncomingTransferRequested += dto =>
            {
                _ = pair.Receiver.RespondToIncomingAsync(dto.TransferId, accept: false);
            };

            string file = Path.Combine(pair.SourceDir, "declined.txt");
            await File.WriteAllTextAsync(file, "should-not-arrive");

            string txId = await pair.Sender.SendFilesAsync(pair.ReceiverPeer.PeerId, new[] { file });
            await WaitForStatusAsync(pair.SenderUpdates, txId, NearbyTransferStatus.Declined);
            Assert.False(File.Exists(Path.Combine(pair.ReceiveDir, "declined.txt")));
        }

        [Fact]
        public async Task Loopback_MidTransferCancel_CleansUpAllPartFiles()
        {
            using var pair = new LoopbackPair();
            await pair.StartAsync();

            pair.Receiver.IncomingTransferRequested += dto =>
            {
                _ = pair.Receiver.RespondToIncomingAsync(dto.TransferId, accept: true);
            };

            // Large enough file to stay in Transferring briefly
            string bigFile = Path.Combine(pair.SourceDir, "big.bin");
            await File.WriteAllBytesAsync(bigFile, RandomNumberGenerator.GetBytes(8 * 1024 * 1024));

            string txId = await pair.Sender.SendFilesAsync(pair.ReceiverPeer.PeerId, new[] { bigFile });
            await pair.Sender.CancelTransferAsync(txId);

            await WaitUntilAsync(() =>
                pair.SenderUpdates.Any(u => u.TransferId == txId &&
                    (u.Status == NearbyTransferStatus.Cancelled || u.Status == NearbyTransferStatus.Completed)));

            // Even if cancelled mid-stream, no .part files may ever remain
            await Task.Delay(150);
            Assert.Empty(Directory.EnumerateFiles(pair.ReceiveDir, "*.part", SearchOption.AllDirectories));
        }

        [Fact]
        public async Task StopAsync_ReleasesSocket_AndAllowsCleanRestartOnSamePort()
        {
            using var pair = new LoopbackPair();
            int port = pair.ReceiverConfig.Settings.LocalSendPort;
            await pair.Receiver.StartAsync(NearbyVisibilityMode.AlwaysEveryone);
            Assert.True(pair.Receiver.IsRunning);
            Assert.Equal(port, pair.Receiver.ActivePort);

            await pair.Receiver.StopAsync();
            Assert.False(pair.Receiver.IsRunning);
            Assert.Equal(0, pair.Receiver.ActivePort);
            Assert.Empty(pair.Receiver.GetPeers());

            // Must bind the exact same port immediately after StopAsync
            await pair.Receiver.StartAsync(NearbyVisibilityMode.AlwaysEveryone);
            Assert.True(pair.Receiver.IsRunning, pair.Receiver.LastError);
            Assert.Equal(port, pair.Receiver.ActivePort);
        }

        private static int GetFreeTcpPort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private static async Task WaitForStatusAsync(
            ConcurrentQueue<NearbyTransferDto> updates,
            string transferId,
            NearbyTransferStatus expected,
            int timeoutMs = 8000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (updates.Any(u => u.TransferId == transferId && u.Status == expected))
                {
                    return;
                }
                await Task.Delay(25);
            }

            var seen = string.Join(", ", updates.Where(u => u.TransferId == transferId).Select(u => $"{u.Status}({u.ErrorMessage})"));
            Assert.Fail($"Timed out waiting for transfer '{transferId}' to reach '{expected}'. Seen: [{seen}]");
        }

        private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 8000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (predicate()) return;
                await Task.Delay(25);
            }
            Assert.True(predicate(), "Timed out waiting for expected condition.");
        }
    }
}
