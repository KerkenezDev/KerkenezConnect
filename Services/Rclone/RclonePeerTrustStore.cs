using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Rclone
{
    /// <summary>
    /// Separate DPAPI-protected peer trust store (%AppData%\Kerkenez\connect\rclone_peers.dat).
    /// Completely isolated from KDE Connect's devices.dat and Display's display_devices.dat.
    /// </summary>
    public sealed class RclonePeerTrustStore
    {
        public const int MaxPairingPinAttempts = 5;
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Kerkenez.Connect.RclonePeers.v1");
        private readonly object _lock = new();
        private readonly string _filePath;
        private List<RcloneTrustedPeer> _peers = new();

        private string? _activePairingPin;
        private long _activePairingExpiresUnixMs;
        private int _failedPairingAttempts;

        public event Action? PeersChanged;

        public string FilePath => _filePath;

        public RclonePeerTrustStore(string? filePathOverride = null)
        {
            _filePath = filePathOverride ?? RclonePaths.TrustStoreFilePath;
            Load();
        }

        public List<RcloneTrustedPeer> GetPeers()
        {
            lock (_lock)
            {
                return _peers.Select(ClonePeer).ToList();
            }
        }

        public bool TryGetById(string deviceId, out RcloneTrustedPeer? peer)
        {
            lock (_lock)
            {
                var found = _peers.FirstOrDefault(p => string.Equals(p.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
                peer = found != null ? ClonePeer(found) : null;
                return peer != null;
            }
        }

        public bool IsFingerprintTrusted(string? sha256Fingerprint, out RcloneTrustedPeer? peer)
        {
            peer = null;
            string normalized = NormalizeFingerprint(sha256Fingerprint);
            if (string.IsNullOrEmpty(normalized)) return false;

            lock (_lock)
            {
                var found = _peers.FirstOrDefault(p =>
                    string.Equals(NormalizeFingerprint(p.CertFingerprintSha256), normalized, StringComparison.OrdinalIgnoreCase));
                if (found != null)
                {
                    peer = ClonePeer(found);
                    return true;
                }
            }
            return false;
        }

        public void AddOrUpdatePeer(RcloneTrustedPeer peer)
        {
            if (string.IsNullOrWhiteSpace(peer.DeviceId)) throw new ArgumentException("DeviceId required.", nameof(peer));
            peer.CertFingerprintSha256 = NormalizeFingerprint(peer.CertFingerprintSha256);

            lock (_lock)
            {
                int idx = _peers.FindIndex(p => string.Equals(p.DeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    var existing = _peers[idx];
                    existing.DeviceName = string.IsNullOrWhiteSpace(peer.DeviceName) ? existing.DeviceName : peer.DeviceName;
                    if (!string.IsNullOrWhiteSpace(peer.CertFingerprintSha256)) existing.CertFingerprintSha256 = peer.CertFingerprintSha256;
                    if (!string.IsNullOrWhiteSpace(peer.LastKnownIp)) existing.LastKnownIp = peer.LastKnownIp;
                    if (peer.ControlPort > 0) existing.ControlPort = peer.ControlPort;
                    existing.IsManual = existing.IsManual || peer.IsManual;
                    existing.LastSeenUnixMs = peer.LastSeenUnixMs > 0 ? peer.LastSeenUnixMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }
                else
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (peer.PairedAtUnixMs <= 0) peer.PairedAtUnixMs = now;
                    if (peer.LastSeenUnixMs <= 0) peer.LastSeenUnixMs = peer.PairedAtUnixMs;
                    if (peer.ControlPort <= 0) peer.ControlPort = RcloneProtocolConstants.DefaultControlPort;
                    _peers.Add(ClonePeer(peer));
                }
                SaveLocked();
            }

            PeersChanged?.Invoke();
        }

        public void TouchLastSeen(string deviceId, string? ip = null, int? controlPort = null)
        {
            lock (_lock)
            {
                var found = _peers.FirstOrDefault(p => string.Equals(p.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
                if (found == null) return;
                bool dirty = false;
                if (!string.IsNullOrWhiteSpace(ip) && found.LastKnownIp != ip)
                {
                    found.LastKnownIp = ip;
                    dirty = true;
                }
                if (controlPort.HasValue && controlPort.Value > 0 && found.ControlPort != controlPort.Value)
                {
                    found.ControlPort = controlPort.Value;
                    dirty = true;
                }
                found.LastSeenUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (dirty) SaveLocked();
            }
        }

        public bool RemovePeer(string deviceId)
        {
            bool removed;
            lock (_lock)
            {
                removed = _peers.RemoveAll(p => string.Equals(p.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)) > 0;
                if (removed) SaveLocked();
            }
            if (removed) PeersChanged?.Invoke();
            return removed;
        }

        public (string Pin, long ExpiresAtUnixMs) CreatePairingPin(TimeSpan? ttl = null)
        {
            string pin = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            long expires = DateTimeOffset.UtcNow.Add(ttl ?? TimeSpan.FromMinutes(2)).ToUnixTimeMilliseconds();
            lock (_lock)
            {
                _activePairingPin = pin;
                _activePairingExpiresUnixMs = expires;
                _failedPairingAttempts = 0;
            }
            return (pin, expires);
        }

        public bool TryGetActivePairingPin(out string pin, out long expiresAtUnixMs)
        {
            lock (_lock)
            {
                if (!string.IsNullOrEmpty(_activePairingPin) &&
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() <= _activePairingExpiresUnixMs)
                {
                    pin = _activePairingPin;
                    expiresAtUnixMs = _activePairingExpiresUnixMs;
                    return true;
                }
            }
            pin = string.Empty;
            expiresAtUnixMs = 0;
            return false;
        }

        public bool ValidateAndConsumePairingPin(string? pin)
        {
            if (string.IsNullOrWhiteSpace(pin)) return false;
            lock (_lock)
            {
                if (string.IsNullOrEmpty(_activePairingPin)) return false;
                if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > _activePairingExpiresUnixMs)
                {
                    _activePairingPin = null;
                    _activePairingExpiresUnixMs = 0;
                    _failedPairingAttempts = 0;
                    return false;
                }

                byte[] a = Encoding.UTF8.GetBytes(_activePairingPin);
                byte[] b = Encoding.UTF8.GetBytes(pin.Trim());
                if (a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b))
                {
                    _activePairingPin = null;
                    _activePairingExpiresUnixMs = 0;
                    _failedPairingAttempts = 0;
                    return true;
                }

                _failedPairingAttempts++;
                if (_failedPairingAttempts >= MaxPairingPinAttempts)
                {
                    _activePairingPin = null;
                    _activePairingExpiresUnixMs = 0;
                    _failedPairingAttempts = 0;
                }
            }
            return false;
        }

        public bool HasActivePairingPin()
        {
            lock (_lock)
            {
                return !string.IsNullOrEmpty(_activePairingPin) &&
                       DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() <= _activePairingExpiresUnixMs;
            }
        }

        public void ClearPairingPin()
        {
            lock (_lock)
            {
                _activePairingPin = null;
                _activePairingExpiresUnixMs = 0;
                _failedPairingAttempts = 0;
            }
        }

        public static string NormalizeFingerprint(string? fp)
        {
            if (string.IsNullOrWhiteSpace(fp)) return string.Empty;
            return fp.Replace(":", "", StringComparison.Ordinal)
                     .Replace("-", "", StringComparison.Ordinal)
                     .Replace(" ", "", StringComparison.Ordinal)
                     .Trim()
                     .ToUpperInvariant();
        }

        public static string ShortFingerprint(string? fp)
        {
            string normalized = NormalizeFingerprint(fp);
            return normalized.Length <= 8 ? normalized : normalized.Substring(0, 8);
        }

        public void Reload()
        {
            Load();
        }

        private void Load()
        {
            lock (_lock)
            {
                try
                {
                    if (!File.Exists(_filePath))
                    {
                        _peers = new();
                        return;
                    }

                    byte[]? encrypted = null;
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        try
                        {
                            encrypted = File.ReadAllBytes(_filePath);
                            break;
                        }
                        catch (IOException) when (attempt < 2)
                        {
                            Thread.Sleep(15);
                        }
                    }

                    if (encrypted == null || encrypted.Length == 0)
                    {
                        _peers = new();
                        return;
                    }

                    byte[] plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
                    string json = Encoding.UTF8.GetString(plain);
                    _peers = JsonSerializer.Deserialize(json, ConnectJsonContext.Default.ListRcloneTrustedPeer) ?? new();
                }
                catch
                {
                    _peers = new();
                }
            }
        }

        private void SaveLocked()
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(_peers, ConnectJsonContext.Default.ListRcloneTrustedPeer);
            byte[] plain = Encoding.UTF8.GetBytes(json);
            byte[] cipher = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            string tmp = _filePath + ".tmp";
            File.WriteAllBytes(tmp, cipher);
            File.Move(tmp, _filePath, overwrite: true);
        }

        private static RcloneTrustedPeer ClonePeer(RcloneTrustedPeer p) => new()
        {
            DeviceId = p.DeviceId,
            DeviceName = p.DeviceName,
            CertFingerprintSha256 = p.CertFingerprintSha256,
            LastKnownIp = p.LastKnownIp,
            ControlPort = p.ControlPort,
            IsManual = p.IsManual,
            PairedAtUnixMs = p.PairedAtUnixMs,
            LastSeenUnixMs = p.LastSeenUnixMs
        };
    }
}
