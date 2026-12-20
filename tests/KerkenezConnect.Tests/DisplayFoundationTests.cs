using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Cryptography;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.Services.Display;
using KerkenezConnect.Services.Display.Protocol;
using KerkenezConnect.Services.Display.Transport;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class DisplayFoundationTests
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

        [Fact]
        public void BinaryFraming_Kdv1AndKdi1_RoundtripZeroReflection()
        {
            // KDV1 Video header + CursorPos + CursorShape
            Span<byte> hdr = stackalloc byte[DisplayProtocolCodec.VideoHeaderSize];
            DisplayProtocolCodec.WriteVideoHeader(hdr, VideoPacketType.VideoFrame, VideoPacketFlags.Keyframe | VideoPacketFlags.Hevc, 42, 123456789L, 8192);
            Assert.True(DisplayProtocolCodec.TryReadVideoHeader(hdr, out var parsedHdr));
            Assert.Equal(VideoPacketType.VideoFrame, parsedHdr.Type);
            Assert.True(parsedHdr.Flags.HasFlag(VideoPacketFlags.Keyframe));
            Assert.True(parsedHdr.Flags.HasFlag(VideoPacketFlags.Hevc));
            Assert.Equal(42u, parsedHdr.Sequence);
            Assert.Equal(123456789L, parsedHdr.TimestampUs);
            Assert.Equal(8192, parsedHdr.PayloadLength);

            Span<byte> curPos = stackalloc byte[DisplayProtocolCodec.CursorPosPayloadSize];
            DisplayProtocolCodec.WriteCursorPosPayload(curPos, 1280, 800, true);
            Assert.True(DisplayProtocolCodec.TryReadCursorPosPayload(curPos, out int cx, out int cy, out bool vis));
            Assert.Equal(1280, cx);
            Assert.Equal(800, cy);
            Assert.True(vis);

            Span<byte> curShape = stackalloc byte[DisplayProtocolCodec.CursorShapeHeaderSize];
            DisplayProtocolCodec.WriteCursorShapeHeader(curShape, 32, 32, 4, 2, 1, 128);
            Assert.True(DisplayProtocolCodec.TryReadCursorShapeHeader(curShape, out ushort cw, out ushort ch, out ushort hx, out ushort hy, out byte st, out uint pitch));
            Assert.Equal((ushort)32, cw);
            Assert.Equal((ushort)32, ch);
            Assert.Equal((ushort)4, hx);
            Assert.Equal((ushort)2, hy);
            Assert.Equal((byte)1, st);
            Assert.Equal(128u, pitch);

            // KDI1 Pen packet (32 bytes)
            Span<byte> pkt = stackalloc byte[DisplayProtocolCodec.InputPacketSize];
            var pen = new PenInputPacket(7, 987654L, PenInputAction.Move, PenInputFlags.BarrelButton | PenInputFlags.EraserInverted, 32768, 16384, 750, -35, 22, 180);
            DisplayProtocolCodec.WritePenInputPacket(pkt, pen);
            Assert.True(DisplayProtocolCodec.TryReadInputPacket(pkt, out var pOut));
            Assert.Equal(InputPacketType.Pen, pOut.Type);
            Assert.Equal(pen.Sequence, pOut.Pen.Sequence);
            Assert.Equal(pen.Action, pOut.Pen.Action);
            Assert.Equal(pen.Flags, pOut.Pen.Flags);
            Assert.Equal(pen.NormX, pOut.Pen.NormX);
            Assert.Equal(pen.NormY, pOut.Pen.NormY);
            Assert.Equal(pen.Pressure, pOut.Pen.Pressure);
            Assert.Equal(pen.TiltX, pOut.Pen.TiltX);
            Assert.Equal(pen.TiltY, pOut.Pen.TiltY);
            Assert.Equal(pen.Rotation, pOut.Pen.Rotation);

            // KDI1 Touch packet
            var touch = new TouchInputPacket(12, 111222L, TouchInputAction.Down, 3, 2, 1, 50000, 60000, 12, 14, 512);
            DisplayProtocolCodec.WriteTouchInputPacket(pkt, touch);
            Assert.True(DisplayProtocolCodec.TryReadInputPacket(pkt, out var tOut));
            Assert.Equal(InputPacketType.Touch, tOut.Type);
            Assert.Equal((byte)3, tOut.Touch.PointerId);
            Assert.Equal((byte)2, tOut.Touch.ContactCount);
            Assert.Equal((ushort)50000, tOut.Touch.NormX);

            // KDI1 Key packet
            var key = new KeyInputPacket(15, 333444L, KeyInputAction.UnicodeChar, 0x01, 0x41, 'A');
            DisplayProtocolCodec.WriteKeyInputPacket(pkt, key);
            Assert.True(DisplayProtocolCodec.TryReadInputPacket(pkt, out var kOut));
            Assert.Equal(InputPacketType.Key, kOut.Type);
            Assert.Equal((uint)'A', kOut.Key.UnicodeChar);

            // KDI1 Scroll packet
            var scroll = new ScrollInputPacket(19, 555666L, -120, 240, 1000, 2000);
            DisplayProtocolCodec.WriteScrollInputPacket(pkt, scroll);
            Assert.True(DisplayProtocolCodec.TryReadInputPacket(pkt, out var sOut));
            Assert.Equal(InputPacketType.Scroll, sOut.Type);
            Assert.Equal((short)-120, sOut.Scroll.DeltaX);
            Assert.Equal((short)240, sOut.Scroll.DeltaY);
        }

        [Fact]
        public void TrustStore_DpapiPersistenceAndPinValidation()
        {
            string tmpFile = Path.Combine(Path.GetTempPath(), $"kc_disp_trust_{Guid.NewGuid():N}.dat");
            try
            {
                var store = new DisplayTrustStore(tmpFile);
                store.AddOrUpdateDevice(new DisplayTrustedDevice
                {
                    DeviceId = "dev-1",
                    DeviceName = "Test Display",
                    DeviceModel = "GenericModel",
                    CertFingerprintSha256 = "aa:bb:cc:dd",
                    LastKnownIp = "192.168.1.50",
                    ControlPort = 1760
                });

                // File must exist and be DPAPI-encrypted (not plaintext JSON)
                byte[] raw = File.ReadAllBytes(tmpFile);
                Assert.NotEmpty(raw);
                Assert.DoesNotContain("GenericModel", System.Text.Encoding.UTF8.GetString(raw));

                // Reload in fresh instance
                var reloaded = new DisplayTrustStore(tmpFile);
                Assert.True(reloaded.IsFingerprintTrusted("AABBCCDD", out var match));
                Assert.NotNull(match);
                Assert.Equal("dev-1", match!.DeviceId);
                Assert.False(reloaded.IsFingerprintTrusted("00112233", out _));

                // Options update persists
                Assert.True(reloaded.UpdateDeviceOptions("dev-1", "usb", true));
                var reloaded2 = new DisplayTrustStore(tmpFile);
                Assert.True(reloaded2.TryGetById("dev-1", out var d2));
                Assert.Equal("usb", d2!.PreferredTransport);
                Assert.True(d2.AutoLaunchOnUsb);

                // Pairing PIN one-time consumption
                var (pin, _) = reloaded2.CreatePairingPin(TimeSpan.FromMinutes(1));
                Assert.False(reloaded2.ValidateAndConsumePairingPin("000000" == pin ? "111111" : "000000"));
                Assert.True(reloaded2.ValidateAndConsumePairingPin(pin));
                Assert.False(reloaded2.ValidateAndConsumePairingPin(pin));
            }
            finally
            {
                try { File.Delete(tmpFile); } catch { }
            }
        }

        [Fact]
        public async Task TlsControlChannel_RejectsUnpairedClientCertificate()
        {
            string tmpTrust = Path.Combine(Path.GetTempPath(), $"kc_tls_trust_{Guid.NewGuid():N}.dat");
            using var serverCert = CreateTestCert("pc-host");
            using var rogueCert = CreateTestCert("rogue-client");
            var trustStore = new DisplayTrustStore(tmpTrust);

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            try
            {
                var serverTask = Task.Run(async () =>
                {
                    using var accepted = await listener.AcceptTcpClientAsync();
                    await Assert.ThrowsAnyAsync<Exception>(() =>
                        DisplayControlChannel.AuthenticateAsServerAsync(accepted, serverCert, trustStore, allowUnpairedForPairing: false));
                });

                using var clientTcp = new TcpClient();
                await clientTcp.ConnectAsync(IPAddress.Loopback, port);
                // Under TLS 1.3 on Schannel, AuthenticateAsClientAsync may return before the server's
                // bad_certificate alert arrives; either authentication OR the subsequent receive must fail.
                bool clientFailed = false;
                try
                {
                    using var ch = await DisplayControlChannel.AuthenticateAsClientAsync(clientTcp, rogueCert, trustStore, allowUnpairedForPairing: true);
                    var env = await ch.ReceiveAsync();
                    clientFailed = env == null;
                }
                catch
                {
                    clientFailed = true;
                }
                Assert.True(clientFailed);

                await serverTask;
            }
            finally
            {
                listener.Stop();
                try { File.Delete(tmpTrust); } catch { }
            }
        }

        [Fact]
        public async Task PreLaunchNegotiation_HappyPathAndFailurePathAbortBeforeVdd()
        {
            string tmpTrust = Path.Combine(Path.GetTempPath(), $"kc_neg_{Guid.NewGuid():N}.dat");
            using var pcCert = CreateTestCert("pc");
            using var androidCert = CreateTestCert("android");
            var pcTrust = new DisplayTrustStore(tmpTrust);
            pcTrust.AddOrUpdateDevice(new DisplayTrustedDevice
            {
                DeviceId = "tab-1",
                DeviceName = "Android Tablet",
                CertFingerprintSha256 = FingerprintHelper.ComputeSha256Fingerprint(androidCert)
            });

            string tmpAndroidTrust = Path.Combine(Path.GetTempPath(), $"kc_neg_a_{Guid.NewGuid():N}.dat");
            var androidTrust = new DisplayTrustStore(tmpAndroidTrust);
            androidTrust.AddOrUpdateDevice(new DisplayTrustedDevice
            {
                DeviceId = "pc-1",
                DeviceName = "Windows PC",
                CertFingerprintSha256 = FingerprintHelper.ComputeSha256Fingerprint(pcCert)
            });

            var settings = AppSettings.CreateDefault();

            // 1. Happy path
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            try
            {
                var androidTask = Task.Run(async () =>
                {
                    using var accepted = await listener.AcceptTcpClientAsync();
                    using var ch = await DisplayControlChannel.AuthenticateAsServerAsync(accepted, androidCert, androidTrust, false);
                    var hello = await ch.ReceiveAsync();
                    Assert.Equal(DisplayMessageTypes.Hello, hello!.Type);
                    await ch.SendAsync(DisplayMessageTypes.Capabilities, new DisplayCapabilitiesPayload
                    {
                        RequestedWidth = 2560,
                        RequestedHeight = 1600,
                        RequestedRefreshHz = 120,
                        SupportedRefreshRatesHz = new() { 48, 60, 96, 120 },
                        PanelWidth = 2560,
                        PanelHeight = 1600,
                        PanelDensityDpi = 340,
                        RecommendedScalePercent = 150,
                        SupportedCodecs = new() { "hevc", "h264" },
                        SupportsLowLatencyDecode = true,
                        VideoListenPort = 1761,
                        InputListenPort = 1762,
                        Digitizer = new DisplayDigitizerCapabilities { HasStylus = true, MaxPressure = 4096, SupportsTilt = true, SupportsHover = true, SupportsEraser = true, MaxTouchContacts = 10 }
                    }, ConnectJsonContext.Default.DisplayCapabilitiesPayload);

                    var offerEnv = await ch.ReceiveAsync();
                    Assert.Equal(DisplayMessageTypes.SessionOffer, offerEnv!.Type);
                    var offer = DisplayProtocolCodec.UnpackPayload(offerEnv, ConnectJsonContext.Default.DisplaySessionOfferPayload)!;
                    Assert.Equal(2560, offer.Width);
                    Assert.Equal(1600, offer.Height);
                    Assert.Equal(120, offer.RefreshHz);
                    Assert.Equal("hevc", offer.Codec);

                    await ch.SendAsync(DisplayMessageTypes.SessionReady, new DisplaySessionReadyPayload
                    {
                        SessionToken = offer.SessionToken,
                        Accepted = true,
                        VideoPort = 1761,
                        InputPort = 1762
                    }, ConnectJsonContext.Default.DisplaySessionReadyPayload);
                });

                using var clientTcp = new TcpClient();
                await clientTcp.ConnectAsync(IPAddress.Loopback, port);
                using var pcCh = await DisplayControlChannel.AuthenticateAsClientAsync(clientTcp, pcCert, pcTrust, false);
                var result = await DisplayDaemonManager.NegotiatePreLaunchAsync(pcCh, "lan", settings, null, listenForMedia: true, null, CancellationToken.None);
                await androidTask;

                Assert.True(result.Ok);
                Assert.NotNull(result.Session);
                Assert.Equal(2560, result.Session!.Width);
                Assert.Equal(1600, result.Session.Height);
                Assert.Equal(120, result.Session.RefreshHz);
                Assert.Equal(new[] { 96, 60, 48 }, result.Session.FallbackRefreshHz);

                // 2. Failure path: peer rejects / returns error -> VDD callback must NOT be invoked
                bool vddCalled = false;
                var failTask = Task.Run(async () =>
                {
                    using var accepted = await listener.AcceptTcpClientAsync();
                    using var ch = await DisplayControlChannel.AuthenticateAsServerAsync(accepted, androidCert, androidTrust, false);
                    _ = await ch.ReceiveAsync();
                    await ch.SendAsync(DisplayMessageTypes.Error, new DisplayErrorPayload
                    {
                        Code = DisplayErrorCodes.AppNotReady,
                        Message = "Screen locked on device."
                    }, ConnectJsonContext.Default.DisplayErrorPayload);
                });

                using var failTcp = new TcpClient();
                await failTcp.ConnectAsync(IPAddress.Loopback, port);
                using var failCh = await DisplayControlChannel.AuthenticateAsClientAsync(failTcp, pcCert, pcTrust, false);
                var failResult = await DisplayDaemonManager.NegotiatePreLaunchAsync(failCh, "lan", settings, null, listenForMedia: true, null, CancellationToken.None);
                await failTask;

                if (failResult.Ok) vddCalled = true;
                Assert.False(vddCalled);
                Assert.False(failResult.Ok);
                Assert.Equal(DisplayErrorCodes.AppNotReady, failResult.ErrorCode);
                Assert.Contains("Screen locked", failResult.ErrorMessage);
            }
            finally
            {
                listener.Stop();
                try { File.Delete(tmpTrust); } catch { }
                try { File.Delete(tmpAndroidTrust); } catch { }
            }
        }

        [Fact]
        public void RuntimeState_AndIpcCommand_SerializeViaSourceGenContext()
        {
            var state = new DaemonRuntimeState
            {
                DaemonPid = 1234,
                UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                DisplayDriverStatus = new DisplayDriverStatusDto
                {
                    IsInstalled = true,
                    DriverVersion = "26.12.3",
                    Architecture = "X64",
                    IsBrokerInstalled = true,
                    IsAdbAvailable = true,
                    InstallPath = @"C:\Users\Test\AppData\Local\Programs\Kerkenez\connect\VirtualDisplayDriver"
                },
                DisplayDevices = new()
                {
                    new DisplayDeviceDto { DeviceId = "d1", DeviceName = "Tablet", IsPaired = true, IsUsbReady = true }
                },
                DisplaySession = new DisplaySessionStateDto
                {
                    State = DisplaySessionPhase.Active,
                    Width = 2560,
                    Height = 1600,
                    RefreshHz = 120,
                    Codec = "hevc",
                    Fps = 119.4,
                    BitrateKbps = 24000,
                    RttMs = 3.2
                }
            };

            string json = JsonSerializer.Serialize(state, ConnectJsonContext.Default.DaemonRuntimeState);
            var round = JsonSerializer.Deserialize(json, ConnectJsonContext.Default.DaemonRuntimeState)!;
            Assert.True(round.DisplayDriverStatus!.IsInstalled);
            Assert.Equal("26.12.3", round.DisplayDriverStatus.DriverVersion);
            Assert.Single(round.DisplayDevices!);
            Assert.Equal(DisplaySessionPhase.Active, round.DisplaySession!.State);
            Assert.Equal(120, round.DisplaySession.RefreshHz);

            var cmd = new DaemonIpcCommand
            {
                Command = "display_connect",
                DeviceId = "d1",
                Transport = "usb",
                Flag = true
            };
            string cmdJson = JsonSerializer.Serialize(cmd, ConnectJsonContext.Default.DaemonIpcCommand);
            var cmdRound = JsonSerializer.Deserialize(cmdJson, ConnectJsonContext.Default.DaemonIpcCommand)!;
            Assert.Equal("display_connect", cmdRound.Command);
            Assert.Equal("usb", cmdRound.Transport);
            Assert.True(cmdRound.Flag);
        }

        [Fact]
        public void AdbClientProtocol_ParsesTrackedDeviceList()
        {
            var list = AdbClientProtocol.ParseDeviceList("R52T504D05A\tdevice\nemulator-5554\toffline\n");
            Assert.Equal(2, list.Count);
            Assert.Equal("R52T504D05A", list[0].Serial);
            Assert.Equal("device", list[0].State);
            Assert.Equal("offline", list[1].State);
        }

        [Fact]
        public void DisplayReversePortAndEndpointMetadata_SerializeCleanly()
        {
            Assert.Equal(1769, AdbClientProtocol.DisplayUsbReverseControlPort);
            Assert.NotEqual(1760, AdbClientProtocol.DisplayUsbReverseControlPort);

            var pair = new DisplayPairRequestPayload
            {
                DeviceId = "pc-1",
                DeviceName = "Workstation",
                LocalIp = "192.168.1.50",
                ControlPort = 1760,
                Transport = "usb"
            };
            string pairJson = JsonSerializer.Serialize(pair, ConnectJsonContext.Default.DisplayPairRequestPayload);
            var pairRound = JsonSerializer.Deserialize(pairJson, ConnectJsonContext.Default.DisplayPairRequestPayload)!;
            Assert.Equal("192.168.1.50", pairRound.LocalIp);
            Assert.Equal(1760, pairRound.ControlPort);

            var hello = new DisplayHelloPayload
            {
                DeviceId = "pc-1",
                LocalIp = "192.168.1.50",
                ControlPort = 1760,
                Transport = "usb"
            };
            string helloJson = JsonSerializer.Serialize(hello, ConnectJsonContext.Default.DisplayHelloPayload);
            var helloRound = JsonSerializer.Deserialize(helloJson, ConnectJsonContext.Default.DisplayHelloPayload)!;
            Assert.Equal("192.168.1.50", helloRound.LocalIp);
            Assert.Equal(1760, helloRound.ControlPort);
        }
    }
}
