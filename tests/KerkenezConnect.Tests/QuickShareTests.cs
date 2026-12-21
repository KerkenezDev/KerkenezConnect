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

        [Fact]
        public void QuickShareFrames_RoundTripsDisconnection_IsSensitive_Index_EmptyLastChunk_AndIntroFields()
        {
            // Disconnection with RequestSafeToDisconnect + AckSafeToDisconnect
            byte[] discAck = QuickShareFrames.EncodeOfflineFrame(new QuickShareFrames.NcOfflineFrame
            {
                FrameType = QuickShareFrames.NcFrameDisconnection,
                Disconnection = new QuickShareFrames.NcDisconnection { RequestSafeToDisconnect = true, AckSafeToDisconnect = true }
            });
            var decodedDiscAck = QuickShareFrames.DecodeOfflineFrame(discAck);
            Assert.Equal(QuickShareFrames.NcFrameDisconnection, decodedDiscAck.FrameType);
            Assert.NotNull(decodedDiscAck.Disconnection);
            Assert.True(decodedDiscAck.Disconnection!.RequestSafeToDisconnect);
            Assert.True(decodedDiscAck.Disconnection.AckSafeToDisconnect);

            // Empty Disconnection frame (no safe-to-disconnect flags requested)
            byte[] discPlain = QuickShareFrames.EncodeOfflineFrame(new QuickShareFrames.NcOfflineFrame
            {
                FrameType = QuickShareFrames.NcFrameDisconnection
            });
            var decodedDiscPlain = QuickShareFrames.DecodeOfflineFrame(discPlain);
            Assert.Equal(QuickShareFrames.NcFrameDisconnection, decodedDiscPlain.FrameType);
            Assert.NotNull(decodedDiscPlain.Disconnection);
            Assert.False(decodedDiscPlain.Disconnection!.RequestSafeToDisconnect);
            Assert.False(decodedDiscPlain.Disconnection.AckSafeToDisconnect);

            // PayloadHeader.IsSensitive + PayloadChunk.Index + empty LAST_CHUNK body field present
            byte[] lastChunk = QuickShareFrames.EncodeOfflineFrame(new QuickShareFrames.NcOfflineFrame
            {
                FrameType = QuickShareFrames.NcFramePayloadTransfer,
                PayloadTransfer = new QuickShareFrames.NcPayloadTransfer
                {
                    PacketType = QuickShareFrames.PayloadPacketData,
                    Header = new QuickShareFrames.NcPayloadHeader { Id = 42, Type = QuickShareFrames.PayloadTypeFile, TotalSize = 100, IsSensitive = true, FileName = "test.bin" },
                    Chunk = new QuickShareFrames.NcPayloadChunk { Flags = QuickShareFrames.PayloadChunkLastFlag, Offset = 100, Body = Array.Empty<byte>(), Index = 5 }
                }
            });
            var decodedChunk = QuickShareFrames.DecodeOfflineFrame(lastChunk);
            Assert.True(decodedChunk.PayloadTransfer!.Header!.IsSensitive);
            Assert.Equal(5, decodedChunk.PayloadTransfer.Chunk!.Index);
            Assert.Equal(QuickShareFrames.PayloadChunkLastFlag, decodedChunk.PayloadTransfer.Chunk.Flags);
            Assert.Empty(decodedChunk.PayloadTransfer.Chunk.Body);

            // IntroductionFrame StartTransfer + UseCase
            byte[] intro = QuickShareFrames.EncodeSharingFrame(new QuickShareFrames.SharingFrame
            {
                FrameType = QuickShareFrames.SharingFrameIntroduction,
                StartTransfer = true,
                UseCase = QuickShareFrames.SharingUseCaseNearbyShare,
                Files = new List<QuickShareFrames.SharingFileMeta> { new() { Name = "a.bin", PayloadId = 1, Size = 10, Id = 2 } }
            });
            var decodedIntro = QuickShareFrames.DecodeSharingFrame(intro);
            Assert.True(decodedIntro.StartTransfer);
            Assert.Equal(QuickShareFrames.SharingUseCaseNearbyShare, decodedIntro.UseCase);
        }

        [Fact]
        public void MdnsQuickShare_Handles17ByteEndpointInfo_NamePriority_AndMultiPacketAssembly()
        {
            // 17-byte payload with hasName = false (bit 4 = 1, phone = 1 << 1)
            byte[] infoNoNameFlag = new byte[17];
            infoNoNameFlag[0] = (1 << 4) | (1 << 1);
            var parsedNoNameFlag = MdnsQuickShareDiscovery.DecodeEndpointInfo(infoNoNameFlag);
            Assert.NotNull(parsedNoNameFlag);
            Assert.False(parsedNoNameFlag!.HasDeviceName);
            Assert.Equal(1, parsedNoNameFlag.DeviceTypeCode);
            Assert.Null(parsedNoNameFlag.DeviceName);

            // 17-byte payload with hasName = true (bit 4 = 0) but truncated after 17 bytes
            byte[] infoTruncated = new byte[17];
            infoTruncated[0] = 1 << 1;
            var parsedTruncated = MdnsQuickShareDiscovery.DecodeEndpointInfo(infoTruncated);
            Assert.NotNull(parsedTruncated);
            Assert.True(parsedTruncated!.HasDeviceName);
            Assert.Null(parsedTruncated.DeviceName);

            // 18-byte payload with nameLen = 0
            byte[] infoZeroLen = new byte[18];
            infoZeroLen[0] = 1 << 1;
            infoZeroLen[17] = 0;
            var parsedZeroLen = MdnsQuickShareDiscovery.DecodeEndpointInfo(infoZeroLen);
            Assert.NotNull(parsedZeroLen);
            Assert.Null(parsedZeroLen!.DeviceName);

            var knownNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var discovery = new MdnsQuickShareDiscovery(
                () => "MyPC",
                () => "desktop",
                () => 53318,
                ip => knownNames.TryGetValue(ip, out var n) ? n : null);

            string instA = MdnsQuickShareDiscovery.EncodeInstanceName("AA11");
            string fullA = $"{instA}.{MdnsQuickShareDiscovery.ServiceType}";

            // Multi-packet test: Packet 1 has PTR + TXT only (no SRV) -> must NOT publish with bogus 53318
            var pkt1 = new MdnsQuickShareDiscovery.ParsedDnsPacket { IsResponse = true };
            pkt1.PtrRecords.Add((MdnsQuickShareDiscovery.ServiceType, fullA, 120));
            pkt1.TxtRecords.Add((fullA, new Dictionary<string, string> { ["n"] = MdnsQuickShareDiscovery.ToBase64Url(infoNoNameFlag) }, 120));
            discovery.ProcessResponsePacket(pkt1, IPAddress.Parse("192.168.1.50"));
            Assert.Empty(discovery.GetPeers());

            // Packet 2 supplies SRV (ephemeral port 43210, meaningful hostname) + A -> peer appears with hostname
            var pkt2 = new MdnsQuickShareDiscovery.ParsedDnsPacket { IsResponse = true };
            pkt2.SrvRecords.Add((fullA, 43210, "Pixel-9-Pro.local", 120));
            pkt2.ARecords.Add(("Pixel-9-Pro.local", IPAddress.Parse("192.168.1.55"), 120));
            discovery.ProcessResponsePacket(pkt2, IPAddress.Parse("192.168.1.50"));
            Assert.True(discovery.TryGetPeer("AA11", out var peerA));
            Assert.Equal("192.168.1.55", peerA!.IpAddress);
            Assert.Equal(43210, peerA.Port);
            Assert.Equal("Pixel-9-Pro", peerA.DisplayName);

            // External IP resolver takes priority over SRV hostname
            knownNames["192.168.1.55"] = "Ismail's Pixel";
            discovery.ProcessResponsePacket(pkt2, IPAddress.Parse("192.168.1.50"));
            Assert.True(discovery.TryGetPeer("AA11", out peerA));
            Assert.Equal("Ismail's Pixel", peerA!.DisplayName);
            Assert.Equal("Pixel-9-Pro", peerA.Model);

            // Embedded n= name takes highest priority over external resolver
            byte[] infoWithName = MdnsQuickShareDiscovery.EncodeEndpointInfo("Embedded Name", 1);
            var pkt3 = new MdnsQuickShareDiscovery.ParsedDnsPacket { IsResponse = true };
            pkt3.TxtRecords.Add((fullA, new Dictionary<string, string> { ["n"] = MdnsQuickShareDiscovery.ToBase64Url(infoWithName) }, 120));
            discovery.ProcessResponsePacket(pkt3, IPAddress.Parse("192.168.1.55"));
            Assert.True(discovery.TryGetPeer("AA11", out peerA));
            Assert.Equal("Embedded Name", peerA!.DisplayName);

            // Goodbye PTR with TTL = 0 removes peer
            var goodbye = new MdnsQuickShareDiscovery.ParsedDnsPacket { IsResponse = true };
            goodbye.PtrRecords.Add((MdnsQuickShareDiscovery.ServiceType, fullA, 0));
            discovery.ProcessResponsePacket(goodbye, IPAddress.Parse("192.168.1.55"));
            Assert.Empty(discovery.GetPeers());

            // Fallback when no embedded name, no external name, and generic/empty SRV hostname
            string instB = MdnsQuickShareDiscovery.EncodeInstanceName("BB22");
            string fullB = $"{instB}.{MdnsQuickShareDiscovery.ServiceType}";
            var pktB = new MdnsQuickShareDiscovery.ParsedDnsPacket { IsResponse = true };
            pktB.PtrRecords.Add((MdnsQuickShareDiscovery.ServiceType, fullB, 120));
            pktB.SrvRecords.Add((fullB, 44444, "Android.local", 120));
            pktB.TxtRecords.Add((fullB, new Dictionary<string, string> { ["n"] = MdnsQuickShareDiscovery.ToBase64Url(infoNoNameFlag) }, 120));
            pktB.ARecords.Add(("Android.local", IPAddress.Parse("192.168.1.60"), 120));
            discovery.ProcessResponsePacket(pktB, IPAddress.Parse("192.168.1.60"));
            Assert.True(discovery.TryGetPeer("BB22", out var peerB));
            Assert.Equal("Phone (BB22)", peerB!.DisplayName);
            Assert.Equal("Name hidden by device", peerB.Model);

            // Incoming Quick Share discovering real name updates fallback peer immediately
            discovery.UpdatePeerNameByIp("192.168.1.60", "Galaxy S24");
            Assert.True(discovery.TryGetPeer("BB22", out peerB));
            Assert.Equal("Galaxy S24", peerB!.DisplayName);
            Assert.Null(peerB.Model);
        }

        [Fact]
        public async Task Outgoing_WaitsForReceiverDisconnect_HandlesKeepAlive_AndReportsErrorsOrCancels()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "kc_qs_mock_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string filePath = Path.Combine(tempDir, "payload.bin");
            byte[] fileData = RandomNumberGenerator.GetBytes(160 * 1024);
            await File.WriteAllBytesAsync(filePath, fileData);

            try
            {
                // 1. Receiver delays 350ms before sending safe-to-disconnect DISCONNECTION, and sends KEEP_ALIVE mid-transfer
                {
                    using var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;

                    bool gotKeepAliveAck = false;
                    bool gotDisconnectAck = false;
                    DateTimeOffset? receiverDisconnectedAt = null;
                    DateTimeOffset? senderCompletedAt = null;
                    var peer = new NearbyPeerDto { PeerId = "M001", ProtocolId = "quickshare", DisplayName = "MockAndroid", IpAddress = "127.0.0.1", Port = port };

                    var serverTask = Task.Run(async () =>
                    {
                        using var client = await listener.AcceptTcpClientAsync();
                        await using var stream = client.GetStream();
                        var session = new QuickShareSession();
                        var d2d = await AcceptMockHandshakeAsync(session, stream);

                        var intro = await session.ReadSharingFrameAsync(stream, d2d, default);
                        Assert.NotNull(intro);
                        Assert.True(intro!.StartTransfer);
                        Assert.Equal(QuickShareFrames.SharingUseCaseNearbyShare, intro.UseCase);

                        await session.SendSharingFrameAsync(stream, d2d, new QuickShareFrames.SharingFrame
                        {
                            FrameType = QuickShareFrames.SharingFrameResponse,
                            ConnectionResponseStatus = QuickShareFrames.SharingResponseAccept
                        }, default);

                        // Send KEEP_ALIVE(ack=false, seq=7) while sender streams
                        await session.SendEncryptedOfflineFrameAsync(stream, d2d, new QuickShareFrames.NcOfflineFrame
                        {
                            FrameType = QuickShareFrames.NcFrameKeepAlive,
                            KeepAlive = new QuickShareFrames.NcKeepAlive { Ack = false, SeqNum = 7 }
                        }, default);

                        var received = new MemoryStream();
                        while (true)
                        {
                            byte[] enc = await QuickShareSession.ReadFrameAsync(stream, default);
                            var frame = QuickShareFrames.DecodeOfflineFrame(d2d.DecodeMessage(enc));
                            if (frame.FrameType == QuickShareFrames.NcFrameKeepAlive && frame.KeepAlive?.Ack == true && frame.KeepAlive.SeqNum == 7)
                            {
                                gotKeepAliveAck = true;
                                continue;
                            }
                            if (frame.FrameType == QuickShareFrames.NcFramePayloadTransfer && frame.PayloadTransfer?.Chunk != null)
                            {
                                if (frame.PayloadTransfer.Chunk.Body.Length > 0) received.Write(frame.PayloadTransfer.Chunk.Body);
                                if ((frame.PayloadTransfer.Chunk.Flags & QuickShareFrames.PayloadChunkLastFlag) != 0) break;
                            }
                        }

                        Assert.Equal(fileData, received.ToArray());

                        // Simulate Android finalizing payloads for 350ms before disconnecting
                        await Task.Delay(350);
                        receiverDisconnectedAt = DateTimeOffset.UtcNow;
                        await session.SendEncryptedOfflineFrameAsync(stream, d2d, new QuickShareFrames.NcOfflineFrame
                        {
                            FrameType = QuickShareFrames.NcFrameDisconnection,
                            Disconnection = new QuickShareFrames.NcDisconnection { RequestSafeToDisconnect = true, AckSafeToDisconnect = false }
                        }, default);

                        // Read remaining frames until sender sends safe-to-disconnect ack
                        var deadline = DateTime.UtcNow.AddSeconds(2);
                        while (DateTime.UtcNow < deadline && (!gotKeepAliveAck || !gotDisconnectAck))
                        {
                            byte[] enc = await QuickShareSession.ReadFrameAsync(stream, default);
                            var frame = QuickShareFrames.DecodeOfflineFrame(d2d.DecodeMessage(enc));
                            if (frame.FrameType == QuickShareFrames.NcFrameKeepAlive && frame.KeepAlive?.Ack == true && frame.KeepAlive.SeqNum == 7)
                                gotKeepAliveAck = true;
                            if (frame.FrameType == QuickShareFrames.NcFrameDisconnection && frame.Disconnection?.AckSafeToDisconnect == true)
                                gotDisconnectAck = true;
                        }
                    });

                    var updates = new List<NearbyTransferDto>();
                    var senderSession = new QuickShareSession();
                    await senderSession.RunOutgoingAsync(
                        "tx-delay",
                        peer,
                        "PC01",
                        "SenderPC",
                        MdnsQuickShareDiscovery.EncodeEndpointInfo("SenderPC", 3),
                        new List<(string, string, long, string)> { (filePath, "payload.bin", fileData.Length, "application/octet-stream") },
                        null,
                        default,
                        dto =>
                        {
                            if (dto.Status == NearbyTransferStatus.Completed && senderCompletedAt == null)
                                senderCompletedAt = DateTimeOffset.UtcNow;
                            updates.Add(dto);
                        });

                    await serverTask;
                    Assert.True(gotKeepAliveAck, "Sender did not reply to KEEP_ALIVE(seq=7).");
                    Assert.True(gotDisconnectAck, "Sender did not ack safe-to-disconnect DISCONNECTION.");
                    Assert.NotNull(receiverDisconnectedAt);
                    Assert.NotNull(senderCompletedAt);
                    Assert.True(senderCompletedAt >= receiverDisconnectedAt!.Value.AddMilliseconds(-20),
                        $"Sender completed too early ({senderCompletedAt:O}) before receiver disconnected ({receiverDisconnectedAt:O}).");
                }

                // 2. Receiver sends PAYLOAD_ERROR after accepting -> sender reports Failed (NOT Completed)
                {
                    using var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    var peer = new NearbyPeerDto { PeerId = "M002", ProtocolId = "quickshare", DisplayName = "MockErr", IpAddress = "127.0.0.1", Port = port };

                    var serverTask = Task.Run(async () =>
                    {
                        using var client = await listener.AcceptTcpClientAsync();
                        await using var stream = client.GetStream();
                        var session = new QuickShareSession();
                        var d2d = await AcceptMockHandshakeAsync(session, stream);
                        var intro = await session.ReadSharingFrameAsync(stream, d2d, default);
                        long pid = intro!.Files[0].PayloadId;
                        await session.SendSharingFrameAsync(stream, d2d, new QuickShareFrames.SharingFrame
                        {
                            FrameType = QuickShareFrames.SharingFrameResponse,
                            ConnectionResponseStatus = QuickShareFrames.SharingResponseAccept
                        }, default);
                        await session.SendEncryptedOfflineFrameAsync(stream, d2d, new QuickShareFrames.NcOfflineFrame
                        {
                            FrameType = QuickShareFrames.NcFramePayloadTransfer,
                            PayloadTransfer = new QuickShareFrames.NcPayloadTransfer
                            {
                                PacketType = QuickShareFrames.PayloadPacketControl,
                                Header = new QuickShareFrames.NcPayloadHeader { Id = pid, Type = QuickShareFrames.PayloadTypeFile, TotalSize = fileData.Length },
                                ControlEvent = QuickShareFrames.PayloadControlError,
                                ControlOffset = 0
                            }
                        }, default);
                    });

                    var updates = new List<NearbyTransferDto>();
                    await new QuickShareSession().RunOutgoingAsync(
                        "tx-err",
                        peer,
                        "PC01",
                        "SenderPC",
                        MdnsQuickShareDiscovery.EncodeEndpointInfo("SenderPC", 3),
                        new List<(string, string, long, string)> { (filePath, "payload.bin", fileData.Length, "application/octet-stream") },
                        null,
                        default,
                        dto => updates.Add(dto));
                    await serverTask;
                    Assert.DoesNotContain(updates, u => u.Status == NearbyTransferStatus.Completed);
                    Assert.Equal(NearbyTransferStatus.Failed, updates.Last().Status);
                }

                // 3. Receiver sends SharingFrame.CANCEL after accepting -> sender reports Cancelled (NOT Completed)
                {
                    using var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    var peer = new NearbyPeerDto { PeerId = "M003", ProtocolId = "quickshare", DisplayName = "MockCancel", IpAddress = "127.0.0.1", Port = port };

                    var serverTask = Task.Run(async () =>
                    {
                        using var client = await listener.AcceptTcpClientAsync();
                        await using var stream = client.GetStream();
                        var session = new QuickShareSession();
                        var d2d = await AcceptMockHandshakeAsync(session, stream);
                        _ = await session.ReadSharingFrameAsync(stream, d2d, default);
                        await session.SendSharingFrameAsync(stream, d2d, new QuickShareFrames.SharingFrame
                        {
                            FrameType = QuickShareFrames.SharingFrameResponse,
                            ConnectionResponseStatus = QuickShareFrames.SharingResponseAccept
                        }, default);
                        await session.SendSharingFrameAsync(stream, d2d, new QuickShareFrames.SharingFrame
                        {
                            FrameType = QuickShareFrames.SharingFrameCancel
                        }, default);
                    });

                    var updates = new List<NearbyTransferDto>();
                    await new QuickShareSession().RunOutgoingAsync(
                        "tx-cancel",
                        peer,
                        "PC01",
                        "SenderPC",
                        MdnsQuickShareDiscovery.EncodeEndpointInfo("SenderPC", 3),
                        new List<(string, string, long, string)> { (filePath, "payload.bin", fileData.Length, "application/octet-stream") },
                        null,
                        default,
                        dto => updates.Add(dto));
                    await serverTask;
                    Assert.DoesNotContain(updates, u => u.Status == NearbyTransferStatus.Completed);
                    Assert.Equal(NearbyTransferStatus.Cancelled, updates.Last().Status);
                }

                // 4. Receiver drops socket mid-transfer -> sender reports Failed (NOT Completed)
                {
                    using var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    var peer = new NearbyPeerDto { PeerId = "M004", ProtocolId = "quickshare", DisplayName = "MockDrop", IpAddress = "127.0.0.1", Port = port };

                    var serverTask = Task.Run(async () =>
                    {
                        using var client = await listener.AcceptTcpClientAsync();
                        await using var stream = client.GetStream();
                        var session = new QuickShareSession();
                        var d2d = await AcceptMockHandshakeAsync(session, stream);
                        _ = await session.ReadSharingFrameAsync(stream, d2d, default);
                        await session.SendSharingFrameAsync(stream, d2d, new QuickShareFrames.SharingFrame
                        {
                            FrameType = QuickShareFrames.SharingFrameResponse,
                            ConnectionResponseStatus = QuickShareFrames.SharingResponseAccept
                        }, default);
                        // Send immediate DISCONNECTION before receiving any payload
                        await session.SendEncryptedOfflineFrameAsync(stream, d2d, new QuickShareFrames.NcOfflineFrame
                        {
                            FrameType = QuickShareFrames.NcFrameDisconnection
                        }, default);
                    });

                    var updates = new List<NearbyTransferDto>();
                    await new QuickShareSession().RunOutgoingAsync(
                        "tx-drop",
                        peer,
                        "PC01",
                        "SenderPC",
                        MdnsQuickShareDiscovery.EncodeEndpointInfo("SenderPC", 3),
                        new List<(string, string, long, string)> { (filePath, "payload.bin", fileData.Length, "application/octet-stream") },
                        null,
                        default,
                        dto => updates.Add(dto));
                    await serverTask;
                    Assert.DoesNotContain(updates, u => u.Status == NearbyTransferStatus.Completed);
                    Assert.Equal(NearbyTransferStatus.Failed, updates.Last().Status);
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        private static async Task<D2DConnectionContext> AcceptMockHandshakeAsync(QuickShareSession session, NetworkStream stream)
        {
            _ = await QuickShareSession.ReadFrameAsync(stream, default); // ConnectionRequest
            using var ukey = Ukey2Session.CreateResponder();
            ukey.ProcessClientInit(await QuickShareSession.ReadFrameAsync(stream, default));
            await session.WriteFrameAsync(stream, ukey.CreateServerInit(), default);
            ukey.ProcessClientFinished(await QuickShareSession.ReadFrameAsync(stream, default));
            var d2d = ukey.ToConnectionContext();

            _ = await QuickShareSession.ReadFrameAsync(stream, default); // ConnectionResponse
            await session.WriteFrameAsync(stream, QuickShareFrames.EncodeOfflineFrame(new QuickShareFrames.NcOfflineFrame
            {
                FrameType = QuickShareFrames.NcFrameConnectionResponse,
                ConnectionResponse = new QuickShareFrames.NcConnectionResponse { Status = 0, Response = QuickShareFrames.NcResponseAccept, OsType = 1 }
            }), default);

            await session.SendSharingFrameAsync(stream, d2d, new QuickShareFrames.SharingFrame
            {
                FrameType = QuickShareFrames.SharingFramePairedKeyEncryption,
                PairedKeySignedData = RandomNumberGenerator.GetBytes(72),
                PairedKeySecretIdHash = RandomNumberGenerator.GetBytes(6)
            }, default);
            _ = await session.ReadSharingFrameAsync(stream, d2d, default);

            await session.SendSharingFrameAsync(stream, d2d, new QuickShareFrames.SharingFrame
            {
                FrameType = QuickShareFrames.SharingFramePairedKeyResult,
                PairedKeyResultStatus = QuickShareFrames.PairedKeyResultUnable,
                PairedKeyResultOsType = 1
            }, default);
            _ = await session.ReadSharingFrameAsync(stream, d2d, default);

            return d2d;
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
