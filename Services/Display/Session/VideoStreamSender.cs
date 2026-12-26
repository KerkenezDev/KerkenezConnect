using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Services.Display.Protocol;

namespace KerkenezConnect.Services.Display.Session
{
    public interface IVideoStreamSender : IDisposable
    {
        event Action? KeyFrameRecoveryNeeded;
        long DroppedFrames { get; }
        long BytesSent { get; }
        void EnqueueVideo(VideoPacketType type, VideoPacketFlags flags, long timestampUs, byte[] payload);
        void EnqueueCursorPos(int x, int y, bool visible, long timestampUs);
        void EnqueueCursorShape(CapturedCursorShape shape, long timestampUs);
    }

    public readonly record struct OutgoingVideoPacket(
        VideoPacketType Type,
        VideoPacketFlags Flags,
        long TimestampUs,
        byte[] Payload,
        uint Sequence = 0);

    /// <summary>
    /// Dedicated downstream video + cursor writer over TCP with a GOP-safe congestion gate.
    /// Assigns monotonic sequence numbers at enqueue time so drops are always visible to the decoder,
    /// preserves CodecConfig packets, and discards orphan P-frames until a fresh Keyframe arrives.
    /// Cursor packets bypass video drops on their own priority queue.
    /// </summary>
    public sealed class VideoStreamSender : IVideoStreamSender
    {
        private readonly Stream _stream;
        private readonly int _maxVideoQueueDepth;
        private readonly object _videoLock = new();
        private readonly Queue<OutgoingVideoPacket> _videoQueue = new();
        private readonly ConcurrentQueue<OutgoingVideoPacket> _cursorQueue = new();
        private readonly SemaphoreSlim _signal = new(0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _writerTask;

        private bool _dropUntilKeyframe;
        private byte[]? _cachedCodecConfig;
        private VideoPacketFlags _cachedConfigFlags;
        private long _lastKeyFrameReqMs;
        private uint _videoSeq;
        private uint _cursorSeq;
        private long _droppedFrames;
        private long _bytesSent;
        private bool _disposed;

        public event Action? KeyFrameRecoveryNeeded;
        public long DroppedFrames => Interlocked.Read(ref _droppedFrames);
        public long BytesSent => Interlocked.Exchange(ref _bytesSent, 0);

        public VideoStreamSender(Stream stream, int maxVideoQueueDepth = 4)
        {
            _stream = stream;
            _maxVideoQueueDepth = Math.Max(1, maxVideoQueueDepth);
            _writerTask = Task.Run(() => WriterLoopAsync(_cts.Token));
        }

        private void SignalKeyFrameRecoveryThrottled()
        {
            long now = Environment.TickCount64;
            long prev = Interlocked.Read(ref _lastKeyFrameReqMs);
            if (now - prev >= 120 && Interlocked.CompareExchange(ref _lastKeyFrameReqMs, now, prev) == prev)
            {
                KeyFrameRecoveryNeeded?.Invoke();
            }
        }

        public void EnqueueVideo(VideoPacketType type, VideoPacketFlags flags, long timestampUs, byte[] payload)
        {
            if (_disposed) return;

            if (type == VideoPacketType.CodecConfig)
            {
                lock (_videoLock)
                {
                    if (payload.Length > 0)
                    {
                        _cachedCodecConfig = payload;
                        _cachedConfigFlags = flags;
                    }
                    _videoQueue.Enqueue(new OutgoingVideoPacket(type, flags, timestampUs, payload, 0));
                }
                _signal.Release();
                return;
            }

            bool isKey = type == VideoPacketType.VideoFrame && flags.HasFlag(VideoPacketFlags.Keyframe);
            uint seq = Interlocked.Increment(ref _videoSeq);
            bool requestRecovery = false;
            int addedCount = 0;

            lock (_videoLock)
            {
                if (_dropUntilKeyframe && !isKey)
                {
                    Interlocked.Increment(ref _droppedFrames);
                    requestRecovery = true;
                }
                else if (isKey)
                {
                    bool wasDropping = _dropUntilKeyframe;
                    _dropUntilKeyframe = false;

                    if (_videoQueue.Count > 0)
                    {
                        var kept = new List<OutgoingVideoPacket>();
                        while (_videoQueue.Count > 0)
                        {
                            var q = _videoQueue.Dequeue();
                            if (q.Type == VideoPacketType.CodecConfig)
                            {
                                kept.Add(q);
                            }
                            else
                            {
                                Interlocked.Increment(ref _droppedFrames);
                            }
                        }
                        foreach (var k in kept) _videoQueue.Enqueue(k);
                    }

                    if (wasDropping && _cachedCodecConfig is { Length: > 0 } cfg && !HasQueuedCodecConfigLocked())
                    {
                        _videoQueue.Enqueue(new OutgoingVideoPacket(VideoPacketType.CodecConfig, _cachedConfigFlags, timestampUs, cfg, 0));
                        addedCount++;
                    }

                    _videoQueue.Enqueue(new OutgoingVideoPacket(type, flags, timestampUs, payload, seq));
                    addedCount++;
                }
                else
                {
                    int queuedVideoFrames = 0;
                    foreach (var q in _videoQueue)
                    {
                        if (q.Type == VideoPacketType.VideoFrame) queuedVideoFrames++;
                    }

                    if (queuedVideoFrames >= _maxVideoQueueDepth)
                    {
                        var kept = new List<OutgoingVideoPacket>();
                        while (_videoQueue.Count > 0)
                        {
                            var q = _videoQueue.Dequeue();
                            if (q.Type == VideoPacketType.CodecConfig)
                            {
                                kept.Add(q);
                            }
                            else
                            {
                                Interlocked.Increment(ref _droppedFrames);
                            }
                        }
                        foreach (var k in kept) _videoQueue.Enqueue(k);

                        Interlocked.Increment(ref _droppedFrames);
                        _dropUntilKeyframe = true;
                        requestRecovery = true;
                    }
                    else
                    {
                        _videoQueue.Enqueue(new OutgoingVideoPacket(type, flags, timestampUs, payload, seq));
                        addedCount++;
                    }
                }
            }

            for (int i = 0; i < addedCount; i++)
            {
                _signal.Release();
            }

            if (requestRecovery)
            {
                SignalKeyFrameRecoveryThrottled();
            }
        }

        private bool HasQueuedCodecConfigLocked()
        {
            foreach (var q in _videoQueue)
            {
                if (q.Type == VideoPacketType.CodecConfig) return true;
            }
            return false;
        }

        public void EnqueueCursorPos(int x, int y, bool visible, long timestampUs)
        {
            if (_disposed) return;
            byte[] payload = new byte[DisplayProtocolCodec.CursorPosPayloadSize];
            DisplayProtocolCodec.WriteCursorPosPayload(payload, x, y, visible);
            VideoPacketFlags flags = visible ? VideoPacketFlags.CursorVisible : VideoPacketFlags.None;
            // Coalesce stale cursor positions by draining previous CursorPos if queue grows
            if (_cursorQueue.Count > 4)
            {
                while (_cursorQueue.TryPeek(out var head) && head.Type == VideoPacketType.CursorPos && _cursorQueue.Count > 1)
                {
                    _cursorQueue.TryDequeue(out _);
                }
            }
            _cursorQueue.Enqueue(new OutgoingVideoPacket(VideoPacketType.CursorPos, flags, timestampUs, payload));
            _signal.Release();
        }

        public void EnqueueCursorShape(CapturedCursorShape shape, long timestampUs)
        {
            if (_disposed) return;
            byte[] payload = new byte[DisplayProtocolCodec.CursorShapeHeaderSize + shape.Pixels.Length];
            DisplayProtocolCodec.WriteCursorShapeHeader(payload, shape.Width, shape.Height, shape.HotX, shape.HotY, shape.ShapeType, shape.Pitch);
            Buffer.BlockCopy(shape.Pixels, 0, payload, DisplayProtocolCodec.CursorShapeHeaderSize, shape.Pixels.Length);
            _cursorQueue.Enqueue(new OutgoingVideoPacket(VideoPacketType.CursorShape, VideoPacketFlags.None, timestampUs, payload));
            _signal.Release();
        }

        private async Task WriterLoopAsync(CancellationToken ct)
        {
            byte[] header = new byte[DisplayProtocolCodec.VideoHeaderSize];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await _signal.WaitAsync(ct).ConfigureAwait(false);

                    // Priority 1: Always flush cursor packets immediately
                    while (_cursorQueue.TryDequeue(out var cur))
                    {
                        uint seq = Interlocked.Increment(ref _cursorSeq);
                        DisplayProtocolCodec.WriteVideoHeader(header, cur.Type, cur.Flags, seq, cur.TimestampUs, cur.Payload.Length);
                        await _stream.WriteAsync(header, ct).ConfigureAwait(false);
                        await _stream.WriteAsync(cur.Payload, ct).ConfigureAwait(false);
                        Interlocked.Add(ref _bytesSent, header.Length + cur.Payload.Length);
                    }

                    // Priority 2: Send next queued video packet (sequence already assigned at enqueue time)
                    OutgoingVideoPacket vid;
                    bool hasVid;
                    lock (_videoLock)
                    {
                        hasVid = _videoQueue.TryDequeue(out vid);
                    }
                    if (hasVid)
                    {
                        uint seq = vid.Type == VideoPacketType.VideoFrame ? vid.Sequence : 0;
                        DisplayProtocolCodec.WriteVideoHeader(header, vid.Type, vid.Flags, seq, vid.TimestampUs, vid.Payload.Length);
                        await _stream.WriteAsync(header, ct).ConfigureAwait(false);
                        await _stream.WriteAsync(vid.Payload, ct).ConfigureAwait(false);
                        Interlocked.Add(ref _bytesSent, header.Length + vid.Payload.Length);
                    }
                }
            }
            catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch { }
            try { _writerTask.Wait(500); } catch { }
            try { _cts.Dispose(); } catch { }
            try { _signal.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Low-latency UDP datagram video sender (KDU1 fragmentation + KDUH session hello handshake).
    /// Repeats cached CodecConfig before every Keyframe so packet loss never strands the decoder without SPS/PPS/VPS.
    /// </summary>
    public sealed class UdpVideoStreamSender : IVideoStreamSender
    {
        private readonly UdpClient _udp;
        private readonly string _sessionToken;
        private readonly int _maxVideoQueueDepth;
        private readonly object _videoLock = new();
        private readonly Queue<OutgoingVideoPacket> _videoQueue = new();
        private readonly ConcurrentQueue<OutgoingVideoPacket> _cursorQueue = new();
        private readonly SemaphoreSlim _signal = new(0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _recvTask;
        private readonly Task _writerTask;

        private volatile IPEndPoint? _peerEndPoint;
        private bool _dropUntilKeyframe;
        private byte[]? _cachedCodecConfig;
        private VideoPacketFlags _cachedConfigFlags;
        private long _lastKeyFrameReqMs;
        private uint _frameSeq;
        private long _droppedFrames;
        private long _bytesSent;
        private bool _disposed;

        public event Action? KeyFrameRecoveryNeeded;
        public long DroppedFrames => Interlocked.Read(ref _droppedFrames);
        public long BytesSent => Interlocked.Exchange(ref _bytesSent, 0);
        public bool HasPeer => _peerEndPoint != null;

        public UdpVideoStreamSender(UdpClient udp, string sessionToken, int maxVideoQueueDepth = 2, IPEndPoint? initialPeer = null)
        {
            _udp = udp;
            _sessionToken = sessionToken ?? string.Empty;
            _maxVideoQueueDepth = Math.Max(1, maxVideoQueueDepth);
            _peerEndPoint = initialPeer;
            try { _udp.Client.SendBufferSize = 2 * 1024 * 1024; } catch { }
            _recvTask = Task.Run(() => ReceiveHelloLoopAsync(_cts.Token));
            _writerTask = Task.Run(() => WriterLoopAsync(_cts.Token));
        }

        private void SignalKeyFrameRecoveryThrottled()
        {
            long now = Environment.TickCount64;
            long prev = Interlocked.Read(ref _lastKeyFrameReqMs);
            if (now - prev >= 120 && Interlocked.CompareExchange(ref _lastKeyFrameReqMs, now, prev) == prev)
            {
                KeyFrameRecoveryNeeded?.Invoke();
            }
        }

        public void EnqueueVideo(VideoPacketType type, VideoPacketFlags flags, long timestampUs, byte[] payload)
        {
            if (_disposed) return;

            if (type == VideoPacketType.CodecConfig)
            {
                lock (_videoLock)
                {
                    if (payload.Length > 0)
                    {
                        _cachedCodecConfig = payload;
                        _cachedConfigFlags = flags;
                    }
                    _videoQueue.Enqueue(new OutgoingVideoPacket(type, flags, timestampUs, payload));
                }
                _signal.Release();
                return;
            }

            bool isKey = type == VideoPacketType.VideoFrame && flags.HasFlag(VideoPacketFlags.Keyframe);
            bool requestRecovery = false;
            bool enqueued = false;

            lock (_videoLock)
            {
                if (_dropUntilKeyframe && !isKey)
                {
                    Interlocked.Increment(ref _droppedFrames);
                    requestRecovery = true;
                }
                else if (isKey)
                {
                    _dropUntilKeyframe = false;
                    if (_videoQueue.Count > 0)
                    {
                        var kept = new List<OutgoingVideoPacket>();
                        while (_videoQueue.Count > 0)
                        {
                            var q = _videoQueue.Dequeue();
                            if (q.Type == VideoPacketType.CodecConfig) kept.Add(q);
                            else Interlocked.Increment(ref _droppedFrames);
                        }
                        foreach (var k in kept) _videoQueue.Enqueue(k);
                    }
                    _videoQueue.Enqueue(new OutgoingVideoPacket(type, flags, timestampUs, payload));
                    enqueued = true;
                }
                else
                {
                    int queuedVideoFrames = 0;
                    foreach (var q in _videoQueue)
                    {
                        if (q.Type == VideoPacketType.VideoFrame) queuedVideoFrames++;
                    }
                    if (queuedVideoFrames >= _maxVideoQueueDepth)
                    {
                        var kept = new List<OutgoingVideoPacket>();
                        while (_videoQueue.Count > 0)
                        {
                            var q = _videoQueue.Dequeue();
                            if (q.Type == VideoPacketType.CodecConfig) kept.Add(q);
                            else Interlocked.Increment(ref _droppedFrames);
                        }
                        foreach (var k in kept) _videoQueue.Enqueue(k);
                        Interlocked.Increment(ref _droppedFrames);
                        _dropUntilKeyframe = true;
                        requestRecovery = true;
                    }
                    else
                    {
                        _videoQueue.Enqueue(new OutgoingVideoPacket(type, flags, timestampUs, payload));
                        enqueued = true;
                    }
                }
            }

            if (enqueued) _signal.Release();
            if (requestRecovery) SignalKeyFrameRecoveryThrottled();
        }

        public void EnqueueCursorPos(int x, int y, bool visible, long timestampUs)
        {
            if (_disposed) return;
            byte[] payload = new byte[DisplayProtocolCodec.CursorPosPayloadSize];
            DisplayProtocolCodec.WriteCursorPosPayload(payload, x, y, visible);
            VideoPacketFlags flags = visible ? VideoPacketFlags.CursorVisible : VideoPacketFlags.None;
            if (_cursorQueue.Count > 4)
            {
                while (_cursorQueue.TryPeek(out var head) && head.Type == VideoPacketType.CursorPos && _cursorQueue.Count > 1)
                {
                    _cursorQueue.TryDequeue(out _);
                }
            }
            _cursorQueue.Enqueue(new OutgoingVideoPacket(VideoPacketType.CursorPos, flags, timestampUs, payload));
            _signal.Release();
        }

        public void EnqueueCursorShape(CapturedCursorShape shape, long timestampUs)
        {
            if (_disposed) return;
            byte[] payload = new byte[DisplayProtocolCodec.CursorShapeHeaderSize + shape.Pixels.Length];
            DisplayProtocolCodec.WriteCursorShapeHeader(payload, shape.Width, shape.Height, shape.HotX, shape.HotY, shape.ShapeType, shape.Pitch);
            Buffer.BlockCopy(shape.Pixels, 0, payload, DisplayProtocolCodec.CursorShapeHeaderSize, shape.Pixels.Length);
            _cursorQueue.Enqueue(new OutgoingVideoPacket(VideoPacketType.CursorShape, VideoPacketFlags.None, timestampUs, payload));
            _signal.Release();
        }

        private async Task ReceiveHelloLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var res = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
                    if (DisplayProtocolCodec.TryParseUdpHelloToken(res.Buffer, out string token) &&
                        (string.IsNullOrEmpty(_sessionToken) || string.Equals(token, _sessionToken, StringComparison.Ordinal)))
                    {
                        bool first = _peerEndPoint == null;
                        _peerEndPoint = res.RemoteEndPoint;
                        if (first)
                        {
                            KeyFrameRecoveryNeeded?.Invoke();
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch { }
            }
        }

        private async Task WriterLoopAsync(CancellationToken ct)
        {
            byte[] pktBuf = new byte[DisplayProtocolCodec.UdpVideoHeaderSize + DisplayProtocolCodec.UdpMaxFragmentPayload];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await _signal.WaitAsync(ct).ConfigureAwait(false);
                    var peer = _peerEndPoint;
                    if (peer == null) continue;

                    while (_cursorQueue.TryDequeue(out var cur))
                    {
                        SendFragmented(peer, cur.Type, cur.Flags, cur.TimestampUs, cur.Payload, pktBuf);
                    }

                    OutgoingVideoPacket vid;
                    bool hasVid;
                    lock (_videoLock)
                    {
                        hasVid = _videoQueue.TryDequeue(out vid);
                    }
                    if (hasVid)
                    {
                        if (vid.Type == VideoPacketType.CodecConfig)
                        {
                            // Send initial codec config twice for UDP resilience
                            SendFragmented(peer, vid.Type, vid.Flags, vid.TimestampUs, vid.Payload, pktBuf);
                            SendFragmented(peer, vid.Type, vid.Flags, vid.TimestampUs, vid.Payload, pktBuf);
                        }
                        else
                        {
                            if (vid.Type == VideoPacketType.VideoFrame &&
                                vid.Flags.HasFlag(VideoPacketFlags.Keyframe) &&
                                _cachedCodecConfig is { Length: > 0 } cfg)
                            {
                                SendFragmented(peer, VideoPacketType.CodecConfig, _cachedConfigFlags, vid.TimestampUs, cfg, pktBuf);
                            }
                            SendFragmented(peer, vid.Type, vid.Flags, vid.TimestampUs, vid.Payload, pktBuf);
                        }
                    }
                }
            }
            catch { }
        }

        private void SendFragmented(
            IPEndPoint peer,
            VideoPacketType type,
            VideoPacketFlags flags,
            long timestampUs,
            byte[] payload,
            byte[] pktBuf)
        {
            uint seq = Interlocked.Increment(ref _frameSeq);
            int maxFrag = DisplayProtocolCodec.UdpMaxFragmentPayload;
            int totalLen = payload.Length;
            int fragCount = Math.Max(1, (totalLen + maxFrag - 1) / maxFrag);
            if (fragCount > ushort.MaxValue) return;

            for (int i = 0; i < fragCount; i++)
            {
                int offset = i * maxFrag;
                int chunkLen = Math.Min(maxFrag, totalLen - offset);
                DisplayProtocolCodec.WriteUdpFragmentHeader(
                    pktBuf.AsSpan(0, DisplayProtocolCodec.UdpVideoHeaderSize),
                    type,
                    flags,
                    (ushort)i,
                    (ushort)fragCount,
                    seq,
                    timestampUs);
                if (chunkLen > 0)
                {
                    Buffer.BlockCopy(payload, offset, pktBuf, DisplayProtocolCodec.UdpVideoHeaderSize, chunkLen);
                }
                int datagramLen = DisplayProtocolCodec.UdpVideoHeaderSize + chunkLen;
                try
                {
                    _udp.Send(pktBuf, datagramLen, peer);
                    Interlocked.Add(ref _bytesSent, datagramLen);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch { }
            try { _udp.Close(); } catch { }
            try { _writerTask.Wait(500); } catch { }
            try { _recvTask.Wait(300); } catch { }
            try { _cts.Dispose(); } catch { }
            try { _signal.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Stateful KDU1 fragment reassembler used for verification/testing and loss detection.
    /// </summary>
    public sealed class UdpVideoReassembler
    {
        private long _asmSeq = -1;
        private VideoPacketType _asmType;
        private VideoPacketFlags _asmFlags;
        private long _asmTsUs;
        private int _asmFragCount;
        private int _asmReceived;
        private int _asmTotalBytes;
        private byte[]?[] _parts = Array.Empty<byte[]?>();
        private bool[] _seen = Array.Empty<bool>();

        public bool ProcessDatagram(ReadOnlySpan<byte> datagram, out OutgoingVideoPacket completed, out bool lossDetected)
        {
            completed = default;
            lossDetected = false;
            if (!DisplayProtocolCodec.TryParseUdpFragmentHeader(datagram, out var hdr))
            {
                return false;
            }

            var payloadSpan = datagram.Slice(DisplayProtocolCodec.UdpVideoHeaderSize);
            if (hdr.FrameSequence < _asmSeq && _asmSeq >= 0 && hdr.Type == VideoPacketType.VideoFrame)
            {
                return false;
            }

            if (hdr.FragCount == 1)
            {
                if (hdr.Type == VideoPacketType.VideoFrame && _asmSeq >= 0 && hdr.FrameSequence > _asmSeq)
                {
                    lossDetected = true;
                    Reset();
                }
                completed = new OutgoingVideoPacket(hdr.Type, hdr.Flags, hdr.TimestampUs, payloadSpan.ToArray());
                return true;
            }

            if (_asmSeq != hdr.FrameSequence)
            {
                if (_asmSeq >= 0 && _asmReceived < _asmFragCount && _asmType == VideoPacketType.VideoFrame)
                {
                    lossDetected = true;
                }
                _asmSeq = hdr.FrameSequence;
                _asmType = hdr.Type;
                _asmFlags = hdr.Flags;
                _asmTsUs = hdr.TimestampUs;
                _asmFragCount = hdr.FragCount;
                _asmReceived = 0;
                _asmTotalBytes = 0;
                _parts = new byte[hdr.FragCount][];
                _seen = new bool[hdr.FragCount];
            }

            if (hdr.FragIndex < _asmFragCount && !_seen[hdr.FragIndex])
            {
                byte[] copy = payloadSpan.ToArray();
                _seen[hdr.FragIndex] = true;
                _parts[hdr.FragIndex] = copy;
                _asmReceived++;
                _asmTotalBytes += copy.Length;

                if (_asmReceived == _asmFragCount)
                {
                    byte[] assembled = new byte[_asmTotalBytes];
                    int off = 0;
                    for (int i = 0; i < _asmFragCount; i++)
                    {
                        var part = _parts[i];
                        if (part == null) continue;
                        Buffer.BlockCopy(part, 0, assembled, off, part.Length);
                        off += part.Length;
                    }
                    completed = new OutgoingVideoPacket(_asmType, _asmFlags, _asmTsUs, assembled);
                    Reset();
                    return true;
                }
            }

            return false;
        }

        private void Reset()
        {
            _asmSeq = -1;
            _asmFragCount = 0;
            _asmReceived = 0;
            _asmTotalBytes = 0;
            _parts = Array.Empty<byte[]?>();
            _seen = Array.Empty<bool>();
        }
    }
}
