using System;

namespace KerkenezConnect.Services.Display.Session
{
    /// <summary>
    /// Deterministic adaptive bitrate controller for Wi-Fi/LAN display streaming.
    /// Steps down smoothly on RTT spikes or dropped frames and recovers gradually when the link stays clean.
    /// </summary>
    public sealed class AdaptiveBitrateController
    {
        private readonly int _targetBitrateKbps;
        private readonly int _minBitrateKbps;
        private readonly bool _enabled;
        private int _currentBitrateKbps;
        private int _cleanStreak;
        private long _lastChangeMs = long.MinValue / 2;

        public int TargetBitrateKbps => _targetBitrateKbps;
        public int MinBitrateKbps => _minBitrateKbps;
        public int CurrentBitrateKbps => _currentBitrateKbps;
        public bool Enabled => _enabled;

        public AdaptiveBitrateController(int targetBitrateKbps, int minBitrateKbps = 4000, bool enabled = true)
        {
            _targetBitrateKbps = Math.Max(minBitrateKbps, targetBitrateKbps);
            _minBitrateKbps = Math.Max(1000, minBitrateKbps);
            _currentBitrateKbps = _targetBitrateKbps;
            _enabled = enabled;
        }

        public int Evaluate(double rttMs, long droppedDelta, long nowTickMs, out bool changed)
        {
            changed = false;
            if (!_enabled)
            {
                return _currentBitrateKbps;
            }

            bool congested = droppedDelta > 0 || rttMs >= 45.0;
            if (congested)
            {
                _cleanStreak = 0;
                if (nowTickMs - _lastChangeMs >= 1500 && _currentBitrateKbps > _minBitrateKbps)
                {
                    int next = Math.Max(_minBitrateKbps, (int)Math.Round(_currentBitrateKbps * 0.80));
                    if (next < _currentBitrateKbps)
                    {
                        _currentBitrateKbps = next;
                        _lastChangeMs = nowTickMs;
                        changed = true;
                    }
                }
                return _currentBitrateKbps;
            }

            bool clean = droppedDelta == 0 && (rttMs <= 0 || rttMs <= 25.0);
            if (clean && _currentBitrateKbps < _targetBitrateKbps)
            {
                _cleanStreak++;
                if (_cleanStreak >= 3 && nowTickMs - _lastChangeMs >= 3000)
                {
                    int next = Math.Min(_targetBitrateKbps, Math.Max(_currentBitrateKbps + 500, (int)Math.Round(_currentBitrateKbps * 1.10)));
                    if (next > _currentBitrateKbps)
                    {
                        _currentBitrateKbps = next;
                        _lastChangeMs = nowTickMs;
                        _cleanStreak = 0;
                        changed = true;
                    }
                }
            }
            else if (!clean)
            {
                _cleanStreak = 0;
            }

            return _currentBitrateKbps;
        }
    }
}
