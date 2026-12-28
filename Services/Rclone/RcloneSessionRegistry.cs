using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Rclone
{
    public sealed class RcloneSessionBinding : IDisposable
    {
        private readonly object _metricsLock = new();
        private long _bytesSent;
        private long _bytesReceived;
        private int _activeSocketCount;
        private long _lastSampleBytes;
        private long _lastSampleTicks = Stopwatch.GetTimestamp();
        private long _currentBytesPerSec;
        private string? _reportedCurrentFile;
        private double? _reportedPercent;

        public string SessionId { get; }
        public string PeerDeviceId { get; }
        public string PeerName { get; set; } = string.Empty;
        public string ShareId { get; }
        public string ShareName { get; set; } = string.Empty;
        public long CreatedAtUnixMs { get; }
        public CancellationTokenSource Cts { get; } = new();

        public long BytesSent => Interlocked.Read(ref _bytesSent);
        public long BytesReceived => Interlocked.Read(ref _bytesReceived);
        public int ActiveSocketCount => Volatile.Read(ref _activeSocketCount);

        public RcloneSessionBinding(string sessionId, string peerDeviceId, string shareId, string peerName = "", string shareName = "")
        {
            SessionId = sessionId;
            PeerDeviceId = peerDeviceId;
            ShareId = shareId;
            PeerName = peerName;
            ShareName = shareName;
            CreatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        public void IncrementSocket() => Interlocked.Increment(ref _activeSocketCount);

        public int DecrementSocket()
        {
            int v = Interlocked.Decrement(ref _activeSocketCount);
            if (v < 0)
            {
                Interlocked.Exchange(ref _activeSocketCount, 0);
                return 0;
            }
            return v;
        }

        public void RecordBytesSent(long count)
        {
            if (count > 0) Interlocked.Add(ref _bytesSent, count);
        }

        public void RecordBytesReceived(long count)
        {
            if (count > 0) Interlocked.Add(ref _bytesReceived, count);
        }

        public void UpdateHeartbeat(string? currentFile, double percent, long? bytesPerSec = null)
        {
            lock (_metricsLock)
            {
                if (!string.IsNullOrWhiteSpace(currentFile)) _reportedCurrentFile = currentFile;
                _reportedPercent = Math.Clamp(percent, 0.0, 100.0);
                if (bytesPerSec.HasValue && bytesPerSec.Value >= 0)
                {
                    _currentBytesPerSec = bytesPerSec.Value;
                }
            }
        }

        public RcloneActivePeerSessionDto ToDto()
        {
            long bps;
            string? curFile;
            double? pct;
            lock (_metricsLock)
            {
                long now = Stopwatch.GetTimestamp();
                double elapsed = (now - _lastSampleTicks) / (double)Stopwatch.Frequency;
                if (elapsed >= 0.4)
                {
                    long total = Interlocked.Read(ref _bytesSent) + Interlocked.Read(ref _bytesReceived);
                    long delta = total - _lastSampleBytes;
                    if (delta > 0)
                    {
                        _currentBytesPerSec = (long)(delta / elapsed);
                    }
                    else if (ActiveSocketCount == 0)
                    {
                        _currentBytesPerSec = 0;
                    }
                    _lastSampleBytes = total;
                    _lastSampleTicks = now;
                }

                bps = _currentBytesPerSec;
                curFile = _reportedCurrentFile;
                pct = _reportedPercent;
            }

            return new RcloneActivePeerSessionDto
            {
                SessionId = SessionId,
                PeerDeviceId = PeerDeviceId,
                PeerName = string.IsNullOrWhiteSpace(PeerName) ? PeerDeviceId : PeerName,
                ShareId = ShareId,
                ShareName = string.IsNullOrWhiteSpace(ShareName) ? ShareId : ShareName,
                BytesSent = BytesSent,
                BytesReceived = BytesReceived,
                CurrentBytesPerSec = bps,
                ReportedCurrentFile = curFile,
                ReportedPercent = pct,
                ConnectedAtUnixMs = CreatedAtUnixMs
            };
        }

        public void Dispose()
        {
            try { Cts.Cancel(); } catch { }
            Cts.Dispose();
        }
    }

    /// <summary>
    /// Tracks active krcl/1 tunnel sessions and strictly binds each SessionId to its owning (PeerDeviceId, ShareId).
    /// Prevents another paired peer from hijacking or attaching pooled sockets to someone else's session.
    /// </summary>
    public sealed class RcloneSessionRegistry : IDisposable
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, RcloneSessionBinding> _sessions = new(StringComparer.Ordinal);

        public int ActiveCount
        {
            get
            {
                lock (_lock) return _sessions.Count;
            }
        }

        public bool TryBindOrValidate(
            string sessionId,
            string peerDeviceId,
            string shareId,
            out RcloneSessionBinding? binding,
            out string? errorCode)
        {
            binding = null;
            errorCode = null;

            if (string.IsNullOrWhiteSpace(sessionId) ||
                string.IsNullOrWhiteSpace(peerDeviceId) ||
                string.IsNullOrWhiteSpace(shareId))
            {
                errorCode = RcloneErrorCodes.InvalidFrame;
                return false;
            }

            lock (_lock)
            {
                if (_sessions.TryGetValue(sessionId, out var existing))
                {
                    if (!string.Equals(existing.PeerDeviceId, peerDeviceId, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(existing.ShareId, shareId, StringComparison.Ordinal))
                    {
                        errorCode = RcloneErrorCodes.SessionOwnerMismatch;
                        return false;
                    }

                    binding = existing;
                    return true;
                }

                var created = new RcloneSessionBinding(sessionId, peerDeviceId, shareId);
                _sessions[sessionId] = created;
                binding = created;
                return true;
            }
        }

        /// <summary>
        /// Lookup-only session ownership check. Never creates a new session entry when absent.
        /// Used for heartbeats so stale or spoofed session IDs cannot allocate phantom entries.
        /// </summary>
        public bool TryGetOwnedSession(
            string sessionId,
            string peerDeviceId,
            string shareId,
            out RcloneSessionBinding? binding)
        {
            binding = null;
            if (string.IsNullOrWhiteSpace(sessionId) ||
                string.IsNullOrWhiteSpace(peerDeviceId) ||
                string.IsNullOrWhiteSpace(shareId))
            {
                return false;
            }

            lock (_lock)
            {
                if (_sessions.TryGetValue(sessionId, out var existing) &&
                    string.Equals(existing.PeerDeviceId, peerDeviceId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(existing.ShareId, shareId, StringComparison.Ordinal))
                {
                    binding = existing;
                    return true;
                }
            }

            return false;
        }

        public bool CancelSession(string sessionId)
        {
            RcloneSessionBinding? removed = null;
            lock (_lock)
            {
                if (_sessions.TryGetValue(sessionId, out removed))
                {
                    _sessions.Remove(sessionId);
                }
            }

            if (removed == null) return false;
            removed.Dispose();
            return true;
        }

        public int CancelShareSessions(string shareId)
        {
            List<RcloneSessionBinding> toCancel;
            lock (_lock)
            {
                toCancel = _sessions.Values
                    .Where(s => string.Equals(s.ShareId, shareId, StringComparison.Ordinal))
                    .ToList();
                foreach (var s in toCancel)
                {
                    _sessions.Remove(s.SessionId);
                }
            }

            foreach (var s in toCancel)
            {
                s.Dispose();
            }
            return toCancel.Count;
        }

        public int CancelPeerSessions(string peerDeviceId)
        {
            List<RcloneSessionBinding> toCancel;
            lock (_lock)
            {
                toCancel = _sessions.Values
                    .Where(s => string.Equals(s.PeerDeviceId, peerDeviceId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (var s in toCancel)
                {
                    _sessions.Remove(s.SessionId);
                }
            }

            foreach (var s in toCancel)
            {
                s.Dispose();
            }
            return toCancel.Count;
        }

        public bool RemoveSession(string sessionId)
        {
            RcloneSessionBinding? removed;
            lock (_lock)
            {
                if (!_sessions.TryGetValue(sessionId, out removed))
                {
                    return false;
                }
                _sessions.Remove(sessionId);
            }
            removed.Dispose();
            return true;
        }

        public List<RcloneSessionBinding> GetActiveSessions()
        {
            lock (_lock)
            {
                return _sessions.Values.ToList();
            }
        }

        public void Dispose()
        {
            List<RcloneSessionBinding> all;
            lock (_lock)
            {
                all = _sessions.Values.ToList();
                _sessions.Clear();
            }

            foreach (var s in all)
            {
                s.Dispose();
            }
        }
    }
}
