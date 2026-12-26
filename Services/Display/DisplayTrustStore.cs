using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Display
{
    /// <summary>
    /// Separate DPAPI-protected display trust store (%AppData%\Kerkenez\connect\display_devices.dat).
    /// Completely isolated from KDE Connect's devices.dat so remote display and pointer injection
    /// always require explicit display pairing.
    /// </summary>
    public sealed class DisplayTrustStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Kerkenez.Connect.DisplayDevices.v1");
        private readonly object _lock = new();
        private readonly string _filePath;
        private List<DisplayTrustedDevice> _devices = new();

        private string? _activePairingPin;
        private long _activePairingExpiresUnixMs;

        public event Action? DevicesChanged;

        public string FilePath => _filePath;

        public DisplayTrustStore(string? filePathOverride = null)
        {
            _filePath = filePathOverride ?? Path.Combine(ConfigService.AppDataFolder, "display_devices.dat");
            Load();
        }

        public List<DisplayTrustedDevice> GetDevices()
        {
            lock (_lock)
            {
                return _devices.Select(CloneDevice).ToList();
            }
        }

        public bool TryGetById(string deviceId, out DisplayTrustedDevice? device)
        {
            lock (_lock)
            {
                var found = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
                device = found != null ? CloneDevice(found) : null;
                return device != null;
            }
        }

        public bool IsFingerprintTrusted(string? sha256Fingerprint, out DisplayTrustedDevice? device)
        {
            device = null;
            string normalized = NormalizeFingerprint(sha256Fingerprint);
            if (string.IsNullOrEmpty(normalized)) return false;

            lock (_lock)
            {
                var found = _devices.FirstOrDefault(d => string.Equals(NormalizeFingerprint(d.CertFingerprintSha256), normalized, StringComparison.OrdinalIgnoreCase));
                if (found != null)
                {
                    device = CloneDevice(found);
                    return true;
                }
            }
            return false;
        }

        public void AddOrUpdateDevice(DisplayTrustedDevice device)
        {
            if (string.IsNullOrWhiteSpace(device.DeviceId)) throw new ArgumentException("DeviceId required.", nameof(device));
            device.CertFingerprintSha256 = NormalizeFingerprint(device.CertFingerprintSha256);

            lock (_lock)
            {
                int idx = _devices.FindIndex(d => string.Equals(d.DeviceId, device.DeviceId, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    var existing = _devices[idx];
                    existing.DeviceName = string.IsNullOrWhiteSpace(device.DeviceName) ? existing.DeviceName : device.DeviceName;
                    existing.DeviceModel = string.IsNullOrWhiteSpace(device.DeviceModel) ? existing.DeviceModel : device.DeviceModel;
                    if (!string.IsNullOrWhiteSpace(device.CertFingerprintSha256)) existing.CertFingerprintSha256 = device.CertFingerprintSha256;
                    if (!string.IsNullOrWhiteSpace(device.LastKnownIp)) existing.LastKnownIp = device.LastKnownIp;
                    if (!string.IsNullOrWhiteSpace(device.LastAdbSerial)) existing.LastAdbSerial = device.LastAdbSerial;
                    if (device.ControlPort > 0) existing.ControlPort = device.ControlPort;
                    if (device.SavedDpiScalePercent is >= 100 and <= 500) existing.SavedDpiScalePercent = device.SavedDpiScalePercent;
                    if (device.SavedDpiScaleByMode != null && device.SavedDpiScaleByMode.Count > 0)
                    {
                        existing.SavedDpiScaleByMode ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kv in device.SavedDpiScaleByMode)
                        {
                            if (kv.Value is >= 100 and <= 500) existing.SavedDpiScaleByMode[kv.Key] = kv.Value;
                        }
                    }
                    existing.LastSeenUnixMs = device.LastSeenUnixMs > 0 ? device.LastSeenUnixMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }
                else
                {
                    if (device.PairedAtUnixMs <= 0) device.PairedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (device.LastSeenUnixMs <= 0) device.LastSeenUnixMs = device.PairedAtUnixMs;
                    if (device.ControlPort <= 0) device.ControlPort = 1760;
                    if (string.IsNullOrWhiteSpace(device.PreferredTransport)) device.PreferredTransport = "auto";
                    _devices.Add(CloneDevice(device));
                }
                SaveLocked();
            }

            DevicesChanged?.Invoke();
        }

        public bool UpdateDeviceOptions(string deviceId, string? preferredTransport, bool? autoLaunchOnUsb)
        {
            bool changed = false;
            lock (_lock)
            {
                var found = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
                if (found == null) return false;

                if (!string.IsNullOrWhiteSpace(preferredTransport))
                {
                    string clean = preferredTransport.Trim().ToLowerInvariant() switch
                    {
                        "usb" => "usb",
                        "lan" or "wifi" => "lan",
                        _ => "auto"
                    };
                    if (found.PreferredTransport != clean)
                    {
                        found.PreferredTransport = clean;
                        changed = true;
                    }
                }

                if (autoLaunchOnUsb.HasValue && found.AutoLaunchOnUsb != autoLaunchOnUsb.Value)
                {
                    found.AutoLaunchOnUsb = autoLaunchOnUsb.Value;
                    changed = true;
                }

                if (changed) SaveLocked();
            }

            if (changed) DevicesChanged?.Invoke();
            return changed;
        }

        public int? GetSavedDpiScale(string deviceId, int width, int height)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return null;
            lock (_lock)
            {
                var found = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
                if (found == null) return null;

                if (width > 0 && height > 0 && found.SavedDpiScaleByMode != null)
                {
                    string modeKey = $"{width}x{height}";
                    if (found.SavedDpiScaleByMode.TryGetValue(modeKey, out int modeScale) && modeScale is >= 100 and <= 500)
                    {
                        return modeScale;
                    }
                }

                if (found.SavedDpiScalePercent is >= 100 and <= 500)
                {
                    return found.SavedDpiScalePercent;
                }
            }
            return null;
        }

        public bool UpdateSavedDpiScale(string deviceId, int width, int height, int scalePercent)
        {
            if (string.IsNullOrWhiteSpace(deviceId) || scalePercent < 100 || scalePercent > 500) return false;
            bool changed = false;
            lock (_lock)
            {
                var found = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
                if (found == null) return false;

                if (found.SavedDpiScalePercent != scalePercent)
                {
                    found.SavedDpiScalePercent = scalePercent;
                    changed = true;
                }

                if (width > 0 && height > 0)
                {
                    string modeKey = $"{width}x{height}";
                    found.SavedDpiScaleByMode ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    if (!found.SavedDpiScaleByMode.TryGetValue(modeKey, out int existing) || existing != scalePercent)
                    {
                        found.SavedDpiScaleByMode[modeKey] = scalePercent;
                        changed = true;
                    }
                }

                if (changed) SaveLocked();
            }

            if (changed) DevicesChanged?.Invoke();
            return changed;
        }

        public void TouchLastSeen(string deviceId, string? ip = null, string? adbSerial = null, int? controlPort = null)
        {
            lock (_lock)
            {
                var found = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
                if (found == null) return;
                bool dirty = false;
                if (!string.IsNullOrWhiteSpace(ip) && found.LastKnownIp != ip) { found.LastKnownIp = ip; dirty = true; }
                if (!string.IsNullOrWhiteSpace(adbSerial) && found.LastAdbSerial != adbSerial) { found.LastAdbSerial = adbSerial; dirty = true; }
                if (controlPort.HasValue && controlPort.Value > 0 && found.ControlPort != controlPort.Value) { found.ControlPort = controlPort.Value; dirty = true; }
                found.LastSeenUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (dirty) SaveLocked();
            }
        }

        public bool RemoveDevice(string deviceId)
        {
            bool removed;
            lock (_lock)
            {
                removed = _devices.RemoveAll(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)) > 0;
                if (removed) SaveLocked();
            }
            if (removed) DevicesChanged?.Invoke();
            return removed;
        }

        public (string Pin, long ExpiresAtUnixMs) CreatePairingPin(TimeSpan? ttl = null)
        {
            string pin = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            long expires = DateTimeOffset.UtcNow.Add(ttl ?? TimeSpan.FromMinutes(5)).ToUnixTimeMilliseconds();
            lock (_lock)
            {
                _activePairingPin = pin;
                _activePairingExpiresUnixMs = expires;
            }
            return (pin, expires);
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
                    return false;
                }

                byte[] a = Encoding.UTF8.GetBytes(_activePairingPin);
                byte[] b = Encoding.UTF8.GetBytes(pin.Trim());
                if (a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b))
                {
                    _activePairingPin = null;
                    _activePairingExpiresUnixMs = 0;
                    return true;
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
            }
        }

        public static string BuildQrPairingUri(string pcDeviceId, string pcDeviceName, string pcCertFingerprint, string lanIp, int controlPort, string pin)
        {
            string fp = NormalizeFingerprint(pcCertFingerprint);
            return $"kdisp1://pair?id={Uri.EscapeDataString(pcDeviceId)}&name={Uri.EscapeDataString(pcDeviceName)}&fp={Uri.EscapeDataString(fp)}&ip={Uri.EscapeDataString(lanIp)}&port={controlPort}&pin={Uri.EscapeDataString(pin)}";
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
                        _devices = new();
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
                        _devices = new();
                        return;
                    }

                    byte[] plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
                    string json = Encoding.UTF8.GetString(plain);
                    _devices = JsonSerializer.Deserialize(json, ConnectJsonContext.Default.ListDisplayTrustedDevice) ?? new();
                }
                catch
                {
                    _devices = new();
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

            string json = JsonSerializer.Serialize(_devices, ConnectJsonContext.Default.ListDisplayTrustedDevice);
            byte[] plain = Encoding.UTF8.GetBytes(json);
            byte[] cipher = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            string tmp = _filePath + ".tmp";
            File.WriteAllBytes(tmp, cipher);
            File.Move(tmp, _filePath, overwrite: true);
        }

        private static DisplayTrustedDevice CloneDevice(DisplayTrustedDevice d) => new()
        {
            DeviceId = d.DeviceId,
            DeviceName = d.DeviceName,
            DeviceModel = d.DeviceModel,
            CertFingerprintSha256 = d.CertFingerprintSha256,
            LastKnownIp = d.LastKnownIp,
            LastAdbSerial = d.LastAdbSerial,
            ControlPort = d.ControlPort,
            PreferredTransport = d.PreferredTransport,
            AutoLaunchOnUsb = d.AutoLaunchOnUsb,
            SavedDpiScalePercent = d.SavedDpiScalePercent,
            SavedDpiScaleByMode = d.SavedDpiScaleByMode != null
                ? new Dictionary<string, int>(d.SavedDpiScaleByMode, StringComparer.OrdinalIgnoreCase)
                : null,
            PairedAtUnixMs = d.PairedAtUnixMs,
            LastSeenUnixMs = d.LastSeenUnixMs
        };
    }
}
