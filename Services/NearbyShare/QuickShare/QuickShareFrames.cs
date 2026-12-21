using System;
using System.Collections.Generic;
using System.IO;

namespace KerkenezConnect.Services.NearbyShare.QuickShare
{
    /// <summary>
    /// Clean-room Protobuf wire schemas derived strictly from Google's Apache-2.0 repositories:
    ///   - google/ukey2 (ukey.proto, securemessage.proto, securegcm.proto, device_to_device_messages.proto)
    ///   - google/nearby (offline_wire_formats.proto, sharing/proto/wire_format.proto)
    /// </summary>
    internal static class QuickShareFrames
    {
        // ==================== UKEY2 / SecureMessage Constants ====================
        public const int Ukey2TypeAlert = 1;
        public const int Ukey2TypeClientInit = 2;
        public const int Ukey2TypeServerInit = 3;
        public const int Ukey2TypeClientFinish = 4;
        public const int Ukey2CipherP256Sha512 = 100;
        public const string Ukey2NextProtocol = "AES_256_CBC-HMAC_SHA256";

        public const int SigSchemeHmacSha256 = 1;
        public const int EncSchemeAes256Cbc = 2;
        public const int PublicKeyTypeEcP256 = 1;
        public const int GcmMetadataTypeD2DMessage = 13;

        // ==================== Nearby Connections Constants ====================
        public const int NcVersionV1 = 1;
        public const int NcFrameConnectionRequest = 1;
        public const int NcFrameConnectionResponse = 2;
        public const int NcFramePayloadTransfer = 3;
        public const int NcFrameBandwidthUpgrade = 4;
        public const int NcFrameKeepAlive = 5;
        public const int NcFrameDisconnection = 6;

        public const int NcMediumWifiLan = 5;
        public const int NcResponseAccept = 1;
        public const int NcResponseReject = 2;
        public const int OsTypeWindows = 3;

        public const int PayloadPacketData = 1;
        public const int PayloadPacketControl = 2;
        public const int PayloadPacketAck = 3;
        public const int PayloadTypeBytes = 1;
        public const int PayloadTypeFile = 2;
        public const int PayloadChunkLastFlag = 0x1;
        public const int PayloadControlError = 1;
        public const int PayloadControlCanceled = 2;

        // ==================== Quick Share / Nearby Sharing Constants ====================
        public const int SharingVersionV1 = 1;
        public const int SharingFrameIntroduction = 1;
        public const int SharingFrameResponse = 2;
        public const int SharingFramePairedKeyEncryption = 3;
        public const int SharingFramePairedKeyResult = 4;
        public const int SharingFrameCertificateInfo = 5;
        public const int SharingFrameCancel = 6;

        public const int SharingFileUnknown = 0;
        public const int SharingFileImage = 1;
        public const int SharingFileVideo = 2;
        public const int SharingFileAndroidApp = 3;
        public const int SharingFileAudio = 4;
        public const int SharingFileDocument = 5;

        public const int SharingTextUnknown = 0;
        public const int SharingTextPlain = 1;
        public const int SharingTextUrl = 2;

        public const int SharingUseCaseNearbyShare = 1;

        public const int SharingResponseAccept = 1;
        public const int SharingResponseReject = 2;
        public const int SharingResponseNotEnoughSpace = 3;
        public const int SharingResponseUnsupportedAttachmentType = 4;
        public const int SharingResponseTimedOut = 5;

        public const int PairedKeyResultUnknown = 0;
        public const int PairedKeyResultSuccess = 1;
        public const int PairedKeyResultFail = 2;
        public const int PairedKeyResultUnable = 3;

        // ==================== Signed Two's-Complement P-256 Coordinates ====================
        public static byte[] EncodeTwosComplementCoordinate(ReadOnlySpan<byte> unsignedBigEndian32)
        {
            if (unsignedBigEndian32.Length == 0)
            {
                throw new InvalidDataException("P-256 coordinate cannot be empty.");
            }

            if ((unsignedBigEndian32[0] & 0x80) != 0)
            {
                byte[] padded = new byte[unsignedBigEndian32.Length + 1];
                padded[0] = 0x00;
                unsignedBigEndian32.CopyTo(padded.AsSpan(1));
                return padded;
            }

            return unsignedBigEndian32.ToArray();
        }

        public static byte[] DecodeTwosComplementCoordinate(ReadOnlySpan<byte> encoded, int targetLength = 32)
        {
            int start = 0;
            while (start < encoded.Length && encoded[start] == 0x00)
            {
                start++;
            }

            int sigLen = encoded.Length - start;
            if (sigLen > targetLength)
            {
                throw new InvalidDataException($"P-256 coordinate exceeds {targetLength} significant bytes ({sigLen}).");
            }

            byte[] result = new byte[targetLength];
            encoded.Slice(start, sigLen).CopyTo(result.AsSpan(targetLength - sigLen));
            return result;
        }

        // ==================== UKEY2 Messages ====================
        public static byte[] EncodeUkey2Message(int messageType, ReadOnlySpan<byte> messageData)
        {
            var w = new ProtoWriter();
            w.WriteInt32(1, messageType);
            w.WriteBytes(2, messageData);
            return w.ToArray();
        }

