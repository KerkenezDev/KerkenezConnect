using System;
using System.Buffers;
using System.IO.Pipelines;
using System.Net.Security;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;

namespace KerkenezConnect.Network
{
    public class TlsPacketChannel : IAsyncDisposable
    {
        private readonly SslStream _sslStream;
        private readonly PipeReader _pipeReader;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private ArrayBufferWriter<byte> _writeBuffer = new(1024);
        private readonly Utf8JsonWriter _utf8Writer;
        private int _faulted;
        private bool _disposed;

        public event Action<string, JsonElement, long, long?, int?>? PacketReceived;
        public event Action<Exception?>? ChannelFaulted;

        private void RaiseChannelFaulted(Exception? ex)
        {
            if (Interlocked.Exchange(ref _faulted, 1) == 0)
            {
                ChannelFaulted?.Invoke(ex);
            }
        }

        public TlsPacketChannel(SslStream sslStream)
        {
            _sslStream = sslStream;
            _pipeReader = PipeReader.Create(_sslStream, new StreamPipeReaderOptions(bufferSize: 4096, leaveOpen: true));
            _utf8Writer = new Utf8JsonWriter(_writeBuffer, new JsonWriterOptions { SkipValidation = true });
        }

        public async Task StartReadingLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested && !_disposed)
                {
                    ReadResult result = await _pipeReader.ReadAsync(ct);
                    ReadOnlySequence<byte> buffer = result.Buffer;

                    while (TryReadLine(ref buffer, out ReadOnlySequence<byte> line))
                    {
                        ProcessLine(line);
                    }

                    _pipeReader.AdvanceTo(buffer.Start, buffer.End);

                    if (result.IsCompleted)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Clean cancellation - do not raise ChannelFaulted
                return;
            }
            catch (Exception ex)
            {
                RaiseChannelFaulted(ex);
                return;
            }

            if (!ct.IsCancellationRequested && !_disposed)
            {
                RaiseChannelFaulted(null);
            }
        }

        private static bool TryReadLine(ref ReadOnlySequence<byte> buffer, out ReadOnlySequence<byte> line)
        {
            SequencePosition? position = buffer.PositionOf((byte)'\n');
            if (position == null)
            {
                line = default;
                return false;
            }

            line = buffer.Slice(0, position.Value);
            buffer = buffer.Slice(buffer.GetPosition(1, position.Value));
            return true;
        }

        private void ProcessLine(ReadOnlySequence<byte> line)
        {
            try
            {
                if (line.Length > 0 && line.Slice(line.Length - 1).FirstSpan[0] == (byte)'\r')
                {
                    line = line.Slice(0, line.Length - 1);
                }

                if (line.IsEmpty) return;

                // Dispose JsonDocument to immediately return its rented ArrayPool buffer
                using var jsonDoc = JsonDocument.Parse(line);
                var root = jsonDoc.RootElement;

                if (root.TryGetProperty("type", out var typeProp) &&
                    root.TryGetProperty("body", out var bodyProp))
                {
                    string packetType = typeProp.GetString() ?? "";
                    long packetId = root.TryGetProperty("id", out var idProp) && idProp.TryGetInt64(out var id) ? id : 0;
                    long? payloadSize = root.TryGetProperty("payloadSize", out var psProp) && psProp.TryGetInt64(out var ps) ? ps : null;
                    int? payloadPort = null;
                    if (root.TryGetProperty("payloadTransferInfo", out var ptiProp) && ptiProp.ValueKind == JsonValueKind.Object)
                    {
                        if (ptiProp.TryGetProperty("port", out var portProp) && portProp.TryGetInt32(out var port))
                        {
                            payloadPort = port;
                        }
                    }

                    PacketReceived?.Invoke(packetType, bodyProp.Clone(), packetId, payloadSize, payloadPort);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[TlsPacketChannel] Line parse error: {ex.Message}");
            }
        }

        public async Task SendPacketAsync<T>(string packetType, T body, CancellationToken ct = default, long? payloadSize = null, int? payloadPort = null)
        {
            if (_disposed) return;

            var packet = new NetworkPacket<T>
            {
                Id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Type = packetType,
                Body = body,
                PayloadSize = payloadSize,
                PayloadTransferInfo = payloadPort.HasValue ? new PayloadTransferInfo { Port = payloadPort.Value } : null
            };

            await _writeLock.WaitAsync(ct);
            try
            {
                _writeBuffer.Clear();
                _utf8Writer.Reset(_writeBuffer);
                JsonSerializer.Serialize(_utf8Writer, packet, typeof(NetworkPacket<T>), ConnectJsonContext.Default);
                _utf8Writer.Flush();

                var span = _writeBuffer.GetSpan(1);
                span[0] = (byte)'\n';
                _writeBuffer.Advance(1);

                await _sslStream.WriteAsync(_writeBuffer.WrittenMemory, ct);
                await _sslStream.FlushAsync(ct);

                // Reclaim buffer if a large packet expanded capacity beyond 16KB
                if (_writeBuffer.Capacity > 16384)
                {
                    _writeBuffer = new ArrayBufferWriter<byte>(1024);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RaiseChannelFaulted(ex);
                throw;
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task SendRawPacketAsync(string jsonWithNewline, CancellationToken ct = default)
        {
            if (_disposed) return;

            byte[] bytes = Encoding.UTF8.GetBytes(jsonWithNewline);

            await _writeLock.WaitAsync(ct);
            try
            {
                await _sslStream.WriteAsync(bytes, ct);
                await _sslStream.FlushAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RaiseChannelFaulted(ex);
                throw;
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                await _pipeReader.CompleteAsync();
            }
            catch { }

            try
            {
                await _utf8Writer.DisposeAsync();
            }
            catch { }

            try
            {
                await _sslStream.DisposeAsync();
            }
            catch { }

            _writeLock.Dispose();
        }
    }
}

