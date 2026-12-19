using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace KerkenezConnect.Services.NearbyShare.QuickShare
{
    /// <summary>
    /// Minimal clean-room Protocol Buffers wire encoder (zero external dependencies).
    /// Supports Varint (0), Fixed64 (1), LengthDelimited (2), and Fixed32 (5).
    /// </summary>
    internal sealed class ProtoWriter
    {
        public const int WireVarint = 0;
        public const int WireFixed64 = 1;
        public const int WireLengthDelimited = 2;
        public const int WireFixed32 = 5;

        private readonly MemoryStream _stream = new();

        public void WriteTag(int fieldNumber, int wireType)
        {
            if (fieldNumber <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(fieldNumber));
            }
            WriteRawVarint(((ulong)(uint)fieldNumber << 3) | (uint)(wireType & 0x7));
        }

        public void WriteVarint(int fieldNumber, ulong value)
        {
            WriteTag(fieldNumber, WireVarint);
            WriteRawVarint(value);
        }

        public void WriteInt32(int fieldNumber, int value)
        {
            WriteTag(fieldNumber, WireVarint);
            // Negative int32 values are sign-extended to 64-bit two's complement varint per Protobuf spec.
            WriteRawVarint(unchecked((ulong)(long)value));
        }

        public void WriteUInt32(int fieldNumber, uint value)
        {
            WriteTag(fieldNumber, WireVarint);
            WriteRawVarint(value);
        }

        public void WriteInt64(int fieldNumber, long value)
        {
            WriteTag(fieldNumber, WireVarint);
            WriteRawVarint(unchecked((ulong)value));
        }

        public void WriteBool(int fieldNumber, bool value)
        {
            WriteTag(fieldNumber, WireVarint);
            _stream.WriteByte(value ? (byte)1 : (byte)0);
        }

        public void WriteBytes(int fieldNumber, ReadOnlySpan<byte> data)
        {
            WriteTag(fieldNumber, WireLengthDelimited);
            WriteRawVarint((ulong)(uint)data.Length);
            if (!data.IsEmpty)
            {
                _stream.Write(data);
            }
        }

        public void WriteString(int fieldNumber, string value)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value ?? string.Empty);
            WriteBytes(fieldNumber, utf8);
        }

        public void WriteMessage(int fieldNumber, Action<ProtoWriter> build)
        {
            var nested = new ProtoWriter();
            build(nested);
            byte[] bytes = nested.ToArray();
            WriteBytes(fieldNumber, bytes);
        }

        public void WritePackedVarints(int fieldNumber, IReadOnlyList<int> values)
        {
            if (values == null || values.Count == 0) return;
            var nested = new ProtoWriter();
            for (int i = 0; i < values.Count; i++)
            {
                nested.WriteRawVarint(unchecked((ulong)(long)values[i]));
            }
            WriteBytes(fieldNumber, nested.ToArray());
        }

        public void WriteRawVarint(ulong value)
        {
            while (value >= 0x80)
            {
                _stream.WriteByte((byte)((value & 0x7F) | 0x80));
                value >>= 7;
            }
            _stream.WriteByte((byte)value);
        }

        public byte[] ToArray() => _stream.ToArray();
    }

    /// <summary>
    /// Minimal clean-room Protocol Buffers wire decoder with strict bounds validation.
    /// </summary>
    internal struct ProtoReader
    {
        private readonly ReadOnlyMemory<byte> _buffer;
        private int _offset;

        public ProtoReader(ReadOnlyMemory<byte> buffer)
        {
            _buffer = buffer;
            _offset = 0;
        }

        public bool IsEnd => _offset >= _buffer.Length;

        public bool TryReadTag(out int fieldNumber, out int wireType)
        {
            if (_offset >= _buffer.Length)
            {
                fieldNumber = 0;
                wireType = 0;
                return false;
            }

            ulong tag = ReadRawVarint();
            if (tag == 0)
            {
                throw new InvalidDataException("Invalid protobuf tag 0.");
            }

            ulong rawField = tag >> 3;
            if (rawField == 0 || rawField > int.MaxValue)
            {
                throw new InvalidDataException($"Invalid protobuf field number: {rawField}.");
            }

            fieldNumber = (int)rawField;
            wireType = (int)(tag & 0x7);
            return true;
        }

        public ulong ReadVarint() => ReadRawVarint();

        public int ReadInt32() => unchecked((int)ReadRawVarint());

        public uint ReadUInt32() => unchecked((uint)ReadRawVarint());

        public long ReadInt64() => unchecked((long)ReadRawVarint());

        public bool ReadBool() => ReadRawVarint() != 0;

        public ReadOnlyMemory<byte> ReadBytes()
        {
            ulong lenU64 = ReadRawVarint();
            if (lenU64 > int.MaxValue)
            {
                throw new InvalidDataException("Protobuf length-delimited field exceeds maximum int32 size.");
            }

            int len = (int)lenU64;
            int remaining = _buffer.Length - _offset;
            if (len < 0 || len > remaining)
            {
                throw new InvalidDataException($"Truncated protobuf length-delimited field (need {len} bytes, have {remaining}).");
            }

            var slice = _buffer.Slice(_offset, len);
            _offset += len;
            return slice;
        }

        public string ReadString()
        {
            var bytes = ReadBytes();
            return Encoding.UTF8.GetString(bytes.Span);
        }

        public void SkipField(int wireType)
        {
            switch (wireType)
            {
                case ProtoWriter.WireVarint:
                    _ = ReadRawVarint();
                    break;
                case ProtoWriter.WireFixed64:
                    EnsureRemaining(8);
                    _offset += 8;
                    break;
                case ProtoWriter.WireLengthDelimited:
                    _ = ReadBytes();
                    break;
                case ProtoWriter.WireFixed32:
                    EnsureRemaining(4);
                    _offset += 4;
                    break;
                default:
                    throw new InvalidDataException($"Unsupported protobuf wire type: {wireType}.");
            }
        }

        private ulong ReadRawVarint()
        {
            ulong result = 0;
            int shift = 0;
            ReadOnlySpan<byte> span = _buffer.Span;

            while (true)
            {
                if (_offset >= span.Length)
                {
                    throw new InvalidDataException("Truncated protobuf varint.");
                }

                byte b = span[_offset++];
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return result;
                }

                shift += 7;
                if (shift >= 70)
                {
                    throw new InvalidDataException("Protobuf varint exceeds 10 bytes.");
                }
            }
        }

        private void EnsureRemaining(int count)
        {
            if (_buffer.Length - _offset < count)
            {
                throw new InvalidDataException($"Truncated protobuf fixed field (need {count} bytes, have {_buffer.Length - _offset}).");
            }
        }
    }
}
