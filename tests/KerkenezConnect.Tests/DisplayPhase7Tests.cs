using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;
using KerkenezConnect.Services.Display;
using KerkenezConnect.Services.Display.Protocol;
using KerkenezConnect.Services.Display.Session;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class DisplayPhase7Tests
    {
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

        private static byte[] MakeFragment(VideoPacketType type, VideoPacketFlags flags, ushort idx, ushort count, uint seq, long ts, byte[] chunk)
        {
            byte[] buf = new byte[DisplayProtocolCodec.UdpVideoHeaderSize + chunk.Length];
            DisplayProtocolCodec.WriteUdpFragmentHeader(buf.AsSpan(0, DisplayProtocolCodec.UdpVideoHeaderSize), type, flags, idx, count, seq, ts);
            Buffer.BlockCopy(chunk, 0, buf, DisplayProtocolCodec.UdpVideoHeaderSize, chunk.Length);
            return buf;
        }

        [Fact]
        public void UdpHello_Roundtrip()
        {
            byte[] pkt = DisplayProtocolCodec.BuildUdpHelloPacket("tok_abc123");
            Assert.True(DisplayProtocolCodec.TryParseUdpHelloToken(pkt, out string token));
            Assert.Equal("tok_abc123", token);
            Assert.False(DisplayProtocolCodec.TryParseUdpHelloToken(new byte[] { 1, 2, 3, 4 }, out _));
        }

        [Fact]
        public void UdpReassembler_SingleMultiOutOfOrderAndLoss()
        {
            var r = new UdpVideoReassembler();

            // 1. Single fragment packet
            byte[] small = new byte[120];
            RandomNumberGenerator.Fill(small);
            var d0 = MakeFragment(VideoPacketType.VideoFrame, VideoPacketFlags.Keyframe | VideoPacketFlags.Hevc, 0, 1, 1, 1000L, small);
            Assert.True(r.ProcessDatagram(d0, out var out0, out bool loss0));
            Assert.False(loss0);
            Assert.Equal(small, out0.Payload);
            Assert.True(out0.Flags.HasFlag(VideoPacketFlags.Keyframe));

            // 2. Multi-fragment (> 4 KB) delivered out of order
            byte[] big = new byte[4500];
            RandomNumberGenerator.Fill(big);
            int max = DisplayProtocolCodec.UdpMaxFragmentPayload;
            int count = (big.Length + max - 1) / max;
            var frags = new List<byte[]>();
            for (int i = 0; i < count; i++)
            {
                int off = i * max;
                int len = Math.Min(max, big.Length - off);
                byte[] chunk = new byte[len];
                Buffer.BlockCopy(big, off, chunk, 0, len);
                frags.Add(MakeFragment(VideoPacketType.VideoFrame, VideoPacketFlags.Hevc, (ushort)i, (ushort)count, 2, 2000L, chunk));
            }

            // Deliver reverse order: 3, 1, 2, 0
            Assert.False(r.ProcessDatagram(frags[count - 1], out _, out bool lA));
            Assert.False(lA);
            for (int i = 1; i < count - 1; i++)
            {
                Assert.False(r.ProcessDatagram(frags[i], out _, out bool lMid));
                Assert.False(lMid);
            }
            Assert.True(r.ProcessDatagram(frags[0], out var outBig, out bool lDone));
            Assert.False(lDone);
            Assert.Equal(big, outBig.Payload);

            // 3. Missing fragment triggers loss detection when newer frame arrives
            Assert.False(r.ProcessDatagram(MakeFragment(VideoPacketType.VideoFrame, VideoPacketFlags.Hevc, 0, 3, 3, 3000L, new byte[100]), out _, out bool l3));
            Assert.False(l3);
            Assert.True(r.ProcessDatagram(MakeFragment(VideoPacketType.VideoFrame, VideoPacketFlags.Hevc, 0, 1, 4, 4000L, new byte[50]), out var out4, out bool l4));
            Assert.True(l4);
            Assert.Equal(50, out4.Payload.Length);
        }

        [Fact]
        public void AdaptiveBitrateController_StepsDownAndRecovers()
        {
            var abr = new AdaptiveBitrateController(targetBitrateKbps: 20000, minBitrateKbps: 4000, enabled: true);
            long t = 10_000;

            // High RTT drops by 20%
            int r1 = abr.Evaluate(rttMs: 60.0, droppedDelta: 0, nowTickMs: t, out bool c1);
            Assert.True(c1);
            Assert.Equal(16000, r1);

            // Cooldown suppresses immediate second drop
            int r2 = abr.Evaluate(rttMs: 80.0, droppedDelta: 1, nowTickMs: t + 500, out bool c2);
            Assert.False(c2);
            Assert.Equal(16000, r2);

            // Drop after cooldown succeeds
            int r3 = abr.Evaluate(rttMs: 12.0, droppedDelta: 2, nowTickMs: t + 2000, out bool c3);
            Assert.True(c3);
            Assert.Equal(12800, r3);

            // Clean streak of 3 ticks after cooldown steps up 10%
            t += 5500;
            abr.Evaluate(rttMs: 10.0, droppedDelta: 0, nowTickMs: t, out bool u1);
            Assert.False(u1);
            abr.Evaluate(rttMs: 10.0, droppedDelta: 0, nowTickMs: t + 1000, out bool u2);
            Assert.False(u2);
            int rUp = abr.Evaluate(rttMs: 10.0, droppedDelta: 0, nowTickMs: t + 2000, out bool u3);
            Assert.True(u3);
            Assert.True(rUp > 12800 && rUp <= 20000);

            // Disabled controller (USB) never changes
            var usb = new AdaptiveBitrateController(targetBitrateKbps: 40000, enabled: false);
            Assert.Equal(40000, usb.Evaluate(rttMs: 200.0, droppedDelta: 10, nowTickMs: 99_999, out bool uc));
            Assert.False(uc);
        }

        [Theory]
        [InlineData("lan", true, true, "udp")]
        [InlineData("lan", true, false, "tcp")]
        [InlineData("usb", true, true, "tcp")]
        [InlineData("lan", false, true, "tcp")]
        public async Task NegotiatePreLaunch_SelectsExpectedVideoTransport(
            string transport,
            bool listenForMedia,
            bool peerAdvertisesUdp,
            string expectedVideoTransport)
        {
            using var pcCert = CreateTestCert("pc-test");
            using var androidCert = CreateTestCert("android-test");
            string tmpTrust = Path.Combine(Path.GetTempPath(), $"kc_p7_trust_{Guid.NewGuid():N}.dat");
            string tmpAndroidTrust = Path.Combine(Path.GetTempPath(), $"kc_p7_at_{Guid.NewGuid():N}.dat");
            try
            {
                var trust = new DisplayTrustStore(tmpTrust);
                trust.AddOrUpdateDevice(new DisplayTrustedDevice
                {
                    DeviceId = "tab-1",
                    DeviceName = "Test Tab",
                    DeviceModel = "TestModel",
                    CertFingerprintSha256 = DisplayTrustStore.NormalizeFingerprint(androidCert.GetCertHashString(HashAlgorithmName.SHA256))
                });
                var androidTrust = new DisplayTrustStore(tmpAndroidTrust);
                androidTrust.AddOrUpdateDevice(new DisplayTrustedDevice
                {
                    DeviceId = "pc-1",
                    DeviceName = "Test PC",
                    DeviceModel = "PC",
                    CertFingerprintSha256 = DisplayTrustStore.NormalizeFingerprint(pcCert.GetCertHashString(HashAlgorithmName.SHA256))
                });

                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;

                var serverTask = Task.Run(async () =>
                {
                    using var srvClient = await listener.AcceptTcpClientAsync();
                    using var srvCh = await DisplayControlChannel.AuthenticateAsServerAsync(srvClient, androidCert, androidTrust, allowUnpairedForPairing: false);
                    var hello = await srvCh.ReceiveAsync();
                    Assert.Equal(DisplayMessageTypes.Hello, hello!.Type);

                    await srvCh.SendAsync(DisplayMessageTypes.Capabilities, new DisplayCapabilitiesPayload
                    {
                        RequestedWidth = 2560,
                        RequestedHeight = 1600,
                        RequestedRefreshHz = 120,
                        SupportedRefreshRatesHz = new List<int> { 120, 60 },
                        PanelWidth = 2560,
                        PanelHeight = 1600,
                        SupportedCodecs = new List<string> { "hevc", "h264" },
                        SupportedVideoTransports = peerAdvertisesUdp ? new List<string> { "udp", "tcp" } : null
                    }, ConnectJsonContext.Default.DisplayCapabilitiesPayload, hello.SessionId);

                    var offerEnv = await srvCh.ReceiveAsync();
                    var offer = DisplayProtocolCodec.UnpackPayload(offerEnv!, ConnectJsonContext.Default.DisplaySessionOfferPayload)!;

                    await srvCh.SendAsync(DisplayMessageTypes.SessionReady, new DisplaySessionReadyPayload
                    {
                        SessionToken = offer.SessionToken,
                        Accepted = true,
                        VideoPort = offer.VideoPort,
                        InputPort = offer.InputPort,
                        VideoTransport = offer.VideoTransport
                    }, ConnectJsonContext.Default.DisplaySessionReadyPayload, offerEnv!.SessionId);
                });

                using var cli = new TcpClient();
                await cli.ConnectAsync(IPAddress.Loopback, port);
                using var cliCh = await DisplayControlChannel.AuthenticateAsClientAsync(cli, pcCert, trust, allowUnpairedForPairing: false);
                var settings = new AppSettings { DeviceId = "pc-1", DeviceName = "Test PC" };
                var res = await DisplayDaemonManager.NegotiatePreLaunchAsync(cliCh, transport, settings, null, listenForMedia, null, null, CancellationToken.None);
                await serverTask;

                Assert.True(res.Ok);
                Assert.NotNull(res.Session);
                Assert.Equal(expectedVideoTransport, res.Session!.VideoTransport);
            }
            finally
            {
                try { File.Delete(tmpTrust); } catch { }
                try { File.Delete(tmpAndroidTrust); } catch { }
            }
        }
    }
}
