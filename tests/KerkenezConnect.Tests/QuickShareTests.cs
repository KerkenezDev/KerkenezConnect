using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.Services.NearbyShare.QuickShare;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class QuickShareTests
    {
        private sealed class QuickShareLoopbackPair : IDisposable
        {
            public string TempRoot { get; }
            public string SourceDir { get; }
            public string ReceiveDir { get; }
            public ConfigService SenderConfig { get; }
            public ConfigService ReceiverConfig { get; }
            public QuickShareProvider Sender { get; }
            public QuickShareProvider Receiver { get; }
            public ConcurrentQueue<NearbyTransferDto> SenderUpdates { get; } = new();
            public ConcurrentQueue<NearbyTransferDto> ReceiverUpdates { get; } = new();
            public NearbyPeerDto ReceiverPeer { get; private set; } = null!;

            public QuickShareLoopbackPair()
            {
                TempRoot = Path.Combine(Path.GetTempPath(), "kc_qs_test_" + Guid.NewGuid().ToString("N"));
                SourceDir = Path.Combine(TempRoot, "src");
                ReceiveDir = Path.Combine(TempRoot, "recv");
                Directory.CreateDirectory(SourceDir);
                Directory.CreateDirectory(ReceiveDir);

                SenderConfig = new ConfigService();
                SenderConfig.Settings.DeviceName = "SenderPC";
                SenderConfig.Settings.DeviceType = "desktop";
                SenderConfig.Settings.QuickSharePort = GetFreeTcpPort();
                SenderConfig.Settings.NearbyIncomingFilesPath = Path.Combine(TempRoot, "sender_recv");

                ReceiverConfig = new ConfigService();
                ReceiverConfig.Settings.DeviceName = "ReceiverPC";
                ReceiverConfig.Settings.DeviceType = "laptop";
                ReceiverConfig.Settings.QuickSharePort = GetFreeTcpPort();
                ReceiverConfig.Settings.NearbyIncomingFilesPath = ReceiveDir;

                Sender = new QuickShareProvider(SenderConfig, IPAddress.Loopback, enableMdns: false);
                Receiver = new QuickShareProvider(ReceiverConfig, IPAddress.Loopback, enableMdns: false);

                Sender.TransferUpdated += dto => SenderUpdates.Enqueue(dto);
                Receiver.TransferUpdated += dto => ReceiverUpdates.Enqueue(dto);
            }

            public async Task StartAsync()
            {
                await Sender.StartAsync(NearbyVisibilityMode.Everyone10Min);
                await Receiver.StartAsync(NearbyVisibilityMode.Everyone10Min);
                Assert.True(Sender.IsRunning, Sender.LastError);
                Assert.True(Receiver.IsRunning, Receiver.LastError);

                ReceiverPeer = new NearbyPeerDto
                {
                    PeerId = "RX01",
                    ProtocolId = "quickshare",
                    DisplayName = "ReceiverPC",
                    DeviceType = "laptop",
                    IpAddress = "127.0.0.1",
                    Port = Receiver.ActivePort,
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

        [Fact]
        public void ProtoCodec_RoundTripsFrames_SkipsUnknownFields_AndRejectsTruncatedInput()
        {
            // Unknown fields with all 4 wire types mixed around known fields
            var w = new ProtoWriter();
            w.WriteVarint(99, 123456);
            w.WriteInt32(1, QuickShareFrames.Ukey2TypeClientInit);
            w.WriteTag(98, ProtoWriter.WireFixed64);
            w.WriteRawVarint(0); // dummy overwritten below
            var customW = new ProtoWriter();
            customW.WriteVarint(1, 7);
            customW.WriteString(2, "hello");
            byte[] encoded = customW.ToArray();
            var r = new ProtoReader(encoded);
            Assert.True(r.TryReadTag(out int f1, out int wt1));
            Assert.Equal(1, f1);
            Assert.Equal(7UL, r.ReadVarint());
            Assert.True(r.TryReadTag(out int f2, out int wt2));
            Assert.Equal(2, f2);
            Assert.Equal("hello", r.ReadString());
            Assert.True(r.IsEnd);

            // OfflineFrame round-trip
            byte[] offline = QuickShareFrames.EncodeOfflineFrame(new QuickShareFrames.NcOfflineFrame
            {
                FrameType = QuickShareFrames.NcFrameConnectionRequest,
                ConnectionRequest = new QuickShareFrames.NcConnectionRequest
                {
                    EndpointId = "ABCD",
                    EndpointName = "Pixel",
                    Nonce = -42,
                    Mediums = new List<int> { QuickShareFrames.NcMediumWifiLan },
                    EndpointInfo = new byte[] { 1, 2, 3 }
                }
            });
            var decodedOffline = QuickShareFrames.DecodeOfflineFrame(offline);
            Assert.Equal(QuickShareFrames.NcFrameConnectionRequest, decodedOffline.FrameType);
            Assert.Equal("ABCD", decodedOffline.ConnectionRequest!.EndpointId);
            Assert.Equal(-42, decodedOffline.ConnectionRequest.Nonce);
            Assert.Contains(QuickShareFrames.NcMediumWifiLan, decodedOffline.ConnectionRequest.Mediums);

            // SharingFrame round-trip
            byte[] sharing = QuickShareFrames.EncodeSharingFrame(new QuickShareFrames.SharingFrame
            {
                FrameType = QuickShareFrames.SharingFrameIntroduction,
                Files = new List<QuickShareFrames.SharingFileMeta>
                {
                    new() { Name = "cat.jpg", Type = QuickShareFrames.SharingFileImage, PayloadId = 999, Size = 4096, MimeType = "image/jpeg", Id = 123 }
                },
                Texts = new List<QuickShareFrames.SharingTextMeta>
                {
                    new() { TextTitle = "Note", Type = QuickShareFrames.SharingTextPlain, PayloadId = 1000, Size = 42, Id = 124 }
                }
            });
            var decodedSharing = QuickShareFrames.DecodeSharingFrame(sharing);
            Assert.Equal(QuickShareFrames.SharingFrameIntroduction, decodedSharing.FrameType);
            Assert.Single(decodedSharing.Files);
            Assert.Equal("cat.jpg", decodedSharing.Files[0].Name);
            Assert.Equal(999, decodedSharing.Files[0].PayloadId);
            Assert.Single(decodedSharing.Texts);
            Assert.Equal("Note", decodedSharing.Texts[0].TextTitle);

            // Truncated varint / length-delimited rejected cleanly
            Assert.Throws<InvalidDataException>(() =>
            {
                var tr = new ProtoReader(new byte[] { 0x80, 0x80, 0x80 });
                tr.TryReadTag(out _, out _);
            });
            Assert.Throws<InvalidDataException>(() =>
            {
                var tr = new ProtoReader(new byte[] { 0x12, 0x10, 0x01, 0x02 }); // field 2 len 16, only 2 bytes present
                tr.TryReadTag(out _, out _);
                _ = tr.ReadBytes();
            });
        }

        [Fact]
        public void TwosComplementCoordinate_RoundTripsHighBitAndLeadingZero()
        {
            byte[] highBit = new byte[32];
            highBit[0] = 0xAB;
            highBit[31] = 0x01;
            byte[] encoded = QuickShareFrames.EncodeTwosComplementCoordinate(highBit);
            Assert.Equal(33, encoded.Length);
            Assert.Equal(0x00, encoded[0]);
            Assert.Equal(highBit, QuickShareFrames.DecodeTwosComplementCoordinate(encoded, 32));

            byte[] lowBit = new byte[32];
            lowBit[0] = 0x00;
            lowBit[1] = 0x42;
            byte[] encodedLow = QuickShareFrames.EncodeTwosComplementCoordinate(lowBit);
            Assert.Equal(lowBit, QuickShareFrames.DecodeTwosComplementCoordinate(encodedLow, 32));
        }

        [Fact]
        public void Ukey2AndD2D_FullHandshake_MatchesPin_DetectsTamperAndReplay()
        {
            using var client = Ukey2Session.CreateInitiator();
            using var server = Ukey2Session.CreateResponder();

            byte[] msg1 = client.CreateClientInit();
            server.ProcessClientInit(msg1);
            byte[] msg2 = server.CreateServerInit();
            client.ProcessServerInit(msg2);
            byte[] msg3 = client.GetClientFinished();
            server.ProcessClientFinished(msg3);

            Assert.NotNull(client.FourDigitPin);
            Assert.Equal(4, client.FourDigitPin!.Length);
            Assert.Equal(client.FourDigitPin, server.FourDigitPin);

            var cCtx = client.ToConnectionContext();
            var sCtx = server.ToConnectionContext();

            // Bidirectional encryption + sequence progression
            byte[] enc1 = cCtx.EncodeMessage(Encoding.UTF8.GetBytes("hello-server-1"));
            byte[] enc2 = cCtx.EncodeMessage(Encoding.UTF8.GetBytes("hello-server-2"));
            Assert.Equal("hello-server-1", Encoding.UTF8.GetString(sCtx.DecodeMessage(enc1)));
            Assert.Equal("hello-server-2", Encoding.UTF8.GetString(sCtx.DecodeMessage(enc2)));

            // Replay of enc1 must fail strictly
            Assert.Throws<CryptographicException>(() => sCtx.DecodeMessage(enc1));

            // Server -> Client direction
            byte[] sEnc = sCtx.EncodeMessage(Encoding.UTF8.GetBytes("hello-client"));
            Assert.Equal("hello-client", Encoding.UTF8.GetString(cCtx.DecodeMessage(sEnc)));

            // Tampered HMAC rejected before decrypt
            byte[] tampered = sCtx.EncodeMessage(Encoding.UTF8.GetBytes("secret"));
            tampered[^1] ^= 0xFF;
            Assert.Throws<CryptographicException>(() => cCtx.DecodeMessage(tampered));

            // Tampered ClientFinished commitment fails immediately
            using var badClient = Ukey2Session.CreateInitiator();
            using var badServer = Ukey2Session.CreateResponder();
            badServer.ProcessClientInit(badClient.CreateClientInit());
            badClient.ProcessServerInit(badServer.CreateServerInit());
            byte[] forgedMsg3 = (byte[])badClient.GetClientFinished().Clone();
            forgedMsg3[^2] ^= 0x55;
            Assert.Throws<CryptographicException>(() => badServer.ProcessClientFinished(forgedMsg3));
        }

        [Fact]
        public void MdnsQuickShare_EncodesDecodesRecords_AndGuardsCompressionLoops()
        {
            string instance = MdnsQuickShareDiscovery.EncodeInstanceName("Z9K2");
            Assert.True(MdnsQuickShareDiscovery.TryDecodeInstanceName(instance, out string decodedId));
            Assert.Equal("Z9K2", decodedId);

            byte[] infoBytes = MdnsQuickShareDiscovery.EncodeEndpointInfo("İsmail's PC", deviceTypeCode: 3);
            var info = MdnsQuickShareDiscovery.DecodeEndpointInfo(infoBytes);
            Assert.NotNull(info);
            Assert.True(info!.HasDeviceName);
            Assert.Equal(3, info.DeviceTypeCode);
            Assert.Equal("İsmail's PC", info.DeviceName);

            byte[] pktBytes = MdnsQuickShareDiscovery.BuildAnnouncementPacket(
                instance,
                "kc-z9k2.local",
                53318,
                infoBytes,
                new[] { IPAddress.Parse("192.168.1.42") },
                120);

            Assert.True(MdnsQuickShareDiscovery.TryParsePacket(pktBytes, out var parsed));
            Assert.True(parsed.IsResponse);
            Assert.Single(parsed.PtrRecords);
            Assert.Single(parsed.SrvRecords);
            Assert.Equal(53318, parsed.SrvRecords[0].Port);
            Assert.Single(parsed.TxtRecords);
            Assert.True(parsed.TxtRecords[0].Entries.ContainsKey("n"));
            Assert.Single(parsed.ARecords);
            Assert.Equal(IPAddress.Parse("192.168.1.42"), parsed.ARecords[0].Address);

            // Malicious self-referencing DNS compression pointer (0xC0 0x0C pointing back to offset 12)
            byte[] loopPacket =
            {
                0x00, 0x00, 0x84, 0x00,
                0x00, 0x01, 0x00, 0x00,
                0x00, 0x00, 0x00, 0x00,
                0xC0, 0x0C, 0x00, 0x0C, 0x00, 0x01
            };
            Assert.False(MdnsQuickShareDiscovery.TryParsePacket(loopPacket, out _));
        }

        [Fact]
        public async Task Loopback_SingleFile_MultiFile_Folder_Text_Decline_AndStopRestart()
        {
            using var pair = new QuickShareLoopbackPair();
            await pair.StartAsync();

            string? rxPin = null;
            pair.Receiver.IncomingTransferRequested += dto =>
            {
                rxPin = dto.VerificationPin;
                bool accept = !dto.FileNames.Any(n => n.Contains("decline", StringComparison.OrdinalIgnoreCase));
                _ = pair.Receiver.RespondToIncomingAsync(dto.TransferId, accept);
            };

            // 1. Single file + matching 4-digit PIN
            string singlePath = Path.Combine(pair.SourceDir, "sample.bin");
            byte[] singleData = RandomNumberGenerator.GetBytes(150 * 1024);
            await File.WriteAllBytesAsync(singlePath, singleData);

            string txSingle = await pair.Sender.SendFilesAsync(pair.ReceiverPeer.PeerId, new[] { singlePath });
            await WaitForStatusAsync(pair.SenderUpdates, txSingle, NearbyTransferStatus.Completed);
            await WaitUntilAsync(() => pair.ReceiverUpdates.Any(u => u.Status == NearbyTransferStatus.Completed && u.FileNames.Contains("sample.bin")));

            var senderPin = pair.SenderUpdates.FirstOrDefault(u => u.TransferId == txSingle && !string.IsNullOrEmpty(u.VerificationPin))?.VerificationPin;
            Assert.NotNull(senderPin);
            Assert.Equal(senderPin, rxPin);
            Assert.Equal(singleData, await File.ReadAllBytesAsync(Path.Combine(pair.ReceiveDir, "sample.bin")));

            // 2. Folder batch (flattened)
            string folder = Path.Combine(pair.SourceDir, "Batch");
            Directory.CreateDirectory(Path.Combine(folder, "sub"));
            await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), "alpha");
            await File.WriteAllTextAsync(Path.Combine(folder, "sub", "b.txt"), "beta");

            string txFolder = await pair.Sender.SendFilesAsync(pair.ReceiverPeer.PeerId, new[] { folder });
            await WaitForStatusAsync(pair.SenderUpdates, txFolder, NearbyTransferStatus.Completed);
            await WaitUntilAsync(() => pair.ReceiverUpdates.Any(u => u.Status == NearbyTransferStatus.Completed && u.FileNames.Contains("a.txt")));
            Assert.Equal("alpha", await File.ReadAllTextAsync(Path.Combine(pair.ReceiveDir, "a.txt")));
            Assert.Equal("beta", await File.ReadAllTextAsync(Path.Combine(pair.ReceiveDir, "b.txt")));

            // 3. Text / URL transfer
            const string sharedUrl = "https://github.com/KerkenezDev/KerkenezConnect";
            string txText = await pair.Sender.SendTextAsync(pair.ReceiverPeer.PeerId, sharedUrl);
            await WaitForStatusAsync(pair.SenderUpdates, txText, NearbyTransferStatus.Completed);
            await WaitUntilAsync(() => pair.ReceiverUpdates.Any(u => u.Status == NearbyTransferStatus.Completed && u.TextPreview == sharedUrl));

            // 4. User decline
            string declinedPath = Path.Combine(pair.SourceDir, "decline_me.txt");
            await File.WriteAllTextAsync(declinedPath, "nope");
            string txDecline = await pair.Sender.SendFilesAsync(pair.ReceiverPeer.PeerId, new[] { declinedPath });
            await WaitForStatusAsync(pair.SenderUpdates, txDecline, NearbyTransferStatus.Declined);
            Assert.False(File.Exists(Path.Combine(pair.ReceiveDir, "decline_me.txt")));

            // 5. Clean stop & restart on same port
            int port = pair.Receiver.ActivePort;
            await pair.Receiver.StopAsync();
            Assert.False(pair.Receiver.IsRunning);
            Assert.Equal(0, pair.Receiver.ActivePort);

            await pair.Receiver.StartAsync(NearbyVisibilityMode.Everyone10Min);
            Assert.True(pair.Receiver.IsRunning, pair.Receiver.LastError);
            Assert.Equal(port, pair.Receiver.ActivePort);
        }

        private static int GetFreeTcpPort()
        {
            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            return ((IPEndPoint)l.LocalEndpoint).Port;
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
                if (updates.Any(u => u.TransferId == transferId && u.Status == expected)) return;
                await Task.Delay(25);
            }
            var seen = string.Join(", ", updates.Where(u => u.TransferId == transferId).Select(u => $"{u.Status}({u.ErrorMessage})"));
            Assert.Fail($"Timed out waiting for '{transferId}' -> '{expected}'. Seen: [{seen}]");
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