        public static (int MessageType, ReadOnlyMemory<byte> MessageData) DecodeUkey2Message(ReadOnlyMemory<byte> bytes)
        {
            int type = 0;
            ReadOnlyMemory<byte> data = ReadOnlyMemory<byte>.Empty;
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int field, out int wire))
            {
                switch (field)
                {
                    case 1 when wire == ProtoWriter.WireVarint: type = r.ReadInt32(); break;
                    case 2 when wire == ProtoWriter.WireLengthDelimited: data = r.ReadBytes(); break;
                    default: r.SkipField(wire); break;
                }
            }
            return (type, data);
        }

        public static byte[] EncodeUkey2Alert(int alertType, string errorMessage)
        {
            var w = new ProtoWriter();
            w.WriteInt32(1, alertType);
            if (!string.IsNullOrEmpty(errorMessage))
            {
                w.WriteString(2, errorMessage);
            }
            return w.ToArray();
        }

        public static (int Type, string ErrorMessage) DecodeUkey2Alert(ReadOnlyMemory<byte> bytes)
        {
            int type = 0;
            string msg = string.Empty;
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int field, out int wire))
            {
                switch (field)
                {
                    case 1 when wire == ProtoWriter.WireVarint: type = r.ReadInt32(); break;
                    case 2 when wire == ProtoWriter.WireLengthDelimited: msg = r.ReadString(); break;
                    default: r.SkipField(wire); break;
                }
            }
            return (type, msg);
        }

        public static byte[] EncodeUkey2ClientInit(int version, ReadOnlySpan<byte> random32, int cipher, ReadOnlySpan<byte> commitment, string nextProtocol)
        {
            byte[] randCopy = random32.ToArray();
            byte[] commCopy = commitment.ToArray();
            var w = new ProtoWriter();
            w.WriteInt32(1, version);
            w.WriteBytes(2, randCopy);
            w.WriteMessage(3, c =>
            {
                c.WriteInt32(1, cipher);
                c.WriteBytes(2, commCopy);
            });
            w.WriteString(4, nextProtocol);
            return w.ToArray();
        }

        public sealed record DecodedClientInit(int Version, byte[] Random, Dictionary<int, byte[]> Commitments, string NextProtocol);

        public static DecodedClientInit DecodeUkey2ClientInit(ReadOnlyMemory<byte> bytes)
        {
            int version = 0;
            byte[] random = Array.Empty<byte>();
            var commitments = new Dictionary<int, byte[]>();
            string nextProtocol = string.Empty;

            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int field, out int wire))
            {
                switch (field)
                {
                    case 1 when wire == ProtoWriter.WireVarint: version = r.ReadInt32(); break;
                    case 2 when wire == ProtoWriter.WireLengthDelimited: random = r.ReadBytes().ToArray(); break;
                    case 3 when wire == ProtoWriter.WireLengthDelimited:
                        var sub = new ProtoReader(r.ReadBytes());
                        int cType = 0;
                        byte[] comm = Array.Empty<byte>();
                        while (sub.TryReadTag(out int sf, out int sw))
                        {
                            switch (sf)
                            {
                                case 1 when sw == ProtoWriter.WireVarint: cType = sub.ReadInt32(); break;
                                case 2 when sw == ProtoWriter.WireLengthDelimited: comm = sub.ReadBytes().ToArray(); break;
                                default: sub.SkipField(sw); break;
                            }
                        }
                        if (cType != 0) commitments[cType] = comm;
                        break;
                    case 4 when wire == ProtoWriter.WireLengthDelimited: nextProtocol = r.ReadString(); break;
                    default: r.SkipField(wire); break;
                }
            }
            return new DecodedClientInit(version, random, commitments, nextProtocol);
        }

        public static byte[] EncodeUkey2ServerInit(int version, ReadOnlySpan<byte> random32, int cipher, ReadOnlySpan<byte> genericPublicKeyBytes)
        {
            var w = new ProtoWriter();
            w.WriteInt32(1, version);
            w.WriteBytes(2, random32);
            w.WriteInt32(3, cipher);
            w.WriteBytes(4, genericPublicKeyBytes);
            return w.ToArray();
        }

        public sealed record DecodedServerInit(int Version, byte[] Random, int Cipher, byte[] PublicKeyBytes);

        public static DecodedServerInit DecodeUkey2ServerInit(ReadOnlyMemory<byte> bytes)
        {
            int version = 0;
            byte[] random = Array.Empty<byte>();
            int cipher = 0;
            byte[] pubKey = Array.Empty<byte>();

            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int field, out int wire))
            {
                switch (field)
                {
                    case 1 when wire == ProtoWriter.WireVarint: version = r.ReadInt32(); break;
                    case 2 when wire == ProtoWriter.WireLengthDelimited: random = r.ReadBytes().ToArray(); break;
                    case 3 when wire == ProtoWriter.WireVarint: cipher = r.ReadInt32(); break;
                    case 4 when wire == ProtoWriter.WireLengthDelimited: pubKey = r.ReadBytes().ToArray(); break;
                    default: r.SkipField(wire); break;
                }
            }
            return new DecodedServerInit(version, random, cipher, pubKey);
        }

        public static byte[] EncodeUkey2ClientFinished(ReadOnlySpan<byte> genericPublicKeyBytes)
        {
            var w = new ProtoWriter();
            w.WriteBytes(1, genericPublicKeyBytes);
            return w.ToArray();
        }

        public static byte[] DecodeUkey2ClientFinished(ReadOnlyMemory<byte> bytes)
        {
            byte[] pubKey = Array.Empty<byte>();
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int field, out int wire))
            {
                if (field == 1 && wire == ProtoWriter.WireLengthDelimited) pubKey = r.ReadBytes().ToArray();
                else r.SkipField(wire);
            }
            return pubKey;
        }

        public static byte[] EncodeEcP256GenericPublicKey(ReadOnlySpan<byte> xUnsigned32, ReadOnlySpan<byte> yUnsigned32)
        {
            byte[] xEnc = EncodeTwosComplementCoordinate(xUnsigned32);
            byte[] yEnc = EncodeTwosComplementCoordinate(yUnsigned32);
            var w = new ProtoWriter();
            w.WriteInt32(1, PublicKeyTypeEcP256);
            w.WriteMessage(2, p =>
            {
                p.WriteBytes(1, xEnc);
                p.WriteBytes(2, yEnc);
            });
            return w.ToArray();
        }

        public static (byte[] X32, byte[] Y32) DecodeEcP256GenericPublicKey(ReadOnlyMemory<byte> bytes)
        {
            int keyType = 0;
            ReadOnlyMemory<byte> ecBytes = ReadOnlyMemory<byte>.Empty;
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int field, out int wire))
            {
                switch (field)
                {
                    case 1 when wire == ProtoWriter.WireVarint: keyType = r.ReadInt32(); break;
                    case 2 when wire == ProtoWriter.WireLengthDelimited: ecBytes = r.ReadBytes(); break;
                    default: r.SkipField(wire); break;
                }
            }

            if (keyType != PublicKeyTypeEcP256 || ecBytes.IsEmpty)
            {
                throw new InvalidDataException($"Expected EC_P256 GenericPublicKey (got type={keyType}).");
            }

            ReadOnlyMemory<byte> xRaw = ReadOnlyMemory<byte>.Empty;
            ReadOnlyMemory<byte> yRaw = ReadOnlyMemory<byte>.Empty;
            var ec = new ProtoReader(ecBytes);
            while (ec.TryReadTag(out int f, out int w))
            {
                switch (f)
                {
                    case 1 when w == ProtoWriter.WireLengthDelimited: xRaw = ec.ReadBytes(); break;
                    case 2 when w == ProtoWriter.WireLengthDelimited: yRaw = ec.ReadBytes(); break;
                    default: ec.SkipField(w); break;
                }
            }

            if (xRaw.IsEmpty || yRaw.IsEmpty)
            {
                throw new InvalidDataException("Missing X or Y coordinate in EcP256PublicKey.");
            }

            return (DecodeTwosComplementCoordinate(xRaw.Span, 32), DecodeTwosComplementCoordinate(yRaw.Span, 32));
        }

        // ==================== SecureMessage / D2D Messages ====================
        public static byte[] EncodeGcmMetadata(int type, int version = 1)
        {
            var w = new ProtoWriter();
            w.WriteInt32(1, type);
            w.WriteInt32(2, version);
            return w.ToArray();
        }

        public static (int Type, int Version) DecodeGcmMetadata(ReadOnlyMemory<byte> bytes)
        {
            int type = -1;
            int version = 0;
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int field, out int wire))
            {
                switch (field)
                {
                    case 1 when wire == ProtoWriter.WireVarint: type = r.ReadInt32(); break;
                    case 2 when wire == ProtoWriter.WireVarint: version = r.ReadInt32(); break;
                    default: r.SkipField(wire); break;
                }
            }
            return (type, version);
        }

        public static byte[] EncodeHeader(int sigScheme, int encScheme, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> publicMetadata)
        {
            var w = new ProtoWriter();
            w.WriteInt32(1, sigScheme);
            w.WriteInt32(2, encScheme);
            w.WriteBytes(5, iv);
            w.WriteBytes(6, publicMetadata);
            return w.ToArray();
        }

        public sealed record DecodedHeader(int SigScheme, int EncScheme, byte[] Iv, byte[] PublicMetadata);

        public static DecodedHeader DecodeHeader(ReadOnlyMemory<byte> bytes)
        {
            int sig = 0, enc = 0;
            byte[] iv = Array.Empty<byte>();
            byte[] meta = Array.Empty<byte>();
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int field, out int wire))
            {
                switch (field)
                {
                    case 1 when wire == ProtoWriter.WireVarint: sig = r.ReadInt32(); break;
                    case 2 when wire == ProtoWriter.WireVarint: enc = r.ReadInt32(); break;
                    case 5 when wire == ProtoWriter.WireLengthDelimited: iv = r.ReadBytes().ToArray(); break;
                    case 6 when wire == ProtoWriter.WireLengthDelimited: meta = r.ReadBytes().ToArray(); break;
                    default: r.SkipField(wire); break;
                }
            }
            return new DecodedHeader(sig, enc, iv, meta);
        }

        public static byte[] EncodeHeaderAndBody(ReadOnlySpan<byte> rawHeader, ReadOnlySpan<byte> body)
        {
            var w = new ProtoWriter();
            w.WriteBytes(1, rawHeader);
            w.WriteBytes(2, body);
            return w.ToArray();
        }

        public static (ReadOnlyMemory<byte> Header, ReadOnlyMemory<byte> Body) DecodeHeaderAndBody(ReadOnlyMemory<byte> bytes)
        {
            ReadOnlyMemory<byte> header = ReadOnlyMemory<byte>.Empty;
            ReadOnlyMemory<byte> body = ReadOnlyMemory<byte>.Empty;
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int field, out int wire))
            {
                switch (field)
                {
                    case 1 when wire == ProtoWriter.WireLengthDelimited: header = r.ReadBytes(); break;
                    case 2 when wire == ProtoWriter.WireLengthDelimited: body = r.ReadBytes(); break;
                    default: r.SkipField(wire); break;
                }
            }
            return (header, body);
        }

        public static byte[] EncodeSecureMessage(ReadOnlySpan<byte> headerAndBody, ReadOnlySpan<byte> signature)
        {
            var w = new ProtoWriter();
            w.WriteBytes(1, headerAndBody);
            w.WriteBytes(2, signature);
            return w.ToArray();
        }

        public static (ReadOnlyMemory<byte> HeaderAndBody, ReadOnlyMemory<byte> Signature) DecodeSecureMessage(ReadOnlyMemory<byte> bytes)
        {
            ReadOnlyMemory<byte> hab = ReadOnlyMemory<byte>.Empty;
            ReadOnlyMemory<byte> sig = ReadOnlyMemory<byte>.Empty;
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int field, out int wire))
            {
                switch (field)
                {
                    case 1 when wire == ProtoWriter.WireLengthDelimited: hab = r.ReadBytes(); break;
                    case 2 when wire == ProtoWriter.WireLengthDelimited: sig = r.ReadBytes(); break;
                    default: r.SkipField(wire); break;
                }
            }
            return (hab, sig);
        }

        public static byte[] EncodeDeviceToDeviceMessage(ReadOnlySpan<byte> message, int sequenceNumber)
        {
            var w = new ProtoWriter();
            w.WriteBytes(1, message);
            w.WriteInt32(2, sequenceNumber);
            return w.ToArray();
        }

        public static (byte[] Message, int SequenceNumber) DecodeDeviceToDeviceMessage(ReadOnlyMemory<byte> bytes)
        {
            byte[] msg = Array.Empty<byte>();
            int seq = 0;
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int field, out int wire))
            {
                switch (field)
                {
                    case 1 when wire == ProtoWriter.WireLengthDelimited: msg = r.ReadBytes().ToArray(); break;
                    case 2 when wire == ProtoWriter.WireVarint: seq = r.ReadInt32(); break;
                    default: r.SkipField(wire); break;
                }
            }
            return (msg, seq);
        }

        // ==================== Nearby Connections OfflineFrame ====================
        public sealed class NcConnectionRequest
        {
            public string EndpointId { get; set; } = string.Empty;
            public string EndpointName { get; set; } = string.Empty;
            public int Nonce { get; set; }
            public List<int> Mediums { get; set; } = new();
            public byte[] EndpointInfo { get; set; } = Array.Empty<byte>();
            public int KeepAliveIntervalMillis { get; set; } = 5000;
            public int KeepAliveTimeoutMillis { get; set; } = 30000;
        }

        public sealed class NcConnectionResponse
        {
            public int Status { get; set; }
            public int Response { get; set; } = NcResponseAccept;
            public int OsType { get; set; } = OsTypeWindows;
        }

        public sealed class NcPayloadHeader
        {
            public long Id { get; set; }
            public int Type { get; set; } = PayloadTypeBytes;
            public long TotalSize { get; set; }
            public bool IsSensitive { get; set; }
            public string FileName { get; set; } = string.Empty;
        }

        public sealed class NcPayloadChunk
        {
            public int Flags { get; set; }
            public long Offset { get; set; }
            public byte[] Body { get; set; } = Array.Empty<byte>();
            public int? Index { get; set; }
        }

        public sealed class NcPayloadTransfer
        {
            public int PacketType { get; set; } = PayloadPacketData;
            public NcPayloadHeader? Header { get; set; }
            public NcPayloadChunk? Chunk { get; set; }
            public int? ControlEvent { get; set; }
            public long ControlOffset { get; set; }
        }

        public sealed class NcKeepAlive
        {
            public bool Ack { get; set; }
            public uint SeqNum { get; set; }
        }

        public sealed class NcDisconnection
        {
            public bool RequestSafeToDisconnect { get; set; }
            public bool AckSafeToDisconnect { get; set; }
        }

        public sealed class NcOfflineFrame
        {
            public int FrameType { get; set; }
            public NcConnectionRequest? ConnectionRequest { get; set; }
            public NcConnectionResponse? ConnectionResponse { get; set; }
            public NcPayloadTransfer? PayloadTransfer { get; set; }
            public NcKeepAlive? KeepAlive { get; set; }
            public NcDisconnection? Disconnection { get; set; }
        }

        public static byte[] EncodeOfflineFrame(NcOfflineFrame frame)
        {
            var w = new ProtoWriter();
            w.WriteInt32(1, NcVersionV1);
            w.WriteMessage(2, v1 =>
            {
                v1.WriteInt32(1, frame.FrameType);
                if (frame.ConnectionRequest != null)
                {
                    var req = frame.ConnectionRequest;
                    v1.WriteMessage(2, cr =>
                    {
                        cr.WriteString(1, req.EndpointId);
                        if (!string.IsNullOrEmpty(req.EndpointName)) cr.WriteString(2, req.EndpointName);
                        cr.WriteInt32(4, req.Nonce);
                        foreach (int m in req.Mediums) cr.WriteInt32(5, m);
                        if (req.EndpointInfo.Length > 0) cr.WriteBytes(6, req.EndpointInfo);
                        cr.WriteInt32(8, req.KeepAliveIntervalMillis);
                        cr.WriteInt32(9, req.KeepAliveTimeoutMillis);
                    });
                }
                else if (frame.ConnectionResponse != null)
                {
                    var resp = frame.ConnectionResponse;
                    v1.WriteMessage(3, cr =>
                    {
                        cr.WriteInt32(1, resp.Status);
                        cr.WriteInt32(3, resp.Response);
                        cr.WriteMessage(4, os => os.WriteInt32(1, resp.OsType));
                    });
                }
                else if (frame.PayloadTransfer != null)
                {
                    var pt = frame.PayloadTransfer;
                    v1.WriteMessage(4, p =>
                    {
                        p.WriteInt32(1, pt.PacketType);
                        if (pt.Header != null)
                        {
                            var h = pt.Header;
                            p.WriteMessage(2, hw =>
                            {
                                hw.WriteInt64(1, h.Id);
                                hw.WriteInt32(2, h.Type);
                                hw.WriteInt64(3, h.TotalSize);
                                hw.WriteBool(4, h.IsSensitive);
                                if (!string.IsNullOrEmpty(h.FileName)) hw.WriteString(5, h.FileName);
                            });
                        }
                        if (pt.Chunk != null)
                        {
                            var c = pt.Chunk;
                            p.WriteMessage(3, cw =>
                            {
                                cw.WriteInt32(1, c.Flags);
                                cw.WriteInt64(2, c.Offset);
                                cw.WriteBytes(3, c.Body);
                                if (c.Index.HasValue) cw.WriteInt32(4, c.Index.Value);
                            });
                        }
                        if (pt.ControlEvent.HasValue)
                        {
                            int ev = pt.ControlEvent.Value;
                            p.WriteMessage(4, ctrl =>
                            {
                                ctrl.WriteInt32(1, ev);
                                ctrl.WriteInt64(2, pt.ControlOffset);
                            });
                        }
                    });
                }
                else if (frame.KeepAlive != null)
                {
                    var ka = frame.KeepAlive;
                    v1.WriteMessage(6, k =>
                    {
                        k.WriteBool(1, ka.Ack);
                        k.WriteUInt32(2, ka.SeqNum);
                    });
                }
                else if (frame.FrameType == NcFrameDisconnection)
                {
                    var disc = frame.Disconnection;
                    v1.WriteMessage(7, d =>
                    {
                        if (disc != null)
                        {
                            if (disc.RequestSafeToDisconnect) d.WriteBool(1, true);
                            if (disc.AckSafeToDisconnect) d.WriteBool(2, true);
                        }
                    });
                }
            });
            return w.ToArray();
        }

        public static NcOfflineFrame DecodeOfflineFrame(ReadOnlyMemory<byte> bytes)
        {
            var result = new NcOfflineFrame();
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int field, out int wire))
            {
                if (field == 2 && wire == ProtoWriter.WireLengthDelimited)
                {
                    var v1 = new ProtoReader(r.ReadBytes());
                    while (v1.TryReadTag(out int vf, out int vw))
                    {
                        switch (vf)
                        {
                            case 1 when vw == ProtoWriter.WireVarint:
                                result.FrameType = v1.ReadInt32();
                                break;
                            case 2 when vw == ProtoWriter.WireLengthDelimited:
                                result.ConnectionRequest = DecodeNcConnectionRequest(v1.ReadBytes());
                                break;
                            case 3 when vw == ProtoWriter.WireLengthDelimited:
                                result.ConnectionResponse = DecodeNcConnectionResponse(v1.ReadBytes());
                                break;
                            case 4 when vw == ProtoWriter.WireLengthDelimited:
                                result.PayloadTransfer = DecodeNcPayloadTransfer(v1.ReadBytes());
                                break;
                            case 6 when vw == ProtoWriter.WireLengthDelimited:
                                result.KeepAlive = DecodeNcKeepAlive(v1.ReadBytes());
                                break;
                            case 7 when vw == ProtoWriter.WireLengthDelimited:
                                result.Disconnection = DecodeNcDisconnection(v1.ReadBytes());
                                break;
                            default:
                                v1.SkipField(vw);
                                break;
                        }
                    }
                }
                else
                {
                    r.SkipField(wire);
                }
            }
            return result;
        }

        private static NcConnectionRequest DecodeNcConnectionRequest(ReadOnlyMemory<byte> bytes)
        {
            var req = new NcConnectionRequest();
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int f, out int w))
            {
                switch (f)
                {
                    case 1 when w == ProtoWriter.WireLengthDelimited: req.EndpointId = r.ReadString(); break;
                    case 2 when w == ProtoWriter.WireLengthDelimited: req.EndpointName = r.ReadString(); break;
                    case 4 when w == ProtoWriter.WireVarint: req.Nonce = r.ReadInt32(); break;
                    case 5 when w == ProtoWriter.WireVarint: req.Mediums.Add(r.ReadInt32()); break;
                    case 5 when w == ProtoWriter.WireLengthDelimited:
                        var packed = new ProtoReader(r.ReadBytes());
                        while (!packed.IsEnd) req.Mediums.Add(packed.ReadInt32());
                        break;
                    case 6 when w == ProtoWriter.WireLengthDelimited: req.EndpointInfo = r.ReadBytes().ToArray(); break;
                    case 8 when w == ProtoWriter.WireVarint: req.KeepAliveIntervalMillis = r.ReadInt32(); break;
                    case 9 when w == ProtoWriter.WireVarint: req.KeepAliveTimeoutMillis = r.ReadInt32(); break;
                    default: r.SkipField(w); break;
                }
            }
            return req;
        }

        private static NcConnectionResponse DecodeNcConnectionResponse(ReadOnlyMemory<byte> bytes)
        {
            var resp = new NcConnectionResponse { Response = 0, OsType = 0 };
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int f, out int w))
            {
                switch (f)
                {
                    case 1 when w == ProtoWriter.WireVarint: resp.Status = r.ReadInt32(); break;
                    case 3 when w == ProtoWriter.WireVarint: resp.Response = r.ReadInt32(); break;
                    case 4 when w == ProtoWriter.WireLengthDelimited:
                        var os = new ProtoReader(r.ReadBytes());
                        while (os.TryReadTag(out int of, out int ow))
                        {
                            if (of == 1 && ow == ProtoWriter.WireVarint) resp.OsType = os.ReadInt32();
                            else os.SkipField(ow);
                        }
                        break;
                    default: r.SkipField(w); break;
                }
            }
            return resp;
        }

        private static NcPayloadTransfer DecodeNcPayloadTransfer(ReadOnlyMemory<byte> bytes)
        {
            var pt = new NcPayloadTransfer();
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int f, out int w))
            {
                switch (f)
                {
                    case 1 when w == ProtoWriter.WireVarint: pt.PacketType = r.ReadInt32(); break;
                    case 2 when w == ProtoWriter.WireLengthDelimited:
                        var h = new NcPayloadHeader();
                        var hr = new ProtoReader(r.ReadBytes());
                        while (hr.TryReadTag(out int hf, out int hw))
                        {
                            switch (hf)
                            {
                                case 1 when hw == ProtoWriter.WireVarint: h.Id = hr.ReadInt64(); break;
                                case 2 when hw == ProtoWriter.WireVarint: h.Type = hr.ReadInt32(); break;
                                case 3 when hw == ProtoWriter.WireVarint: h.TotalSize = hr.ReadInt64(); break;
                                case 4 when hw == ProtoWriter.WireVarint: h.IsSensitive = hr.ReadBool(); break;
                                case 5 when hw == ProtoWriter.WireLengthDelimited: h.FileName = hr.ReadString(); break;
                                default: hr.SkipField(hw); break;
                            }
                        }
                        pt.Header = h;
                        break;
                    case 3 when w == ProtoWriter.WireLengthDelimited:
                        var c = new NcPayloadChunk();
                        var cr = new ProtoReader(r.ReadBytes());
                        while (cr.TryReadTag(out int cf, out int cw))
                        {
                            switch (cf)
                            {
                                case 1 when cw == ProtoWriter.WireVarint: c.Flags = cr.ReadInt32(); break;
                                case 2 when cw == ProtoWriter.WireVarint: c.Offset = cr.ReadInt64(); break;
                                case 3 when cw == ProtoWriter.WireLengthDelimited: c.Body = cr.ReadBytes().ToArray(); break;
                                case 4 when cw == ProtoWriter.WireVarint: c.Index = cr.ReadInt32(); break;
                                default: cr.SkipField(cw); break;
                            }
                        }
                        pt.Chunk = c;
                        break;
                    case 4 when w == ProtoWriter.WireLengthDelimited:
                        var ctrl = new ProtoReader(r.ReadBytes());
                        while (ctrl.TryReadTag(out int cf, out int cw))
                        {
                            switch (cf)
                            {
                                case 1 when cw == ProtoWriter.WireVarint: pt.ControlEvent = ctrl.ReadInt32(); break;
                                case 2 when cw == ProtoWriter.WireVarint: pt.ControlOffset = ctrl.ReadInt64(); break;
                                default: ctrl.SkipField(cw); break;
                            }
                        }
                        break;
                    default: r.SkipField(w); break;
                }
            }
            return pt;
        }

        private static NcKeepAlive DecodeNcKeepAlive(ReadOnlyMemory<byte> bytes)
        {
            var ka = new NcKeepAlive();
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int f, out int w))
            {
                switch (f)
                {
                    case 1 when w == ProtoWriter.WireVarint: ka.Ack = r.ReadBool(); break;
                    case 2 when w == ProtoWriter.WireVarint: ka.SeqNum = r.ReadUInt32(); break;
                    default: r.SkipField(w); break;
                }
            }
            return ka;
        }

        private static NcDisconnection DecodeNcDisconnection(ReadOnlyMemory<byte> bytes)
        {
            var disc = new NcDisconnection();
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int f, out int w))
            {
                switch (f)
                {
                    case 1 when w == ProtoWriter.WireVarint: disc.RequestSafeToDisconnect = r.ReadBool(); break;
                    case 2 when w == ProtoWriter.WireVarint: disc.AckSafeToDisconnect = r.ReadBool(); break;
                    default: r.SkipField(w); break;
                }
            }
            return disc;
        }

        // ==================== Quick Share / Nearby Sharing Frames ====================
        public sealed class SharingFileMeta
        {
            public string Name { get; set; } = string.Empty;
            public int Type { get; set; } = SharingFileUnknown;
            public long PayloadId { get; set; }
            public long Size { get; set; }
            public string MimeType { get; set; } = "application/octet-stream";
            public long Id { get; set; }
        }

        public sealed class SharingTextMeta
        {
            public string TextTitle { get; set; } = string.Empty;
            public int Type { get; set; } = SharingTextPlain;
            public long PayloadId { get; set; }
            public long Size { get; set; }
            public long Id { get; set; }
        }

        public sealed class SharingFrame
        {
            public int FrameType { get; set; }
            public List<SharingFileMeta> Files { get; set; } = new();
            public List<SharingTextMeta> Texts { get; set; } = new();
            public bool StartTransfer { get; set; } = true;
            public int UseCase { get; set; } = SharingUseCaseNearbyShare;
            public int? ConnectionResponseStatus { get; set; }
            public byte[]? PairedKeySignedData { get; set; }
            public byte[]? PairedKeySecretIdHash { get; set; }
            public int? PairedKeyResultStatus { get; set; }
            public int PairedKeyResultOsType { get; set; } = OsTypeWindows;
        }

        public static byte[] EncodeSharingFrame(SharingFrame frame)
        {
            var w = new ProtoWriter();
            w.WriteInt32(1, SharingVersionV1);
            w.WriteMessage(2, v1 =>
            {
                v1.WriteInt32(1, frame.FrameType);
                switch (frame.FrameType)
                {
                    case SharingFrameIntroduction:
                        v1.WriteMessage(2, intro =>
                        {
                            foreach (var f in frame.Files)
                            {
                                intro.WriteMessage(1, fw =>
                                {
                                    fw.WriteString(1, f.Name);
                                    fw.WriteInt32(2, f.Type);
                                    fw.WriteInt64(3, f.PayloadId);
                                    fw.WriteInt64(4, f.Size);
                                    fw.WriteString(5, f.MimeType);
                                    fw.WriteInt64(6, f.Id);
                                });
                            }
                            foreach (var t in frame.Texts)
                            {
                                intro.WriteMessage(2, tw =>
                                {
                                    if (!string.IsNullOrEmpty(t.TextTitle)) tw.WriteString(2, t.TextTitle);
                                    tw.WriteInt32(3, t.Type);
                                    tw.WriteInt64(4, t.PayloadId);
                                    tw.WriteInt64(5, t.Size);
                                    tw.WriteInt64(6, t.Id);
                                });
                            }
                            intro.WriteBool(6, frame.StartTransfer);
                            intro.WriteInt32(8, frame.UseCase);
                        });
                        break;

                    case SharingFrameResponse:
                        v1.WriteMessage(3, resp => resp.WriteInt32(1, frame.ConnectionResponseStatus ?? SharingResponseReject));
                        break;

                    case SharingFramePairedKeyEncryption:
                        v1.WriteMessage(4, pke =>
                        {
                            if (frame.PairedKeySignedData != null) pke.WriteBytes(1, frame.PairedKeySignedData);
                            if (frame.PairedKeySecretIdHash != null) pke.WriteBytes(2, frame.PairedKeySecretIdHash);
                        });
                        break;

                    case SharingFramePairedKeyResult:
                        v1.WriteMessage(5, pkr =>
                        {
                            pkr.WriteInt32(1, frame.PairedKeyResultStatus ?? PairedKeyResultUnable);
                            pkr.WriteInt32(2, frame.PairedKeyResultOsType);
                        });
                        break;
                }
            });
            return w.ToArray();
        }

        public static SharingFrame DecodeSharingFrame(ReadOnlyMemory<byte> bytes)
        {
            var frame = new SharingFrame();
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int field, out int wire))
            {
                if (field == 2 && wire == ProtoWriter.WireLengthDelimited)
                {
                    var v1 = new ProtoReader(r.ReadBytes());
                    while (v1.TryReadTag(out int vf, out int vw))
                    {
                        switch (vf)
                        {
                            case 1 when vw == ProtoWriter.WireVarint:
                                frame.FrameType = v1.ReadInt32();
                                break;
                            case 2 when vw == ProtoWriter.WireLengthDelimited:
                                DecodeSharingIntroduction(v1.ReadBytes(), frame);
                                break;
                            case 3 when vw == ProtoWriter.WireLengthDelimited:
                                var rr = new ProtoReader(v1.ReadBytes());
                                while (rr.TryReadTag(out int rf, out int rw))
                                {
                                    if (rf == 1 && rw == ProtoWriter.WireVarint) frame.ConnectionResponseStatus = rr.ReadInt32();
                                    else rr.SkipField(rw);
                                }
                                break;
                            case 4 when vw == ProtoWriter.WireLengthDelimited:
                                var pke = new ProtoReader(v1.ReadBytes());
                                while (pke.TryReadTag(out int pf, out int pw))
                                {
                                    switch (pf)
                                    {
                                        case 1 when pw == ProtoWriter.WireLengthDelimited: frame.PairedKeySignedData = pke.ReadBytes().ToArray(); break;
                                        case 2 when pw == ProtoWriter.WireLengthDelimited: frame.PairedKeySecretIdHash = pke.ReadBytes().ToArray(); break;
                                        default: pke.SkipField(pw); break;
                                    }
                                }
                                break;
                            case 5 when vw == ProtoWriter.WireLengthDelimited:
                                var pkr = new ProtoReader(v1.ReadBytes());
                                while (pkr.TryReadTag(out int pf, out int pw))
                                {
                                    switch (pf)
                                    {
                                        case 1 when pw == ProtoWriter.WireVarint: frame.PairedKeyResultStatus = pkr.ReadInt32(); break;
                                        case 2 when pw == ProtoWriter.WireVarint: frame.PairedKeyResultOsType = pkr.ReadInt32(); break;
                                        default: pkr.SkipField(pw); break;
                                    }
                                }
                                break;
                            default:
                                v1.SkipField(vw);
                                break;
                        }
                    }
                }
                else
                {
                    r.SkipField(wire);
                }
            }
            return frame;
        }

        private static void DecodeSharingIntroduction(ReadOnlyMemory<byte> bytes, SharingFrame frame)
        {
            var r = new ProtoReader(bytes);
            while (r.TryReadTag(out int f, out int w))
            {
                if (f == 1 && w == ProtoWriter.WireLengthDelimited)
                {
                    var fm = new SharingFileMeta();
                    var fr = new ProtoReader(r.ReadBytes());
                    while (fr.TryReadTag(out int ff, out int fw))
                    {
                        switch (ff)
                        {
                            case 1 when fw == ProtoWriter.WireLengthDelimited: fm.Name = fr.ReadString(); break;
                            case 2 when fw == ProtoWriter.WireVarint: fm.Type = fr.ReadInt32(); break;
                            case 3 when fw == ProtoWriter.WireVarint: fm.PayloadId = fr.ReadInt64(); break;
                            case 4 when fw == ProtoWriter.WireVarint: fm.Size = fr.ReadInt64(); break;
                            case 5 when fw == ProtoWriter.WireLengthDelimited: fm.MimeType = fr.ReadString(); break;
                            case 6 when fw == ProtoWriter.WireVarint: fm.Id = fr.ReadInt64(); break;
                            default: fr.SkipField(fw); break;
                        }
                    }
                    frame.Files.Add(fm);
                }
                else if (f == 2 && w == ProtoWriter.WireLengthDelimited)
                {
                    var tm = new SharingTextMeta();
                    var tr = new ProtoReader(r.ReadBytes());
                    while (tr.TryReadTag(out int tf, out int tw))
                    {
                        switch (tf)
                        {
                            case 2 when tw == ProtoWriter.WireLengthDelimited: tm.TextTitle = tr.ReadString(); break;
                            case 3 when tw == ProtoWriter.WireVarint: tm.Type = tr.ReadInt32(); break;
                            case 4 when tw == ProtoWriter.WireVarint: tm.PayloadId = tr.ReadInt64(); break;
                            case 5 when tw == ProtoWriter.WireVarint: tm.Size = tr.ReadInt64(); break;
                            case 6 when tw == ProtoWriter.WireVarint: tm.Id = tr.ReadInt64(); break;
                            default: tr.SkipField(tw); break;
                        }
                    }
                    frame.Texts.Add(tm);
                }
                else if (f == 6 && w == ProtoWriter.WireVarint)
                {
                    frame.StartTransfer = r.ReadBool();
                }
                else if (f == 8 && w == ProtoWriter.WireVarint)
                {
                    frame.UseCase = r.ReadInt32();
                }
                else
                {
                    r.SkipField(w);
                }
            }
        }
    }
}
