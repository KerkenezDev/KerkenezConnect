using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Rclone
{
    /// <summary>
    /// Zero-reflection 4-byte big-endian length-prefixed JSON control frame codec for krcl/1.
    /// </summary>
    public static class RcloneProtocolCodec
    {
        public const int MaxControlFrameBytes = 1024 * 1024; // 1 MB

        public static async Task WriteEnvelopeAsync(Stream stream, RcloneControlEnvelope envelope, CancellationToken ct = default)
        {
            byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, ConnectJsonContext.Default.RcloneControlEnvelope);
            if (jsonBytes.Length == 0 || jsonBytes.Length > MaxControlFrameBytes)
            {
                throw new InvalidDataException($"Rclone control frame exceeds max size ({jsonBytes.Length} bytes).");
            }

            byte[] lenPrefix = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(lenPrefix, (uint)jsonBytes.Length);
            await stream.WriteAsync(lenPrefix, ct).ConfigureAwait(false);
            await stream.WriteAsync(jsonBytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        public static async Task<RcloneControlEnvelope?> ReadEnvelopeAsync(Stream stream, CancellationToken ct = default)
        {
            byte[] lenPrefix = new byte[4];
            if (!await ReadExactAsync(stream, lenPrefix, ct).ConfigureAwait(false))
            {
                return null;
            }

            uint length = BinaryPrimitives.ReadUInt32BigEndian(lenPrefix);
            if (length == 0 || length > MaxControlFrameBytes)
            {
                throw new InvalidDataException($"Invalid krcl/1 control frame length: {length}");
            }

            byte[] jsonBytes = new byte[length];
            if (!await ReadExactAsync(stream, jsonBytes, ct).ConfigureAwait(false))
            {
                return null;
            }

            return JsonSerializer.Deserialize(jsonBytes, ConnectJsonContext.Default.RcloneControlEnvelope);
        }

        public static RcloneControlEnvelope PackEnvelope<T>(string type, T payload, JsonTypeInfo<T> typeInfo, string? sessionId = null)
        {
            return new RcloneControlEnvelope
            {
                ProtocolVersion = RcloneProtocolConstants.ProtocolVersion,
                Type = type,
                SessionId = sessionId,
                Payload = JsonSerializer.SerializeToElement(payload, typeInfo)
            };
        }

        public static T? UnpackPayload<T>(RcloneControlEnvelope envelope, JsonTypeInfo<T> typeInfo)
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
                    return offset == 0 ? false : throw new EndOfStreamException("Unexpected end of stream while reading krcl/1 frame.");
                }
                offset += read;
            }
            return true;
        }
    }
}
