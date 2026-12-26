using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Display.Transport
{
    /// <summary>
    /// V1 primary USB transport using ADB smart-socket push tracking (host:track-devices).
    /// Auto-starts adb server only on demand when watchers are enabled.
    /// </summary>
    public sealed class AdbUsbDisplayTransport : IDisplayTransport
    {
        private readonly ConfigService _configService;
        private readonly DisplayTrustStore _trustStore;
        private readonly ConcurrentDictionary<string, DisplayDeviceDto> _usbDevices = new(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource? _cts;
        private Task? _trackTask;
        private readonly SemaphoreSlim _rescanSignal = new(0, 1);
        private bool _disposed;

        public string TransportId => "usb";
        public bool IsRunning => _cts != null && !_cts.IsCancellationRequested;

        public event Action? DeviceReadinessChanged;
        public event Action<DisplayDeviceDto>? AutoLaunchRequested;
        public event Action<DisplayDeviceDto>? PairedUsbReady;
        public event Action<string>? UsbDeviceDisconnected;
        public event Action<IncomingDisplayConnectionEventArgs>? IncomingConnectionReceived
        {
            add { }
            remove { }
        }

        public AdbUsbDisplayTransport(ConfigService configService, DisplayTrustStore trustStore)
        {
            _configService = configService;
            _trustStore = trustStore;
        }

        public Task StartAsync(CancellationToken ct = default)
        {
            if (IsRunning || _disposed) return Task.CompletedTask;
            _cts = new CancellationTokenSource();
            _trackTask = Task.Run(() => TrackLoopAsync(_cts.Token));
            return Task.CompletedTask;
        }

        public async Task StopAsync()
        {
            var cts = _cts;
            _cts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                if (_trackTask != null)
                {
                    try { await _trackTask.ConfigureAwait(false); } catch { }
                }
                cts.Dispose();
            }
            _usbDevices.Clear();
            DeviceReadinessChanged?.Invoke();
        }

        public void NotifyUsbDeviceChanged()
        {
            if (!IsRunning) return;
            if (_rescanSignal.CurrentCount == 0)
            {
                try { _rescanSignal.Release(); } catch { }
            }
        }

        public async Task<int> ScanOnceAsync(CancellationToken ct = default)
        {
            try
            {
                if (!await AdbClientProtocol.EnsureServerRunningAsync(ct).ConfigureAwait(false))
                {
                    if (_usbDevices.Count > 0)
                    {
                        _usbDevices.Clear();
                        DeviceReadinessChanged?.Invoke();
                    }
                    return 0;
                }

                var devices = await AdbClientProtocol.ListDevicesAsync(ct).ConfigureAwait(false);
                await HandleDeviceListAsync(devices, ct, recheckMissingApps: true).ConfigureAwait(false);
                return _usbDevices.Values.Count(d => d.IsUsbReady);
            }
            catch
            {
                return _usbDevices.Values.Count(d => d.IsUsbReady);
            }
        }

        public IReadOnlyList<DisplayDeviceDto> GetReadyDevices()
        {
            return _usbDevices.Values.ToList();
        }

        public async Task<DisplaySessionEndpoints> OpenSessionChannelsAsync(DisplayDeviceDto device, CancellationToken ct = default)
        {
            string? serial = device.AdbSerial;
            if (string.IsNullOrWhiteSpace(serial))
            {
                throw new InvalidOperationException("No ADB serial associated with this device.");
            }

            int controlPort = _configService.Settings.DisplayControlPort > 0 ? _configService.Settings.DisplayControlPort : 1760;
            int localControlPort = await AdbClientProtocol.ForwardTcpAsync(serial, 0, controlPort, ct).ConfigureAwait(false);

            return new DisplaySessionEndpoints
            {
                TransportId = TransportId,
                ControlHost = "127.0.0.1",
                ControlPort = localControlPort,
                ListenForMedia = false,
                CleanupAsync = async () =>
                {
                    await AdbClientProtocol.KillForwardAsync(serial, localControlPort).ConfigureAwait(false);
                }
            };
        }

        public static async Task<(int LocalVideoPort, int LocalInputPort)> ForwardMediaPortsAsync(
            string serial,
            int remoteVideoPort,
            int remoteInputPort,
            CancellationToken ct = default)
        {
            int localVideo = await AdbClientProtocol.ForwardTcpAsync(serial, 0, remoteVideoPort, ct).ConfigureAwait(false);
            try
            {
                int localInput = await AdbClientProtocol.ForwardTcpAsync(serial, 0, remoteInputPort, ct).ConfigureAwait(false);
                return (localVideo, localInput);
            }
            catch
            {
                await AdbClientProtocol.KillForwardAsync(serial, localVideo).ConfigureAwait(false);
                throw;
            }
        }

        private async Task TrackLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!await AdbClientProtocol.EnsureServerRunningAsync(ct).ConfigureAwait(false))
                    {
                        await WaitRescanOrDelayAsync(4000, ct).ConfigureAwait(false);
                        continue;
                    }

                    await AdbClientProtocol.TrackDevicesAsync(devices =>
                    {
                        _ = HandleDeviceListAsync(devices, ct);
                    }, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // ADB server may have stopped or no devices yet; retry calmly on USB event or backoff
                    if (_usbDevices.Count > 0)
                    {
                        _usbDevices.Clear();
                        DeviceReadinessChanged?.Invoke();
                    }
                    await WaitRescanOrDelayAsync(2500, ct).ConfigureAwait(false);
                }
            }
        }

        private async Task HandleDeviceListAsync(IReadOnlyList<AdbTrackedDevice> tracked, CancellationToken ct, bool recheckMissingApps = false)
        {
            var activeSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool changed = false;

            foreach (var d in tracked)
            {
                if (!string.Equals(d.State, "device", StringComparison.OrdinalIgnoreCase)) continue;
                activeSerials.Add(d.Serial);

                if (_usbDevices.TryGetValue(d.Serial, out var existing))
                {
                    if (!recheckMissingApps || existing.IsCompanionAppInstalled) continue;
                }

                string model = existing?.DeviceModel ?? await AdbClientProtocol.GetDeviceModelAsync(d.Serial, ct).ConfigureAwait(false);
                string friendlyName = (existing != null && !string.IsNullOrWhiteSpace(existing.DeviceName) && !string.Equals(existing.DeviceName, model, StringComparison.OrdinalIgnoreCase))
                    ? existing.DeviceName
                    : await AdbClientProtocol.GetFriendlyDeviceNameAsync(d.Serial, model, ct).ConfigureAwait(false);
                bool appInstalled = await AdbClientProtocol.IsCompanionAppInstalledAsync(d.Serial, ct).ConfigureAwait(false);

                var allTrusted = _trustStore.GetDevices();
                var matchedTrusted = allTrusted
                    .FirstOrDefault(t => string.Equals(t.LastAdbSerial, d.Serial, StringComparison.OrdinalIgnoreCase));

                if (matchedTrusted == null)
                {
                    // Fallback: if device was paired over Wi-Fi first and has no LastAdbSerial yet,
                    // match uniquely by DeviceModel or friendly DeviceName.
                    var candidates = allTrusted
                        .Where(t => string.IsNullOrWhiteSpace(t.LastAdbSerial) &&
                            ((!string.IsNullOrWhiteSpace(model) && string.Equals(t.DeviceModel, model, StringComparison.OrdinalIgnoreCase)) ||
                             (!string.IsNullOrWhiteSpace(friendlyName) && string.Equals(t.DeviceName, friendlyName, StringComparison.OrdinalIgnoreCase))))
                        .ToList();
                    if (candidates.Count == 1)
                    {
                        matchedTrusted = candidates[0];
                        _trustStore.TouchLastSeen(matchedTrusted.DeviceId, adbSerial: d.Serial);
                    }
                }

                int controlPort = _configService.Settings.DisplayControlPort > 0 ? _configService.Settings.DisplayControlPort : 1760;

                string resolvedName = friendlyName;
                if (matchedTrusted != null && !string.IsNullOrWhiteSpace(matchedTrusted.DeviceName) &&
                    !string.Equals(matchedTrusted.DeviceName, model, StringComparison.OrdinalIgnoreCase))
                {
                    resolvedName = matchedTrusted.DeviceName;
                }
                else if (matchedTrusted != null && !string.IsNullOrWhiteSpace(friendlyName) &&
                         !string.Equals(friendlyName, matchedTrusted.DeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    matchedTrusted.DeviceName = friendlyName;
                    _trustStore.AddOrUpdateDevice(matchedTrusted);
                    resolvedName = friendlyName;
                }

                bool wasReady = existing?.IsUsbReady ?? false;
                bool wasInstalled = existing?.IsCompanionAppInstalled ?? false;

                var dto = new DisplayDeviceDto
                {
                    DeviceId = matchedTrusted?.DeviceId ?? $"adb:{d.Serial}",
                    DeviceName = resolvedName,
                    DeviceModel = model,
                    AdbSerial = d.Serial,
                    ControlPort = controlPort,
                    IsPaired = matchedTrusted != null,
                    IsUsbConnected = true,
                    IsUsbReady = appInstalled,
                    IsCompanionAppInstalled = appInstalled,
                    PreferredTransport = matchedTrusted?.PreferredTransport ?? "auto",
                    AutoLaunchOnUsb = matchedTrusted?.AutoLaunchOnUsb ?? false,
                    LastSeenUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };

                _usbDevices[d.Serial] = dto;
                if (existing == null || wasReady != appInstalled || wasInstalled != appInstalled)
                {
                    changed = true;
                }

                if (appInstalled && matchedTrusted != null)
                {
                    _ = AdbClientProtocol.ReverseTcpAsync(d.Serial, AdbClientProtocol.DisplayUsbReverseControlPort, controlPort, ct);
                    PairedUsbReady?.Invoke(dto);

                    if (existing == null && (matchedTrusted.AutoLaunchOnUsb || _configService.Settings.DisplayAutoLaunchUsb))
                    {
                        AutoLaunchRequested?.Invoke(dto);
                    }
                }
            }

            foreach (var existingSerial in _usbDevices.Keys.ToList())
            {
                if (!activeSerials.Contains(existingSerial))
                {
                    _usbDevices.TryRemove(existingSerial, out _);
                    UsbDeviceDisconnected?.Invoke(existingSerial);
                    changed = true;
                }
            }

            if (changed)
            {
                DeviceReadinessChanged?.Invoke();
            }
        }

        private async Task WaitRescanOrDelayAsync(int ms, CancellationToken ct)
        {
            try
            {
                await _rescanSignal.WaitAsync(ms, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts?.Cancel(); } catch { }
            try { _cts?.Dispose(); } catch { }
            try { _rescanSignal.Dispose(); } catch { }
        }
    }
}
