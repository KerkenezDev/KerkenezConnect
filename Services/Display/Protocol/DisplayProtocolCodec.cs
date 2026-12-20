using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Display.Protocol
{
    public enum VideoPacketType : byte
    {
        VideoFrame = 1,
        CodecConfig = 2,
        CursorShape = 3,
        CursorPos = 4
    }

    [Flags]
    public enum VideoPacketFlags : byte
    {
        None = 0,
        Keyframe = 1 << 0,
        Hevc = 1 << 1,
        CursorVisible = 1 << 2
    }

    public enum InputPacketType : byte
    {
        Pen = 1,
        Touch = 2,
        Key = 3,
        Scroll = 4
    }

    public enum PenInputAction : byte
    {
        HoverEnter = 1,
        HoverMove = 2,
        HoverExit = 3,
        Down = 4,
        Move = 5,
        Up = 6,
        Cancel = 7
    }

    [Flags]
    public enum PenInputFlags : byte
    {
        None = 0,
        BarrelButton = 1 << 0,
        SecondaryButton = 1 << 1,
        EraserInverted = 1 << 2
    }

    public enum TouchInputAction : byte
    {
        Down = 1,
        Move = 2,
        Up = 3,
        Cancel = 4
    }

    public enum KeyInputAction : byte
    {
        Down = 1,
        Up = 2,
        UnicodeChar = 3
    }

    public readonly struct VideoPacketHeader
    {
        public readonly VideoPacketType Type;
        public readonly VideoPacketFlags Flags;
        public readonly uint Sequence;
        public readonly long TimestampUs;
        public readonly int PayloadLength;

        public VideoPacketHeader(VideoPacketType type, VideoPacketFlags flags, uint sequence, long timestampUs, int payloadLength)
        {
            Type = type;
            Flags = flags;
            Sequence = sequence;
            TimestampUs = timestampUs;
            PayloadLength = payloadLength;
        }
    }

    public readonly struct UdpVideoFragmentHeader
    {
        public readonly VideoPacketType Type;
        public readonly VideoPacketFlags Flags;
        public readonly ushort FragIndex;
        public readonly ushort FragCount;
        public readonly uint FrameSequence;
        public readonly long TimestampUs;

        public UdpVideoFragmentHeader(VideoPacketType type, VideoPacketFlags flags, ushort fragIndex, ushort fragCount, uint frameSequence, long timestampUs)
        {
            Type = type;
            Flags = flags;
            FragIndex = fragIndex;
            FragCount = fragCount;
            FrameSequence = frameSequence;
            TimestampUs = timestampUs;
        }
    }

    public readonly struct PenInputPacket
    {
        public readonly ushort Sequence;
        public readonly long TimestampUs;
        public readonly PenInputAction Action;
        public readonly PenInputFlags Flags;
        public readonly ushort NormX;
        public readonly ushort NormY;
        public readonly ushort Pressure;
        public readonly short TiltX;
        public readonly short TiltY;
        public readonly ushort Rotation;

        public PenInputPacket(ushort sequence, long timestampUs, PenInputAction action, PenInputFlags flags,
            ushort normX, ushort normY, ushort pressure, short tiltX, short tiltY, ushort rotation)
        {
            Sequence = sequence;
            TimestampUs = timestampUs;
            Action = action;
            Flags = flags;
            NormX = normX;
            NormY = normY;
            Pressure = pressure;
            TiltX = tiltX;
            TiltY = tiltY;
            Rotation = rotation;
        }
    }

    public readonly struct TouchInputPacket
    {
        public readonly ushort Sequence;
        public readonly long TimestampUs;
        public readonly TouchInputAction Action;
        public readonly byte PointerId;
        public readonly byte ContactCount;
        public readonly byte ContactIndex;
        public readonly ushort NormX;
        public readonly ushort NormY;
        public readonly ushort ContactWidth;
        public readonly ushort ContactHeight;
        public readonly ushort Pressure;

        public TouchInputPacket(ushort sequence, long timestampUs, TouchInputAction action, byte pointerId,
            byte contactCount, byte contactIndex, ushort normX, ushort normY,
            ushort contactWidth, ushort contactHeight, ushort pressure)
        {
            Sequence = sequence;
            TimestampUs = timestampUs;
            Action = action;
            PointerId = pointerId;
            ContactCount = contactCount;
            ContactIndex = contactIndex;
            NormX = normX;
            NormY = normY;
            ContactWidth = contactWidth;
            ContactHeight = contactHeight;
            Pressure = pressure;
        }
    }

    public readonly struct KeyInputPacket
    {
        public readonly ushort Sequence;
        public readonly long TimestampUs;
        public readonly KeyInputAction Action;
        public readonly byte Modifiers;
        public readonly ushort VkCode;
        public readonly uint UnicodeChar;

        public KeyInputPacket(ushort sequence, long timestampUs, KeyInputAction action, byte modifiers, ushort vkCode, uint unicodeChar)
        {
            Sequence = sequence;
            TimestampUs = timestampUs;
            Action = action;
            Modifiers = modifiers;
            VkCode = vkCode;
            UnicodeChar = unicodeChar;
        }
    }

    public readonly struct ScrollInputPacket
    {
        public readonly ushort Sequence;
        public readonly long TimestampUs;
        public readonly short DeltaX;
        public readonly short DeltaY;
        public readonly ushort NormX;
        public readonly ushort NormY;

        public ScrollInputPacket(ushort sequence, long timestampUs, short deltaX, short deltaY, ushort normX, ushort normY)
        {
            Sequence = sequence;
            TimestampUs = timestampUs;
            DeltaX = deltaX;
            DeltaY = deltaY;
            NormX = normX;
            NormY = normY;
        }
    }

    public readonly struct ParsedInputPacket
    {
        public readonly InputPacketType Type;
        public readonly PenInputPacket Pen;
        public readonly TouchInputPacket Touch;
        public readonly KeyInputPacket Key;
        public readonly ScrollInputPacket Scroll;

        public ParsedInputPacket(PenInputPacket pen)
        {
            Type = InputPacketType.Pen;
            Pen = pen;
            Touch = default;
            Key = default;
            Scroll = default;
        }

        public ParsedInputPacket(TouchInputPacket touch)
        {
            Type = InputPacketType.Touch;
            Pen = default;
            Touch = touch;
            Key = default;
            Scroll = default;
        }

        public ParsedInputPacket(KeyInputPacket key)
        {
            Type = InputPacketType.Key;
            Pen = default;
            Touch = default;
            Key = key;
            Scroll = default;
        }

        public ParsedInputPacket(ScrollInputPacket scroll)
        {
            Type = InputPacketType.Scroll;
            Pen = default;
            Touch = default;
            Key = default;
            Scroll = scroll;
        }
    }

    /// <summary>
    /// Zero-reflection length-prefixed JSON control codec and zero-allocation binary framing for KDV1/KDI1.
    /// </summary>
    public static class DisplayProtocolCodec
    {
        public const uint VideoMagic = 0x4B445631; // "KDV1"
        public const uint InputMagic = 0x4B444931; // "KDI1"
        public const uint UdpVideoMagic = 0x4B445531; // "KDU1"
        public const uint UdpHelloMagic = 0x4B445548; // "KDUH"
        public const int VideoHeaderSize = 24;
        public const int UdpVideoHeaderSize = 24;
        public const int UdpMaxFragmentPayload = 1350;
        public const int CursorPosPayloadSize = 12;
        public const int CursorShapeHeaderSize = 16;
        public const int InputPacketSize = 32;
        public const int MaxControlFrameBytes = 1024 * 1024; // 1 MB
        public const int MaxVideoPayloadBytes = 16 * 1024 * 1024; // 16 MB

        // ==================== Control JSON Frames ====================

        public static async Task WriteEnvelopeAsync(Stream stream, DisplayControlEnvelope envelope, CancellationToken ct = default)
        {
            byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, ConnectJsonContext.Default.DisplayControlEnvelope);
            if (jsonBytes.Length > MaxControlFrameBytes)
            {
                throw new InvalidDataException($"Control frame exceeds max size ({jsonBytes.Length} bytes).");
            }

            byte[] lenPrefix = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(lenPrefix, (uint)jsonBytes.Length);
            await stream.WriteAsync(lenPrefix, ct).ConfigureAwait(false);
            await stream.WriteAsync(jsonBytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        public static async Task<DisplayControlEnvelope?> ReadEnvelopeAsync(Stream stream, CancellationToken ct = default)
        {
            byte[] lenPrefix = new byte[4];
            if (!await ReadExactAsync(stream, lenPrefix, ct).ConfigureAwait(false))
            {
                return null;
            }

            uint length = BinaryPrimitives.ReadUInt32BigEndian(lenPrefix);
            if (length == 0 || length > MaxControlFrameBytes)
            {
                throw new InvalidDataException($"Invalid control frame length: {length}");
            }

            byte[] jsonBytes = new byte[length];
            if (!await ReadExactAsync(stream, jsonBytes, ct).ConfigureAwait(false))
            {
                return null;
            }

            return JsonSerializer.Deserialize(jsonBytes, ConnectJsonContext.Default.DisplayControlEnvelope);
        }

        public static DisplayControlEnvelope PackEnvelope<T>(string type, T payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, string? sessionId = null)
        {
            return new DisplayControlEnvelope
            {
                ProtocolVersion = DisplayMessageTypes.ProtocolVersion,
                Type = type,
                SessionId = sessionId,
                Payload = JsonSerializer.SerializeToElement(payload, typeInfo)
            };
        }

        public static T? UnpackPayload<T>(DisplayControlEnvelope envelope, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
        {
            if (envelope.Payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                return default;
            }
            return envelope.Payload.Deserialize(typeInfo);
        }

        public static async Task<bool> ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken ct = default)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.Slice(offset), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    return offset == 0 ? false : throw new EndOfStreamException("Unexpected end of stream while reading frame.");
                }
                offset += read;
            }
            return true;
        }

        public static bool ReadExactSync(Stream stream, Span<byte> buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = stream.Read(buffer.Slice(offset));
                if (read <= 0)
                {
                    return offset == 0 ? false : throw new EndOfStreamException("Unexpected end of stream while reading packet.");
                }
                offset += read;
            }
            return true;
        }

        // ==================== KDV1 Video & Cursor Framing ====================

        public static void WriteVideoHeader(Span<byte> dest, VideoPacketType type, VideoPacketFlags flags, uint seq, long timestampUs, int payloadLen)
        {
            if (dest.Length < VideoHeaderSize) throw new ArgumentException("Destination buffer too small for KDV1 header.", nameof(dest));
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(0, 4), VideoMagic);
            dest[4] = (byte)type;
            dest[5] = (byte)flags;
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(6, 2), 0);
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(8, 4), seq);
            BinaryPrimitives.WriteInt64BigEndian(dest.Slice(12, 8), timestampUs);
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(20, 4), (uint)payloadLen);
        }

        public static bool TryReadVideoHeader(ReadOnlySpan<byte> src, out VideoPacketHeader header)
        {
            header = default;
            if (src.Length < VideoHeaderSize) return false;
            if (BinaryPrimitives.ReadUInt32BigEndian(src.Slice(0, 4)) != VideoMagic) return false;

            var type = (VideoPacketType)src[4];
            var flags = (VideoPacketFlags)src[5];
            uint seq = BinaryPrimitives.ReadUInt32BigEndian(src.Slice(8, 4));
            long ts = BinaryPrimitives.ReadInt64BigEndian(src.Slice(12, 8));
            uint payloadLen = BinaryPrimitives.ReadUInt32BigEndian(src.Slice(20, 4));
            if (payloadLen > MaxVideoPayloadBytes) return false;

            header = new VideoPacketHeader(type, flags, seq, ts, (int)payloadLen);
            return true;
        }

        public static void WriteCursorPosPayload(Span<byte> dest, int x, int y, bool visible)
        {
            BinaryPrimitives.WriteInt32BigEndian(dest.Slice(0, 4), x);
            BinaryPrimitives.WriteInt32BigEndian(dest.Slice(4, 4), y);
            dest[8] = visible ? (byte)1 : (byte)0;
            dest[9] = 0;
            dest[10] = 0;
            dest[11] = 0;
        }

        public static bool TryReadCursorPosPayload(ReadOnlySpan<byte> src, out int x, out int y, out bool visible)
        {
            x = 0;
            y = 0;
            visible = false;
            if (src.Length < CursorPosPayloadSize) return false;
            x = BinaryPrimitives.ReadInt32BigEndian(src.Slice(0, 4));
            y = BinaryPrimitives.ReadInt32BigEndian(src.Slice(4, 4));
            visible = src[8] != 0;
            return true;
        }

        public static void WriteCursorShapeHeader(Span<byte> dest, ushort width, ushort height, ushort hotX, ushort hotY, byte shapeType, uint pitch)
        {
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(0, 2), width);
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(2, 2), height);
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(4, 2), hotX);
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(6, 2), hotY);
            dest[8] = shapeType;
            dest[9] = 0;
            dest[10] = 0;
            dest[11] = 0;
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(12, 4), pitch);
        }

        public static bool TryReadCursorShapeHeader(ReadOnlySpan<byte> src, out ushort width, out ushort height, out ushort hotX, out ushort hotY, out byte shapeType, out uint pitch)
        {
            width = height = hotX = hotY = 0;
            shapeType = 0;
            pitch = 0;
            if (src.Length < CursorShapeHeaderSize) return false;
            width = BinaryPrimitives.ReadUInt16BigEndian(src.Slice(0, 2));
            height = BinaryPrimitives.ReadUInt16BigEndian(src.Slice(2, 2));
            hotX = BinaryPrimitives.ReadUInt16BigEndian(src.Slice(4, 2));
            hotY = BinaryPrimitives.ReadUInt16BigEndian(src.Slice(6, 2));
            shapeType = src[8];
            pitch = BinaryPrimitives.ReadUInt32BigEndian(src.Slice(12, 4));
            return true;
        }

        // ==================== KDI1 32-Byte Input Framing ====================

        public static void WritePenInputPacket(Span<byte> dest, in PenInputPacket p)
        {
            dest.Slice(0, InputPacketSize).Clear();
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(0, 4), InputMagic);
            dest[4] = (byte)InputPacketType.Pen;
            dest[5] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(6, 2), p.Sequence);
            BinaryPrimitives.WriteInt64BigEndian(dest.Slice(8, 8), p.TimestampUs);
            dest[16] = (byte)p.Action;
            dest[17] = (byte)p.Flags;
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(18, 2), p.NormX);
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(20, 2), p.NormY);
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(22, 2), p.Pressure);
            BinaryPrimitives.WriteInt16BigEndian(dest.Slice(24, 2), p.TiltX);
            BinaryPrimitives.WriteInt16BigEndian(dest.Slice(26, 2), p.TiltY);
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(28, 2), p.Rotation);
        }

        public static void WriteTouchInputPacket(Span<byte> dest, in TouchInputPacket t)
        {
            dest.Slice(0, InputPacketSize).Clear();
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(0, 4), InputMagic);
            dest[4] = (byte)InputPacketType.Touch;
            dest[5] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(6, 2), t.Sequence);
            BinaryPrimitives.WriteInt64BigEndian(dest.Slice(8, 8), t.TimestampUs);
            dest[16] = (byte)t.Action;
            dest[17] = t.PointerId;
            dest[18] = t.ContactCount;
            dest[19] = t.ContactIndex;
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(20, 2), t.NormX);
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(22, 2), t.NormY);
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(24, 2), t.ContactWidth);
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(26, 2), t.ContactHeight);
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(28, 2), t.Pressure);
        }

        public static void WriteKeyInputPacket(Span<byte> dest, in KeyInputPacket k)
        {
            dest.Slice(0, InputPacketSize).Clear();
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(0, 4), InputMagic);
            dest[4] = (byte)InputPacketType.Key;
            dest[5] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(6, 2), k.Sequence);
            BinaryPrimitives.WriteInt64BigEndian(dest.Slice(8, 8), k.TimestampUs);
            dest[16] = (byte)k.Action;
            dest[17] = k.Modifiers;
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(18, 2), k.VkCode);
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(20, 4), k.UnicodeChar);
        }

        public static void WriteScrollInputPacket(Span<byte> dest, in ScrollInputPacket s)
        {
            dest.Slice(0, InputPacketSize).Clear();
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(0, 4), InputMagic);
            dest[4] = (byte)InputPacketType.Scroll;
            dest[5] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(6, 2), s.Sequence);
            BinaryPrimitives.WriteInt64BigEndian(dest.Slice(8, 8), s.TimestampUs);
            BinaryPrimitives.WriteInt16BigEndian(dest.Slice(16, 2), s.DeltaX);
            BinaryPrimitives.WriteInt16BigEndian(dest.Slice(18, 2), s.DeltaY);
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(20, 2), s.NormX);
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(22, 2), s.NormY);
        }

        public static bool TryReadInputPacket(ReadOnlySpan<byte> src, out ParsedInputPacket packet)
        {
            packet = default;
            if (src.Length < InputPacketSize) return false;
            if (BinaryPrimitives.ReadUInt32BigEndian(src.Slice(0, 4)) != InputMagic) return false;

            var type = (InputPacketType)src[4];
            ushort seq = BinaryPrimitives.ReadUInt16BigEndian(src.Slice(6, 2));
            long ts = BinaryPrimitives.ReadInt64BigEndian(src.Slice(8, 8));

            switch (type)
            {
                case InputPacketType.Pen:
                    packet = new ParsedInputPacket(new PenInputPacket(
                        seq,
                        ts,
                        (PenInputAction)src[16],
                        (PenInputFlags)src[17],
                        BinaryPrimitives.ReadUInt16BigEndian(src.Slice(18, 2)),
                        BinaryPrimitives.ReadUInt16BigEndian(src.Slice(20, 2)),
                        BinaryPrimitives.ReadUInt16BigEndian(src.Slice(22, 2)),
                        BinaryPrimitives.ReadInt16BigEndian(src.Slice(24, 2)),
                        BinaryPrimitives.ReadInt16BigEndian(src.Slice(26, 2)),
                        BinaryPrimitives.ReadUInt16BigEndian(src.Slice(28, 2))));
                    return true;

                case InputPacketType.Touch:
                    packet = new ParsedInputPacket(new TouchInputPacket(
                        seq,
                        ts,
                        (TouchInputAction)src[16],
                        src[17],
                        src[18],
                        src[19],
                        BinaryPrimitives.ReadUInt16BigEndian(src.Slice(20, 2)),
                        BinaryPrimitives.ReadUInt16BigEndian(src.Slice(22, 2)),
                        BinaryPrimitives.ReadUInt16BigEndian(src.Slice(24, 2)),
                        BinaryPrimitives.ReadUInt16BigEndian(src.Slice(26, 2)),
                        BinaryPrimitives.ReadUInt16BigEndian(src.Slice(28, 2))));
                    return true;

                case InputPacketType.Key:
                    packet = new ParsedInputPacket(new KeyInputPacket(
                        seq,
                        ts,
                        (KeyInputAction)src[16],
                        src[17],
                        BinaryPrimitives.ReadUInt16BigEndian(src.Slice(18, 2)),
                        BinaryPrimitives.ReadUInt32BigEndian(src.Slice(20, 4))));
                    return true;

                case InputPacketType.Scroll:
                    packet = new ParsedInputPacket(new ScrollInputPacket(
                        seq,
                        ts,
                        BinaryPrimitives.ReadInt16BigEndian(src.Slice(16, 2)),
                        BinaryPrimitives.ReadInt16BigEndian(src.Slice(18, 2)),
                        BinaryPrimitives.ReadUInt16BigEndian(src.Slice(20, 2)),
                        BinaryPrimitives.ReadUInt16BigEndian(src.Slice(22, 2))));
                    return true;

                default:
                    return false;
            }
        }

        // ==================== KDU1 / KDUH UDP Video Framing ====================

        public static void WriteUdpFragmentHeader(
            Span<byte> dest,
            VideoPacketType type,
            VideoPacketFlags flags,
            ushort fragIndex,
            ushort fragCount,
            uint frameSeq,
            long timestampUs)
        {
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(0, 4), UdpVideoMagic);
            dest[4] = (byte)type;
            dest[5] = (byte)flags;
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(6, 2), fragIndex);
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(8, 2), fragCount);
            BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(10, 2), 0);
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(12, 4), frameSeq);
            BinaryPrimitives.WriteInt64BigEndian(dest.Slice(16, 8), timestampUs);
        }

        public static bool TryParseUdpFragmentHeader(ReadOnlySpan<byte> src, out UdpVideoFragmentHeader header)
        {
            header = default;
            if (src.Length < UdpVideoHeaderSize) return false;
            if (BinaryPrimitives.ReadUInt32BigEndian(src.Slice(0, 4)) != UdpVideoMagic) return false;
            var type = (VideoPacketType)src[4];
            var flags = (VideoPacketFlags)src[5];
            ushort fragIndex = BinaryPrimitives.ReadUInt16BigEndian(src.Slice(6, 2));
            ushort fragCount = BinaryPrimitives.ReadUInt16BigEndian(src.Slice(8, 2));
            uint frameSeq = BinaryPrimitives.ReadUInt32BigEndian(src.Slice(12, 4));
            long tsUs = BinaryPrimitives.ReadInt64BigEndian(src.Slice(16, 8));
            if (fragCount == 0 || fragIndex >= fragCount) return false;
            header = new UdpVideoFragmentHeader(type, flags, fragIndex, fragCount, frameSeq, tsUs);
            return true;
        }

        public static byte[] BuildUdpHelloPacket(string sessionToken)
        {
            byte[] tokenBytes = Encoding.UTF8.GetBytes(sessionToken ?? string.Empty);
            byte[] buf = new byte[8 + tokenBytes.Length];
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), UdpHelloMagic);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), (ushort)tokenBytes.Length);
            Buffer.BlockCopy(tokenBytes, 0, buf, 8, tokenBytes.Length);
            return buf;
        }

        public static bool TryParseUdpHelloToken(ReadOnlySpan<byte> pkt, out string token)
        {
            token = string.Empty;
            if (pkt.Length < 8) return false;
            if (BinaryPrimitives.ReadUInt32BigEndian(pkt.Slice(0, 4)) != UdpHelloMagic) return false;
            ushort tokenLen = BinaryPrimitives.ReadUInt16BigEndian(pkt.Slice(6, 2));
            if (8 + tokenLen > pkt.Length) return false;
            token = Encoding.UTF8.GetString(pkt.Slice(8, tokenLen));
            return true;
        }
    }
}
