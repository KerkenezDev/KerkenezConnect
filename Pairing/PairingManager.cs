using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using KerkenezConnect.Common;
using KerkenezConnect.Cryptography;
using KerkenezConnect.Models;
using KerkenezConnect.Services;

namespace KerkenezConnect.Pairing
{
    public class PairingManager
    {
        private readonly ConfigService _configService;
        private readonly CertificateService? _certificateService;
        private readonly ConcurrentDictionary<string, TrustedDevice> _devices = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _saveLock = new();

        public event Action<TrustedDevice>? DeviceUpdated;

        public PairingManager(ConfigService configService, CertificateService? certificateService = null)
        {
            _configService = configService;
            _certificateService = certificateService;
            ReloadFromDisk();
        }

        public bool IsSelf(string deviceId, string? deviceName = null, string? certFingerprint = null)
        {
            if (string.Equals(deviceId, _configService.Settings.DeviceId, StringComparison.OrdinalIgnoreCase))
                return true;

            if (!string.IsNullOrEmpty(certFingerprint) && _certificateService != null)
            {
                try
                {
                    if (FingerprintHelper.FingerprintsMatch(certFingerprint, _certificateService.CertificateSha256Fingerprint))
                        return true;
                }
                catch { }
            }

            if (!string.IsNullOrEmpty(deviceName))
            {
                string cleanName = deviceName.Trim().Replace("'", "");
                string cleanSettingName = (_configService.Settings.DeviceName ?? "").Trim().Replace("'", "");
                string cleanMachineName = (Environment.MachineName ?? "").Trim();

                if (!string.IsNullOrEmpty(cleanSettingName) &&
                    string.Equals(cleanName, cleanSettingName, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (!string.IsNullOrEmpty(cleanMachineName) &&
                    string.Equals(cleanName, cleanMachineName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        public void ReloadFromDisk()
        {
            var loaded = _configService.LoadTrustedDevices();
            lock (_saveLock)
            {
                var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dev in loaded)
                {
                    if (IsSelf(dev.DeviceId, dev.DeviceName, dev.CertificateSha256))
                        continue;

                    seenIds.Add(dev.DeviceId);
                    if (_devices.TryGetValue(dev.DeviceId, out var existing))
                    {
                        existing.DeviceName = dev.DeviceName;
                        existing.DeviceType = dev.DeviceType;
                        if (!string.IsNullOrEmpty(dev.CertificateSha256))
                            existing.CertificateSha256 = dev.CertificateSha256;
                        if (!string.IsNullOrEmpty(dev.LastKnownIp))
                            existing.LastKnownIp = dev.LastKnownIp;
                        if (dev.LastKnownTcpPort > 0)
                            existing.LastKnownTcpPort = dev.LastKnownTcpPort;
                        existing.IsPaired = dev.IsPaired;
                        if (dev.LastBatteryPercent >= 0)
                        {
                            existing.LastBatteryPercent = dev.LastBatteryPercent;
                            existing.IsCharging = dev.IsCharging;
                        }
                        existing.EnableNotifications = dev.EnableNotifications;
                        existing.ShowDesktopNotifications = dev.ShowDesktopNotifications;
                        existing.QuietNotifications = dev.QuietNotifications;
                        existing.PersistentNotifications = dev.PersistentNotifications;
                        existing.EnableClipboardSync = dev.EnableClipboardSync;
                        existing.EnableBatteryAlerts = dev.EnableBatteryAlerts;
                        existing.PauseMediaOnCalls = dev.PauseMediaOnCalls;
                        existing.EnableContactsSync = dev.EnableContactsSync;
                    }
                    else
                    {
                        _devices[dev.DeviceId] = dev;
                    }
                }

                foreach (var key in _devices.Keys.ToList())
                {
                    if (!seenIds.Contains(key))
                    {
                        _devices.TryRemove(key, out _);
                    }
                }
            }
        }

        public IReadOnlyCollection<TrustedDevice> GetAllDevices() =>
            _devices.Values.Where(d => !IsSelf(d.DeviceId, d.DeviceName, d.CertificateSha256)).ToList();

        public IReadOnlyCollection<TrustedDevice> PairedDevices =>
            _devices.Values.Where(d => d.IsPaired && !IsSelf(d.DeviceId, d.DeviceName, d.CertificateSha256)).ToList();

        public bool TryGetDevice(string deviceId, out TrustedDevice? device)
        {
            if (IsSelf(deviceId))
            {
                device = null;
                return false;
            }
            return _devices.TryGetValue(deviceId, out device);
        }

        public bool IsDevicePaired(string deviceId, string certFingerprint)
        {
            if (IsSelf(deviceId, certFingerprint: certFingerprint)) return false;

            if (_devices.TryGetValue(deviceId, out var dev) && dev.IsPaired)
            {
                return FingerprintHelper.FingerprintsMatch(dev.CertificateSha256, certFingerprint);
            }
            return false;
        }

        public void RegisterOrUpdateDiscoveredDevice(
            string deviceId,
            string deviceName,
            string deviceType,
            string certFingerprint,
            string? remoteIp = null,
            int tcpPort = 1716)
        {
            if (IsSelf(deviceId, deviceName, certFingerprint))
            {
                return;
            }

            string cleanIp = remoteIp?.Trim() ?? string.Empty;
            int validPort = tcpPort > 0 ? tcpPort : 1716;

            // If this is a real device ID and we previously created a temporary "remote-ip-..." placeholder for this IP, remove the placeholder
            if (!deviceId.StartsWith("remote-ip-", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(cleanIp))
            {
                string basePlaceholder = "remote-ip-" + cleanIp.Replace(".", "_");
                _devices.TryRemove(basePlaceholder, out _);
                _devices.TryRemove($"{basePlaceholder}_{validPort}", out _);
            }

            bool isNew = false;
            var dev = _devices.GetOrAdd(deviceId, id =>
            {
                isNew = true;
                return new TrustedDevice
                {
                    DeviceId = id,
                    DeviceName = string.IsNullOrWhiteSpace(deviceName) ? "Android Device" : deviceName,
                    DeviceType = string.IsNullOrWhiteSpace(deviceType) ? "phone" : deviceType,
                    CertificateSha256 = certFingerprint ?? string.Empty,
                    LastKnownIp = cleanIp,
                    LastKnownTcpPort = validPort,
                    IsPaired = false
                };
            });

            bool changed = isNew;

            // Do not overwrite a real device name with an IP address placeholder or generic fallback
            if (!string.IsNullOrWhiteSpace(deviceName) &&
                !string.Equals(dev.DeviceName, deviceName, StringComparison.Ordinal))
            {
                bool isGenericFallback = string.Equals(deviceName, "Android Device", StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(deviceName, cleanIp, StringComparison.OrdinalIgnoreCase);
                if (!isGenericFallback || string.IsNullOrWhiteSpace(dev.DeviceName))
                {
                    dev.DeviceName = deviceName;
                    changed = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(deviceType) && !string.Equals(dev.DeviceType, deviceType, StringComparison.OrdinalIgnoreCase))
            {
                dev.DeviceType = deviceType;
                changed = true;
            }

            if (!string.IsNullOrEmpty(certFingerprint) && !string.Equals(dev.CertificateSha256, certFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                dev.CertificateSha256 = certFingerprint;
                changed = true;
            }

            if (!string.IsNullOrEmpty(cleanIp) && !string.Equals(dev.LastKnownIp, cleanIp, StringComparison.OrdinalIgnoreCase))
            {
                dev.LastKnownIp = cleanIp;
                changed = true;
            }

            if (validPort > 0 && dev.LastKnownTcpPort != validPort)
            {
                dev.LastKnownTcpPort = validPort;
                changed = true;
            }

            dev.LastSeen = DateTimeOffset.UtcNow;

            if (changed)
            {
                Persist();
                DeviceUpdated?.Invoke(dev);
            }
        }

        public void SetPairingStatus(string deviceId, bool isPaired, string? certFingerprint = null, string? deviceName = null, string? remoteIp = null)
        {
            if (IsSelf(deviceId, deviceName, certFingerprint))
            {
                return;
            }

            if (_devices.TryGetValue(deviceId, out var dev))
            {
                dev.IsPaired = isPaired;
                if (!string.IsNullOrEmpty(certFingerprint)) dev.CertificateSha256 = certFingerprint;
                if (!string.IsNullOrEmpty(deviceName) && !string.Equals(deviceName, "Android Device", StringComparison.OrdinalIgnoreCase))
                {
                    dev.DeviceName = deviceName;
                }
                if (!string.IsNullOrWhiteSpace(remoteIp)) dev.LastKnownIp = remoteIp.Trim();
                dev.LastSeen = DateTimeOffset.UtcNow;
            }
            else
            {
                dev = new TrustedDevice
                {
                    DeviceId = deviceId,
                    DeviceName = deviceName ?? "Remote Device",
                    CertificateSha256 = certFingerprint ?? "",
                    LastKnownIp = remoteIp?.Trim() ?? "",
                    IsPaired = isPaired,
                    LastSeen = DateTimeOffset.UtcNow
                };
                _devices[deviceId] = dev;
            }

            Persist();
            EventBus.Publish(new DevicePairingChangedEvent(deviceId, isPaired));
            DeviceUpdated?.Invoke(dev);
        }

        public bool RemoveDevice(string deviceId)
        {
            if (_devices.TryRemove(deviceId, out var dev))
            {
                Persist();
                DeviceUpdated?.Invoke(dev);
                EventBus.Publish(new DevicePairingChangedEvent(deviceId, false));
                return true;
            }
            return false;
        }

        public void UpdateBattery(string deviceId, int percent, bool isCharging)
        {
            if (_devices.TryGetValue(deviceId, out var dev))
            {
                bool changed = (dev.LastBatteryPercent != percent) || (dev.IsCharging != isCharging);
                dev.LastBatteryPercent = percent;
                dev.IsCharging = isCharging;
                dev.LastSeen = DateTimeOffset.UtcNow;
                if (changed)
                {
                    Persist();
                    DeviceUpdated?.Invoke(dev);
                }
            }
        }

        public void Unpair(string deviceId)
        {
            SetPairingStatus(deviceId, false);
        }

        public bool UpdateDeviceSettings(string deviceId, Action<TrustedDevice> updateAction)
        {
            if (_devices.TryGetValue(deviceId, out var dev))
            {
                updateAction(dev);
                Persist();
                DeviceUpdated?.Invoke(dev);
                return true;
            }
            return false;
        }

        private void Persist()
        {
            lock (_saveLock)
            {
                _configService.SaveTrustedDevices(_devices.Values.ToList());
            }

            if (DaemonIpcService.IsUiSubprocess)
            {
                var cmd = new DaemonIpcCommand { Command = "reload_devices" };
                if (!DaemonIpcService.SendCommandSync(cmd, 600))
                {
                    DaemonIpcService.SendCommand(cmd);
                }
            }
        }
    }
}
