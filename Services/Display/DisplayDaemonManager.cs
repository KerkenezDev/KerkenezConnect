using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Cryptography;
using KerkenezConnect.Models;
using KerkenezConnect.Services.Display.Protocol;
using KerkenezConnect.Services.Display.Transport;

namespace KerkenezConnect.Services.Display
{
    public sealed class NegotiatedDisplaySession
    {
        public required string SessionId { get; init; }
        public required string SessionToken { get; init; }
        public required string DeviceId { get; init; }
        public required string DeviceName { get; init; }
        public required string Transport { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required int RefreshHz { get; init; }
        public required int DpiScalePercent { get; init; }
        public bool DpiScaleExplicit { get; init; }
        public required string Codec { get; init; }
        public required int BitrateKbps { get; init; }
        public required string Orientation { get; init; }
        public required List<int> FallbackRefreshHz { get; init; }
        public required int VideoPort { get; init; }
        public required int InputPort { get; init; }
        public required bool ListenForMedia { get; init; }
        public string VideoTransport { get; init; } = "tcp";
        public required string VideoHost { get; init; }
        public required string InputHost { get; init; }
        public required DisplayDigitizerCapabilities Digitizer { get; init; }
    }

    public sealed class DisplayNegotiationResult
    {
        public bool Ok { get; init; }
        public NegotiatedDisplaySession? Session { get; init; }
        public string? ErrorCode { get; init; }
        public string? ErrorMessage { get; init; }
    }

    /// <summary>
    /// Lightweight daemon-side coordinator for Second Display.
    /// Zero WinForms, System.Drawing, D3D11, DXGI, or Media Foundation references.
    /// Strictly gates VDD activation behind a completed kdisp/1 pre-launch negotiation.
    /// </summary>
    public sealed class DisplayDaemonManager : IDisposable
    {
        private readonly ConfigService _configService;
        private readonly CertificateService _certificateService;
        private readonly bool _isUiSubprocess;
        private readonly object _stateLock = new();

        public DisplayTrustStore TrustStore { get; }
        public AdbUsbDisplayTransport UsbTransport { get; }
        public LanDisplayTransport LanTransport { get; }

        private DisplayDriverStatusDto _driverStatus = new();
        private List<DisplayDeviceDto> _uiImportedDevices = new();
        private DisplaySessionStateDto _sessionState = new();
        private DisplayPendingPairRequestDto? _pendingPair;

        private DisplayControlChannel? _activeControlChannel;
        private DisplaySessionEndpoints? _activeEndpoints;
        private Process? _workerProcess;
        private NamedPipeServerStream? _workerPipeServer;
        private CancellationTokenSource? _sessionCts;
        private StreamWriter? _workerPipeWriter;
        private readonly object _workerPipeLock = new();
        private readonly List<(string Serial, int LocalPort)> _sessionAdbForwards = new();
        private readonly List<(string Serial, int RemotePort)> _sessionAdbReverses = new();
        private readonly HashSet<string> _autoLaunchedSerials = new(StringComparer.OrdinalIgnoreCase);
        private long _lastWmDeviceScanTick;
        private TaskCompletionSource<DisplayPairResponsePayload?>? _pendingIncomingPairApproval;
        private long _lastHeartbeatRttMs;
        private bool _disposed;

        /// <summary>
        /// Plugged in by Phase 2 (DisplayBrokerClient + VirtualDisplayConfigurator).
        /// Returns (ok, gdiDeviceName, errorMessage). Never called until negotiation succeeds.
        /// </summary>
        public Func<NegotiatedDisplaySession, int, CancellationToken, Task<(bool Ok, string? GdiDeviceName, string? Error)>>? EnableDriverAsync { get; set; }

        /// <summary>
        /// Plugged in by Phase 2 (DisplayBrokerClient). Disables MttVDD and stops broker.
        /// </summary>
        public Func<CancellationToken, Task>? DisableDriverAsync { get; set; }

        /// <summary>
        /// Plugged in by Phase 2 (VirtualDisplayConfigurator). Switches Extend / Mirror topology.
        /// </summary>
        public Func<string, bool>? SetTopologyFunc { get; set; }

        /// <summary>
        /// Plugged in by Phase 2 (VddInstallerService). Queries driver/broker/ADB status.
        /// </summary>
        public Func<DisplayDriverStatusDto>? ProbeDriverStatusFunc { get; set; }

        public bool HasActiveSession
        {
            get
            {
                lock (_stateLock)
                {
                    return _sessionState.State is DisplaySessionPhase.Handshaking
                        or DisplaySessionPhase.StartingDriver
                        or DisplaySessionPhase.Active
                        or DisplaySessionPhase.Stopping;
                }
            }
        }

        public event Action? StateChanged;

        public DisplayDaemonManager(ConfigService configService, CertificateService certificateService, bool isUiSubprocess)
        {
            _configService = configService;
            _certificateService = certificateService;
            _isUiSubprocess = isUiSubprocess;
            TrustStore = new DisplayTrustStore();
            UsbTransport = new AdbUsbDisplayTransport(configService, TrustStore);
            LanTransport = new LanDisplayTransport(configService, certificateService, TrustStore);

            if (!isUiSubprocess)
            {
                TrustStore.DevicesChanged += () => NotifyStateChanged();
                UsbTransport.DeviceReadinessChanged += () => NotifyStateChanged();
                UsbTransport.PairedUsbReady += d => _ = EnsureControlListenerForPairedUsbAsync();
                UsbTransport.AutoLaunchRequested += d => _ = HandleUsbAutoLaunchAsync(d);
                UsbTransport.UsbDeviceDisconnected += serial =>
                {
                    lock (_autoLaunchedSerials) _autoLaunchedSerials.Remove(serial);
                };
                LanTransport.DeviceReadinessChanged += () => NotifyStateChanged();
                LanTransport.IncomingConnectionReceived += args => _ = HandleIncomingLanConnectionAsync(args);
            }
        }

        public bool ShouldRunBackgroundWatchers() =>
            _configService.Settings.EnableSecondDisplayWatchers ||
            _configService.Settings.DisplayAutoLaunchUsb ||
            TrustStore.GetDevices().Any(d => d.AutoLaunchOnUsb);

        public async Task StartWatchersIfEnabledAsync()
        {
            if (_isUiSubprocess || _disposed) return;
            var driver = RefreshDriverStatus();
            if (!driver.IsInstalled)
            {
                return;
            }
            if (!ShouldRunBackgroundWatchers() && TrustStore.GetDevices().Count == 0)
            {
                return;
            }
            await EnsureWatchersRunningAsync().ConfigureAwait(false);
        }

        private async Task EnsureControlListenerForPairedUsbAsync()
        {
            if (_isUiSubprocess || _disposed) return;
            try
            {
                if (!LanTransport.IsRunning)
                {
                    await LanTransport.StartAsync().ConfigureAwait(false);
                }
            }
            catch { }
        }

        private async Task HandleUsbAutoLaunchAsync(DisplayDeviceDto device)
        {
            if (_isUiSubprocess || _disposed || HasActiveSession) return;
            string? serial = device.AdbSerial;
            if (string.IsNullOrWhiteSpace(serial)) return;
            if (!RefreshDriverStatus().IsInstalled) return;

            lock (_autoLaunchedSerials)
            {
                if (!_autoLaunchedSerials.Add(serial)) return;
            }

            try
            {
                EventBus.Publish(new LogMessageEvent("INFO", "DISPLAY", $"Auto-launching companion app on {device.DeviceName} ({serial})..."));
                await EnsureControlListenerForPairedUsbAsync().ConfigureAwait(false);
                await AdbClientProtocol.LaunchCompanionAppAsync(serial, autoConnect: true).ConfigureAwait(false);

                await Task.Delay(900).ConfigureAwait(false);
                for (int attempt = 0; attempt < 3 && !_disposed && !HasActiveSession; attempt++)
                {
                    bool ok = await ConnectAsync(device.DeviceId, "usb").ConfigureAwait(false);
                    if (ok) return;
                    if (GetSessionState().ErrorCode != DisplayErrorCodes.AppNotReady) return;
                    await Task.Delay(800).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("WARN", "DISPLAY", $"USB auto-launch failed: {ex.Message}"));
            }
        }

        public async Task EnsureWatchersRunningAsync()
        {
            if (_isUiSubprocess || _disposed) return;
            await UsbTransport.StartAsync().ConfigureAwait(false);
            await LanTransport.StartAsync().ConfigureAwait(false);
            NotifyStateChanged();
        }

        public async Task StopWatchersAsync()
        {
            if (_isUiSubprocess) return;
            await UsbTransport.StopAsync().ConfigureAwait(false);
            await LanTransport.StopAsync().ConfigureAwait(false);
            NotifyStateChanged();
        }

        public void NotifyUsbDeviceChanged()
        {
            if (_isUiSubprocess || _disposed) return;
            if (UsbTransport.IsRunning)
            {
                UsbTransport.NotifyUsbDeviceChanged();
                return;
            }

            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastWmDeviceScanTick) < 1500) return;
            Interlocked.Exchange(ref _lastWmDeviceScanTick, now);

            if (GetDriverStatus().IsInstalled && TrustStore.GetDevices().Count > 0)
            {
                _ = Task.Run(async () =>
                {
                    await StartWatchersIfEnabledAsync().ConfigureAwait(false);
                    await TriggerDetectionScanAsync().ConfigureAwait(false);
                });
            }
        }

        public async Task<bool> TriggerDetectionScanAsync(CancellationToken ct = default)
        {
            if (_isUiSubprocess || _disposed) return false;
            var driver = RefreshDriverStatus();
            try
            {
                if (driver.IsInstalled && (ShouldRunBackgroundWatchers() || TrustStore.GetDevices().Count > 0))
                {
                    if (!LanTransport.IsRunning)
                    {
                        await LanTransport.StartAsync(ct).ConfigureAwait(false);
                    }
                    LanTransport.BroadcastPresenceNow();
                }

                using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                scanCts.CancelAfter(3000);
                var usbTask = UsbTransport.ScanOnceAsync(scanCts.Token);
                var lanWait = Task.Delay(350, scanCts.Token);
                await Task.WhenAll(usbTask, lanWait).ConfigureAwait(false);
            }
            catch { }

            NotifyStateChanged();

            if (HasActiveSession) return true;
            return GetDevices().Any(d => d.IsPaired && (d.IsUsbReady || d.IsLanReady));
        }

        public DisplayDriverStatusDto RefreshDriverStatus()
        {
            if (_isUiSubprocess)
            {
                lock (_stateLock) return _driverStatus;
            }

            DisplayDriverStatusDto status;
            if (ProbeDriverStatusFunc != null)
            {
                try { status = ProbeDriverStatusFunc(); }
                catch (Exception ex)
                {
                    status = new DisplayDriverStatusDto
                    {
                        IsInstalled = false,
                        Architecture = RuntimeInformation.OSArchitecture.ToString(),
                        InstallPath = GetDefaultVddInstallPath(),
                        IsAdbAvailable = AdbClientProtocol.IsAdbAvailable(),
                        LastError = ex.Message
                    };
                }
            }
            else
            {
                status = new DisplayDriverStatusDto
                {
                    IsInstalled = false,
                    Architecture = RuntimeInformation.OSArchitecture.ToString(),
                    InstallPath = GetDefaultVddInstallPath(),
                    IsAdbAvailable = AdbClientProtocol.IsAdbAvailable()
                };
            }

            status.LanListenerActive = LanTransport.IsRunning && LanTransport.IsTcpBound;
            status.LocalLanIp = LanDisplayTransport.GetPrimaryLanIpAddress();
            status.LanBindError = LanTransport.LastBindError;

            lock (_stateLock)
            {
                _driverStatus = status;
            }
            NotifyStateChanged();
            return status;
        }

        public static string GetDefaultVddInstallPath() => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "Kerkenez",
            "connect",
            "VirtualDisplayDriver");

        public DisplayDriverStatusDto GetDriverStatus()
        {
            lock (_stateLock) return _driverStatus;
        }

        public DisplaySessionStateDto GetSessionState()
        {
            lock (_stateLock) return CloneSession(_sessionState);
        }

        public DisplayPendingPairRequestDto? GetPendingPairRequest()
        {
            lock (_stateLock)
            {
                if (_pendingPair != null && _pendingPair.ExpiresAtUnixMs > 0 &&
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > _pendingPair.ExpiresAtUnixMs)
                {
                    _pendingPair = null;
                }
                return _pendingPair;
            }
        }

        public List<DisplayDeviceDto> GetDevices()
        {
            if (_isUiSubprocess)
            {
                lock (_stateLock) return _uiImportedDevices.ToList();
            }

            var merged = new Dictionary<string, DisplayDeviceDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var trusted in TrustStore.GetDevices())
            {
                merged[trusted.DeviceId] = new DisplayDeviceDto
                {
                    DeviceId = trusted.DeviceId,
                    DeviceName = trusted.DeviceName,
                    DeviceModel = trusted.DeviceModel,
                    AdbSerial = trusted.LastAdbSerial,
                    IpAddress = trusted.LastKnownIp,
                    ControlPort = trusted.ControlPort > 0 ? trusted.ControlPort : _configService.Settings.DisplayControlPort,
                    IsPaired = true,
                    PreferredTransport = trusted.PreferredTransport,
                    AutoLaunchOnUsb = trusted.AutoLaunchOnUsb,
                    LastSeenUnixMs = trusted.LastSeenUnixMs
                };
            }

            foreach (var lan in LanTransport.GetReadyDevices())
            {
                if (merged.TryGetValue(lan.DeviceId, out var existing))
                {
                    existing.IsLanReady = true;
                    existing.IpAddress = lan.IpAddress;
                    existing.ControlPort = lan.ControlPort;
                    existing.LastSeenUnixMs = Math.Max(existing.LastSeenUnixMs, lan.LastSeenUnixMs);
                }
                else
                {
                    merged[lan.DeviceId] = lan;
                }
            }

            foreach (var usb in UsbTransport.GetReadyDevices())
            {
                var match = merged.Values.FirstOrDefault(m =>
                    string.Equals(m.DeviceId, usb.DeviceId, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(usb.AdbSerial) && string.Equals(m.AdbSerial, usb.AdbSerial, StringComparison.OrdinalIgnoreCase)));

                if (match == null)
                {
                    // Fallback for paired Wi-Fi devices without LastAdbSerial recorded yet
                    var modelMatches = merged.Values
                        .Where(m => m.IsPaired && string.IsNullOrWhiteSpace(m.AdbSerial) &&
                            ((!string.IsNullOrWhiteSpace(usb.DeviceModel) && string.Equals(m.DeviceModel, usb.DeviceModel, StringComparison.OrdinalIgnoreCase)) ||
                             (!string.IsNullOrWhiteSpace(usb.DeviceName) && string.Equals(m.DeviceName, usb.DeviceName, StringComparison.OrdinalIgnoreCase))))
                        .ToList();
                    if (modelMatches.Count == 1)
                    {
                        match = modelMatches[0];
                    }
                }

                if (match != null)
                {
                    match.IsUsbConnected = true;
                    match.IsUsbReady = usb.IsUsbReady;
                    match.IsCompanionAppInstalled = usb.IsCompanionAppInstalled;
                    match.AdbSerial = usb.AdbSerial;
                    if (string.IsNullOrWhiteSpace(match.DeviceModel)) match.DeviceModel = usb.DeviceModel;
                    if (!string.IsNullOrWhiteSpace(usb.DeviceName) &&
                        (string.IsNullOrWhiteSpace(match.DeviceName) ||
                         string.Equals(match.DeviceName, match.DeviceModel, StringComparison.OrdinalIgnoreCase)))
                    {
                        match.DeviceName = usb.DeviceName;
                    }
                    match.LastSeenUnixMs = Math.Max(match.LastSeenUnixMs, usb.LastSeenUnixMs);
                }
                else
                {
                    merged[usb.DeviceId] = usb;
                }
            }

            return merged.Values
                .OrderByDescending(d => d.IsPaired && d.IsUsbReady)
                .ThenByDescending(d => d.IsPaired && d.IsLanReady)
                .ThenByDescending(d => d.IsUsbReady)
                .ThenByDescending(d => d.IsLanReady)
                .ThenByDescending(d => d.IsPaired)
                .ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static DisplayDeviceDto? SelectPreferredReadyDevice(IEnumerable<DisplayDeviceDto> devices)
        {
            var list = devices as IList<DisplayDeviceDto> ?? devices.ToList();
            return list.FirstOrDefault(d => d.IsPaired && d.IsUsbReady)
                ?? list.FirstOrDefault(d => d.IsPaired && d.IsLanReady);
        }

        public async Task<bool> ConnectPreferredFromTrayAsync(CancellationToken ct = default)
        {
            if (_isUiSubprocess || _disposed) return false;
            if (!RefreshDriverStatus().IsInstalled) return false;

            var devices = GetDevices();
            bool hasPairedUsbReady = devices.Any(d => d.IsPaired && d.IsUsbReady);
            if (!hasPairedUsbReady && AdbClientProtocol.IsAdbAvailable())
            {
                try
                {
                    using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    scanCts.CancelAfter(900);
                    await UsbTransport.ScanOnceAsync(scanCts.Token).ConfigureAwait(false);
                    devices = GetDevices();
                }
                catch { }
            }

            var usbDev = devices.FirstOrDefault(d => d.IsPaired && d.IsUsbReady);
            if (usbDev != null)
            {
                if (await ConnectAsync(usbDev.DeviceId, "usb", ct).ConfigureAwait(false))
                {
                    return true;
                }

                if (GetSessionState().ErrorCode == DisplayErrorCodes.AppNotReady &&
                    !string.IsNullOrWhiteSpace(usbDev.AdbSerial) &&
                    usbDev.IsCompanionAppInstalled)
                {
                    await AdbClientProtocol.LaunchCompanionAppAsync(usbDev.AdbSerial, autoConnect: true, ct).ConfigureAwait(false);
                    for (int attempt = 0; attempt < 2 && !_disposed && !ct.IsCancellationRequested; attempt++)
                    {
                        await Task.Delay(800, ct).ConfigureAwait(false);
                        if (await ConnectAsync(usbDev.DeviceId, "usb", ct).ConfigureAwait(false))
                        {
                            return true;
                        }
                        if (GetSessionState().ErrorCode != DisplayErrorCodes.AppNotReady)
                        {
                            break;
                        }
                    }
                }
            }

            var lanDev = usbDev?.IsLanReady == true
                ? usbDev
                : devices.FirstOrDefault(d => d.IsPaired && d.IsLanReady);
            if (lanDev != null)
            {
                return await ConnectAsync(lanDev.DeviceId, "lan", ct).ConfigureAwait(false);
            }

            return false;
        }

        public void ImportSnapshot(
            DisplayDriverStatusDto? driverStatus,
            List<DisplayDeviceDto>? devices,
            DisplaySessionStateDto? session,
            DisplayPendingPairRequestDto? pendingPair)
        {
            lock (_stateLock)
            {
                if (driverStatus != null) _driverStatus = driverStatus;
                _uiImportedDevices = devices ?? new();
                if (session != null) _sessionState = session;
                _pendingPair = pendingPair;
            }
        }

        public DisplayPendingPairRequestDto GenerateQrPairingSession()
        {
            var (pin, expires) = TrustStore.CreatePairingPin(TimeSpan.FromMinutes(5));
            string localIp = LanDisplayTransport.GetPrimaryLanIpAddress();
            int port = _configService.Settings.DisplayControlPort > 0 ? _configService.Settings.DisplayControlPort : 1760;
            string fp = _certificateService.CertificateSha256Fingerprint;

            string qr = DisplayTrustStore.BuildQrPairingUri(
                _configService.Settings.DeviceId,
                _configService.Settings.DeviceName,
                fp,
                localIp,
                port,
                pin);

            var pending = new DisplayPendingPairRequestDto
            {
                DeviceId = _configService.Settings.DeviceId,
                DeviceName = _configService.Settings.DeviceName,
                DeviceModel = Environment.MachineName,
                CertFingerprint = fp,
                VerificationPin = pin,
                Transport = "lan",
                QrPayload = qr,
                LocalIp = localIp,
                ControlPort = port,
                ExpiresAtUnixMs = expires,
                IsOutgoing = true
            };

            lock (_stateLock)
            {
                _pendingPair = pending;
            }

            // Ensure LAN listener is active so the Android app can connect right away
            if (!_isUiSubprocess)
            {
                _ = EnsureWatchersRunningAsync();
            }

            NotifyStateChanged();
            return pending;
        }

        public async Task<(bool Ok, string Message)> PairUsbDeviceAsync(string deviceId, string? explicitPin = null, CancellationToken ct = default)
        {
            var device = GetDevices().FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            if (device == null || string.IsNullOrWhiteSpace(device.AdbSerial))
            {
                return (false, "USB device is not connected via ADB.");
            }

            string serial = device.AdbSerial;
            int remotePort = _configService.Settings.DisplayControlPort > 0 ? _configService.Settings.DisplayControlPort : 1760;
            int localPort = 0;

            try
            {
                localPort = await AdbClientProtocol.ForwardTcpAsync(serial, 0, remotePort, ct).ConfigureAwait(false);
                using var tcp = new TcpClient();
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(5000);
                await tcp.ConnectAsync(IPAddress.Loopback, localPort, connectCts.Token).ConfigureAwait(false);

                using var channel = await DisplayControlChannel.AuthenticateAsClientAsync(
                    tcp,
                    _certificateService.Certificate,
                    TrustStore,
                    allowUnpairedForPairing: true,
                    ct: connectCts.Token).ConfigureAwait(false);

                string pin = string.IsNullOrWhiteSpace(explicitPin)
                    ? System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6")
                    : explicitPin.Trim();

                await channel.SendAsync(DisplayMessageTypes.PairRequest, new DisplayPairRequestPayload
                {
                    DeviceId = _configService.Settings.DeviceId,
                    DeviceName = _configService.Settings.DeviceName,
                    DeviceModel = Environment.MachineName,
                    CertFingerprint = DisplayTrustStore.NormalizeFingerprint(_certificateService.CertificateSha256Fingerprint),
                    Pin = pin,
                    Transport = "usb",
                    LocalIp = LanDisplayTransport.GetPrimaryLanIpAddress(),
                    ControlPort = remotePort
                }, ConnectJsonContext.Default.DisplayPairRequestPayload, ct: connectCts.Token).ConfigureAwait(false);

                var replyEnv = await channel.ReceiveAsync(connectCts.Token).ConfigureAwait(false);
                if (replyEnv == null || replyEnv.Type != DisplayMessageTypes.PairResponse)
                {
                    return (false, "Invalid pairing response from device.");
                }

                var resp = DisplayProtocolCodec.UnpackPayload(replyEnv, ConnectJsonContext.Default.DisplayPairResponsePayload);
                if (resp == null || !resp.Accepted)
                {
                    return (false, resp?.Message ?? "Pairing declined on device.");
                }

                TrustStore.AddOrUpdateDevice(new DisplayTrustedDevice
                {
                    DeviceId = resp.DeviceId,
                    DeviceName = string.IsNullOrWhiteSpace(resp.DeviceName) ? device.DeviceModel : resp.DeviceName,
                    DeviceModel = string.IsNullOrWhiteSpace(resp.DeviceModel) ? device.DeviceModel : resp.DeviceModel,
                    CertFingerprintSha256 = resp.CertFingerprint,
                    LastAdbSerial = serial,
                    ControlPort = remotePort
                });

                NotifyStateChanged();
                return (true, "Paired over USB.");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
            finally
            {
                if (localPort > 0)
                {
                    await AdbClientProtocol.KillForwardAsync(serial, localPort).ConfigureAwait(false);
                }
            }
        }

        public void RespondToPendingPairRequest(bool accepted)
        {
            TaskCompletionSource<DisplayPairResponsePayload?>? tcs;
            DisplayPendingPairRequestDto? pending;
            lock (_stateLock)
            {
                tcs = _pendingIncomingPairApproval;
                pending = _pendingPair;
                _pendingIncomingPairApproval = null;
                _pendingPair = null;
            }

            if (pending != null && !pending.IsOutgoing && tcs != null)
            {
                if (accepted)
                {
                    TrustStore.AddOrUpdateDevice(new DisplayTrustedDevice
                    {
                        DeviceId = pending.DeviceId,
                        DeviceName = pending.DeviceName,
                        DeviceModel = pending.DeviceModel,
                        CertFingerprintSha256 = pending.CertFingerprint,
                        ControlPort = pending.ControlPort > 0 ? pending.ControlPort : _configService.Settings.DisplayControlPort
                    });

                    tcs.TrySetResult(new DisplayPairResponsePayload
                    {
                        Accepted = true,
                        DeviceId = _configService.Settings.DeviceId,
                        DeviceName = _configService.Settings.DeviceName,
                        DeviceModel = Environment.MachineName,
                        CertFingerprint = DisplayTrustStore.NormalizeFingerprint(_certificateService.CertificateSha256Fingerprint)
                    });
                }
                else
                {
                    tcs.TrySetResult(new DisplayPairResponsePayload
                    {
                        Accepted = false,
                        ErrorCode = DisplayErrorCodes.PairRejected,
                        Message = "Pairing declined on Windows."
                    });
                }
            }
            else if (!accepted)
            {
                TrustStore.ClearPairingPin();
            }

            NotifyStateChanged();
        }

        public async Task<bool> ConnectAsync(string deviceId, string? preferredTransportOverride = null, CancellationToken ct = default)
        {
            if (_isUiSubprocess)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand
                {
                    Command = "display_connect",
                    DeviceId = deviceId,
                    Transport = preferredTransportOverride
                });
                return true;
            }

            if (HasActiveSession)
            {
                await DisconnectAsync(DisplayErrorCodes.UserStopped).ConfigureAwait(false);
            }

            var driverStatus = RefreshDriverStatus();
            if (!driverStatus.IsInstalled)
            {
                SetError(deviceId, null, DisplayErrorCodes.DriverMissing, "Display driver is not installed. Click Install Display Drivers first.");
                return false;
            }

            var device = GetDevices().FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            if (device == null)
            {
                SetError(deviceId, null, DisplayErrorCodes.AppNotReady, "Device not found or offline.");
                return false;
            }

            string transportChoice = SelectTransport(device, preferredTransportOverride);
            if (string.IsNullOrEmpty(transportChoice))
            {
                SetError(device.DeviceId, device.DeviceName, DisplayErrorCodes.AppNotReady, "Device is not ready on USB or Wi-Fi.");
                return false;
            }

            SetSessionState(new DisplaySessionStateDto
            {
                State = DisplaySessionPhase.Handshaking,
                DeviceId = device.DeviceId,
                DeviceName = device.DeviceName,
                Transport = transportChoice
            });

            _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var sessionCt = _sessionCts.Token;

            DisplaySessionEndpoints? endpoints = null;
            DisplayControlChannel? control = null;

            try
            {
                IDisplayTransport transport = transportChoice == "usb" ? UsbTransport : LanTransport;
                endpoints = await transport.OpenSessionChannelsAsync(device, sessionCt).ConfigureAwait(false);

                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
                connectCts.CancelAfter(6000);

                var tcp = new TcpClient { NoDelay = true };
                await tcp.ConnectAsync(endpoints.ControlHost, endpoints.ControlPort, connectCts.Token).ConfigureAwait(false);

                control = await DisplayControlChannel.AuthenticateAsClientAsync(
                    tcp,
                    _certificateService.Certificate,
                    TrustStore,
                    allowUnpairedForPairing: false,
                    ct: connectCts.Token).ConfigureAwait(false);

                var negResult = await NegotiatePreLaunchAsync(
                    control,
                    transportChoice,
                    _configService.Settings,
                    device.AdbSerial,
                    endpoints.ListenForMedia,
                    _sessionAdbForwards,
                    connectCts.Token).ConfigureAwait(false);

                if (!negResult.Ok || negResult.Session == null)
                {
                    await CleanupFailedConnectAsync(control, endpoints).ConfigureAwait(false);
                    SetError(device.DeviceId, device.DeviceName, negResult.ErrorCode ?? DisplayErrorCodes.AppNotReady,
                        negResult.ErrorMessage ?? "Pre-launch handshake failed.");
                    return false;
                }

                _activeControlChannel = control;
                _activeEndpoints = endpoints;
                var session = negResult.Session;

                if (transportChoice == "usb" && control.MatchedTrustedDevice != null && !string.IsNullOrWhiteSpace(device.AdbSerial))
                {
                    TrustStore.TouchLastSeen(control.MatchedTrustedDevice.DeviceId, adbSerial: device.AdbSerial);
                }

                SetSessionState(new DisplaySessionStateDto
                {
                    State = DisplaySessionPhase.StartingDriver,
                    DeviceId = session.DeviceId,
                    DeviceName = session.DeviceName,
                    Transport = session.Transport,
                    Width = session.Width,
                    Height = session.Height,
                    RefreshHz = session.RefreshHz,
                    DpiScalePercent = session.DpiScalePercent,
                    Codec = session.Codec,
                    VideoTransport = session.VideoTransport,
                    Orientation = session.Orientation
                });

                return await ActivateDriverAndWorkerAsync(session, control, sessionCt).ConfigureAwait(false);
            }
            catch (AuthenticationException ex)
            {
                await CleanupFailedConnectAsync(control, endpoints).ConfigureAwait(false);
                SetError(device.DeviceId, device.DeviceName, DisplayErrorCodes.CertMismatch,
                    $"Display certificate mismatch or device not paired: {ex.Message}");
                return false;
            }
            catch (OperationCanceledException)
            {
                await CleanupFailedConnectAsync(control, endpoints).ConfigureAwait(false);
                SetError(device.DeviceId, device.DeviceName, DisplayErrorCodes.Timeout, "Connection timed out waiting for companion app.");
                return false;
            }
            catch (Exception ex)
            {
                await CleanupFailedConnectAsync(control, endpoints).ConfigureAwait(false);
                SetError(device.DeviceId, device.DeviceName, DisplayErrorCodes.AppNotReady, $"Could not connect to companion app: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Executes the strict kdisp/1 pre-launch negotiation BEFORE touching MttVDD.
        /// Public/internal so unit tests can verify happy and failure paths directly over loopback TLS.
        /// </summary>
        public static Task<DisplayNegotiationResult> NegotiatePreLaunchAsync(
            DisplayControlChannel control,
            string transport,
            AppSettings settings,
            string? adbSerial,
            bool listenForMedia,
            List<(string Serial, int LocalPort)>? trackedForwards,
            CancellationToken ct)
            => NegotiatePreLaunchAsync(control, transport, settings, adbSerial, listenForMedia, trackedForwards, null, ct);

        public static async Task<DisplayNegotiationResult> NegotiatePreLaunchAsync(
            DisplayControlChannel control,
            string transport,
            AppSettings settings,
            string? adbSerial,
            bool listenForMedia,
            List<(string Serial, int LocalPort)>? trackedForwards,
            List<(string Serial, int RemotePort)>? trackedReverses,
            CancellationToken ct)
        {
            string sessionId = Guid.NewGuid().ToString("N");
            string sessionToken = Guid.NewGuid().ToString("N");

            // 1. Send DisplayHello
            await control.SendAsync(DisplayMessageTypes.Hello, new DisplayHelloPayload
            {
                ProtocolVersion = DisplayMessageTypes.ProtocolVersion,
                DeviceId = settings.DeviceId,
                DeviceName = settings.DeviceName,
                DeviceModel = Environment.MachineName,
                Transport = transport,
                Role = "pc",
                LocalIp = LanDisplayTransport.GetPrimaryLanIpAddress(),
                ControlPort = settings.DisplayControlPort > 0 ? settings.DisplayControlPort : 1760
            }, ConnectJsonContext.Default.DisplayHelloPayload, sessionId, ct).ConfigureAwait(false);

            // 2. Receive DisplayCapabilities or DisplayError
            var capEnv = await control.ReceiveAsync(ct).ConfigureAwait(false);
            if (capEnv == null)
            {
                return new DisplayNegotiationResult { Ok = false, ErrorCode = DisplayErrorCodes.AppNotReady, ErrorMessage = "Companion app closed connection." };
            }
            if (capEnv.Type == DisplayMessageTypes.Error)
            {
                var err = DisplayProtocolCodec.UnpackPayload(capEnv, ConnectJsonContext.Default.DisplayErrorPayload);
                return new DisplayNegotiationResult { Ok = false, ErrorCode = err?.Code ?? DisplayErrorCodes.AppNotReady, ErrorMessage = err?.Message ?? "Peer returned an error." };
            }
            if (capEnv.Type != DisplayMessageTypes.Capabilities)
            {
                return new DisplayNegotiationResult { Ok = false, ErrorCode = DisplayErrorCodes.InternalError, ErrorMessage = $"Unexpected message: {capEnv.Type}" };
            }

            var caps = DisplayProtocolCodec.UnpackPayload(capEnv, ConnectJsonContext.Default.DisplayCapabilitiesPayload);
            if (caps == null)
            {
                return new DisplayNegotiationResult { Ok = false, ErrorCode = DisplayErrorCodes.UnsupportedMode, ErrorMessage = "Invalid capabilities payload." };
            }

            // 3. Validate mode strictly
            int width = caps.RequestedWidth > 0 ? caps.RequestedWidth : caps.PanelWidth;
            int height = caps.RequestedHeight > 0 ? caps.RequestedHeight : caps.PanelHeight;
            int refreshHz = caps.RequestedRefreshHz > 0 ? caps.RequestedRefreshHz : (caps.SupportedRefreshRatesHz.Count > 0 ? caps.SupportedRefreshRatesHz.Max() : 60);

            if (width < 320 || width > 7680 || height < 240 || height > 4320 || refreshHz < 24 || refreshHz > 240)
            {
                await control.SendAsync(DisplayMessageTypes.Error, new DisplayErrorPayload
                {
                    Code = DisplayErrorCodes.UnsupportedMode,
                    Message = $"Requested mode {width}x{height}@{refreshHz}Hz is out of supported range."
                }, ConnectJsonContext.Default.DisplayErrorPayload, sessionId, ct).ConfigureAwait(false);

                return new DisplayNegotiationResult
                {
                    Ok = false,
                    ErrorCode = DisplayErrorCodes.UnsupportedMode,
                    ErrorMessage = $"Requested mode {width}x{height}@{refreshHz}Hz is out of supported range."
                };
            }

            // Ensure even dimensions for YUV420 / NV12 hardware encoding
            width = width & ~1;
            height = height & ~1;

            string codec = SelectCodec(caps.SupportedCodecs, settings.DisplayPreferredCodec);
            int bitrate = ComputeTargetBitrateKbps(width, height, refreshHz, caps.MaxBitrateKbps, settings.DisplayQualityPreset, transport);
            string orientation = width >= height ? "landscape" : "portrait";

            var fallbacks = caps.SupportedRefreshRatesHz
                .Where(r => r >= 24 && r <= 240 && r != refreshHz)
                .Distinct()
                .OrderByDescending(r => r)
                .ToList();

            int offerVideoPort = caps.VideoListenPort > 0 ? caps.VideoListenPort : 1761;
            int offerInputPort = caps.InputListenPort > 0 ? caps.InputListenPort : 1762;
            string mediaMode = listenForMedia ? "pc_listen" : "android_listen";
            bool peerSupportsUdp = caps.SupportedVideoTransports?.Any(t => string.Equals(t, "udp", StringComparison.OrdinalIgnoreCase)) ?? false;
            string videoTransport = (string.Equals(transport, "lan", StringComparison.OrdinalIgnoreCase) && listenForMedia && peerSupportsUdp)
                ? "udp"
                : "tcp";

            if (listenForMedia)
            {
                // Let the worker pick ephemeral ports, or allocate free ones now
                offerVideoPort = videoTransport == "udp" ? AllocateEphemeralUdpPort() : AllocateEphemeralPort();
                offerInputPort = AllocateEphemeralPort();
            }

            // 4. Send DisplaySessionOffer
            await control.SendAsync(DisplayMessageTypes.SessionOffer, new DisplaySessionOfferPayload
            {
                SessionToken = sessionToken,
                Width = width,
                Height = height,
                RefreshHz = refreshHz,
                Codec = codec,
                BitrateKbps = bitrate,
                VideoPort = offerVideoPort,
                InputPort = offerInputPort,
                CursorChannelEnabled = false,
                DpiScalePercent = Math.Clamp(caps.RecommendedScalePercent > 0 ? caps.RecommendedScalePercent : 100, 100, 300),
                Orientation = orientation,
                MediaMode = mediaMode,
                VideoTransport = videoTransport
            }, ConnectJsonContext.Default.DisplaySessionOfferPayload, sessionId, ct).ConfigureAwait(false);

            // 5. Wait for DisplaySessionReady
            var readyEnv = await control.ReceiveAsync(ct).ConfigureAwait(false);
            if (readyEnv == null)
            {
                return new DisplayNegotiationResult { Ok = false, ErrorCode = DisplayErrorCodes.AppNotReady, ErrorMessage = "Companion app closed before confirming session." };
            }
            if (readyEnv.Type == DisplayMessageTypes.Error)
            {
                var err = DisplayProtocolCodec.UnpackPayload(readyEnv, ConnectJsonContext.Default.DisplayErrorPayload);
                return new DisplayNegotiationResult { Ok = false, ErrorCode = err?.Code ?? DisplayErrorCodes.AppNotReady, ErrorMessage = err?.Message ?? "Peer rejected session offer." };
            }
            if (readyEnv.Type != DisplayMessageTypes.SessionReady)
            {
                return new DisplayNegotiationResult { Ok = false, ErrorCode = DisplayErrorCodes.InternalError, ErrorMessage = $"Unexpected response: {readyEnv.Type}" };
            }

            var ready = DisplayProtocolCodec.UnpackPayload(readyEnv, ConnectJsonContext.Default.DisplaySessionReadyPayload);
            if (ready == null || !ready.Accepted)
            {
                return new DisplayNegotiationResult { Ok = false, ErrorCode = DisplayErrorCodes.AppNotReady, ErrorMessage = ready?.Message ?? "Session declined by companion app." };
            }

            int finalVideoPort = ready.VideoPort > 0 ? ready.VideoPort : offerVideoPort;
            int finalInputPort = ready.InputPort > 0 ? ready.InputPort : offerInputPort;
            string finalVideoTransport = !string.IsNullOrWhiteSpace(ready.VideoTransport) ? ready.VideoTransport : videoTransport;
            string videoHost = listenForMedia ? "0.0.0.0" : "127.0.0.1";
            string inputHost = listenForMedia ? "0.0.0.0" : "127.0.0.1";

            // Set up ADB forwards for the two independent media sockets when PC initiates over USB
            if (!listenForMedia && transport == "usb" && !string.IsNullOrWhiteSpace(adbSerial))
            {
                var (lv, li) = await AdbUsbDisplayTransport.ForwardMediaPortsAsync(adbSerial, finalVideoPort, finalInputPort, ct).ConfigureAwait(false);
                trackedForwards?.Add((adbSerial, lv));
                trackedForwards?.Add((adbSerial, li));
                finalVideoPort = lv;
                finalInputPort = li;
            }
            // Set up ADB reverses when Android initiates over USB reverse (pc_listen)
            else if (listenForMedia && transport == "usb" && !string.IsNullOrWhiteSpace(adbSerial))
            {
                bool vOk = await AdbClientProtocol.ReverseTcpAsync(adbSerial, finalVideoPort, finalVideoPort, ct).ConfigureAwait(false);
                bool iOk = await AdbClientProtocol.ReverseTcpAsync(adbSerial, finalInputPort, finalInputPort, ct).ConfigureAwait(false);
                if (vOk) trackedReverses?.Add((adbSerial, finalVideoPort));
                if (iOk) trackedReverses?.Add((adbSerial, finalInputPort));
                if (!vOk || !iOk)
                {
                    if (vOk) await AdbClientProtocol.KillReverseAsync(adbSerial, finalVideoPort, CancellationToken.None).ConfigureAwait(false);
                    if (iOk) await AdbClientProtocol.KillReverseAsync(adbSerial, finalInputPort, CancellationToken.None).ConfigureAwait(false);
                    return new DisplayNegotiationResult
                    {
                        Ok = false,
                        ErrorCode = DisplayErrorCodes.TransportLost,
                        ErrorMessage = "Failed to set up ADB reverse tunnels for USB media streams."
                    };
                }
            }

            var trusted = control.MatchedTrustedDevice;
            return new DisplayNegotiationResult
            {
                Ok = true,
                Session = new NegotiatedDisplaySession
                {
                    SessionId = sessionId,
                    SessionToken = sessionToken,
                    DeviceId = trusted?.DeviceId ?? "unknown",
                    DeviceName = trusted?.DeviceName ?? "Android Display",
                    Transport = transport,
                    Width = width,
                    Height = height,
                    RefreshHz = refreshHz,
                    DpiScalePercent = Math.Clamp(caps.RecommendedScalePercent > 0 ? caps.RecommendedScalePercent : 100, 100, 300),
                    DpiScaleExplicit = caps.DpiScaleExplicit,
                    Codec = codec,
                    BitrateKbps = bitrate,
                    Orientation = orientation,
                    FallbackRefreshHz = fallbacks,
                    VideoHost = videoHost,
                    VideoPort = finalVideoPort,
                    InputHost = inputHost,
                    InputPort = finalInputPort,
                    ListenForMedia = listenForMedia,
                    VideoTransport = finalVideoTransport,
                    Digitizer = caps.Digitizer ?? new DisplayDigitizerCapabilities()
                }
            };
        }

        private async Task<bool> ActivateDriverAndWorkerAsync(NegotiatedDisplaySession session, DisplayControlChannel control, CancellationToken ct)
        {
            string pipeName = "KerkenezDisplaySession_" + session.SessionId;
            var pipeServer = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
            _workerPipeServer = pipeServer;

            // Spawn --display-session subprocess FIRST so we can pass its PID to KerkenezDisplayBroker crash watchdog!
            string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "KerkenezConnect.exe");
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"--display-session --pipe \"{pipeName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory
            };

            Process? worker = null;
            try
            {
                worker = Process.Start(psi);
                if (worker == null)
                {
                    throw new InvalidOperationException("Failed to start --display-session worker process.");
                }
                _workerProcess = worker;
                worker.EnableRaisingEvents = true;
                worker.Exited += (s, e) =>
                {
                    _ = Task.Run(() => HandleUnexpectedWorkerExitAsync());
                };

                // Wait for worker to connect to pipe
                using var pipeConnectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pipeConnectCts.CancelAfter(5000);
                await pipeServer.WaitForConnectionAsync(pipeConnectCts.Token).ConfigureAwait(false);

                // Enable virtual display driver via broker (passes worker.Id for kernel crash watchdog!)
                string gdiDeviceName = string.Empty;
                if (EnableDriverAsync != null)
                {
                    var (drvOk, devName, drvErr) = await EnableDriverAsync(session, worker.Id, ct).ConfigureAwait(false);
                    if (!drvOk || string.IsNullOrWhiteSpace(devName))
                    {
                        await control.SendAsync(DisplayMessageTypes.Error, new DisplayErrorPayload
                        {
                            Code = DisplayErrorCodes.DriverError,
                            Message = drvErr ?? "Failed to enable virtual display driver."
                        }, ConnectJsonContext.Default.DisplayErrorPayload, session.SessionId, CancellationToken.None).ConfigureAwait(false);

                        await DisconnectAsync(DisplayErrorCodes.DriverError).ConfigureAwait(false);
                        SetError(session.DeviceId, session.DeviceName, DisplayErrorCodes.DriverError, drvErr ?? "Failed to enable virtual display driver.");
                        return false;
                    }
                    gdiDeviceName = devName;
                }

                // Send launch config to worker
                var writer = new StreamWriter(pipeServer, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                lock (_workerPipeLock) _workerPipeWriter = writer;

                var launchConfig = new DisplaySessionLaunchConfig
                {
                    SessionId = session.SessionId,
                    SessionToken = session.SessionToken,
                    DaemonPid = Environment.ProcessId,
                    DeviceId = session.DeviceId,
                    DeviceName = session.DeviceName,
                    Transport = session.Transport,
                    GdiDeviceName = gdiDeviceName,
                    Width = session.Width,
                    Height = session.Height,
                    RefreshHz = session.RefreshHz,
                    InitialDpiScalePercent = TrustStore.GetSavedDpiScale(session.DeviceId, session.Width, session.Height) ?? session.DpiScalePercent,
                    Codec = session.Codec,
                    BitrateKbps = session.BitrateKbps,
                    QualityPreset = _configService.Settings.DisplayQualityPreset,
                    CursorChannelEnabled = false,
                    VideoHost = session.VideoHost,
                    VideoPort = session.VideoPort,
                    InputHost = session.InputHost,
                    InputPort = session.InputPort,
                    ListenForMedia = session.ListenForMedia,
                    VideoTransport = session.VideoTransport,
                    SupportsStylus = session.Digitizer.HasStylus,
                    MaxTouchContacts = Math.Clamp(session.Digitizer.MaxTouchContacts, 1, 10)
                };

                string cfgJson = JsonSerializer.Serialize(launchConfig, ConnectJsonContext.Default.DisplaySessionLaunchConfig);
                await writer.WriteLineAsync(cfgJson).ConfigureAwait(false);

                SetSessionState(new DisplaySessionStateDto
                {
                    State = DisplaySessionPhase.Active,
                    DeviceId = session.DeviceId,
                    DeviceName = session.DeviceName,
                    Transport = session.Transport,
                    Width = session.Width,
                    Height = session.Height,
                    RefreshHz = session.RefreshHz,
                    DpiScalePercent = session.DpiScalePercent,
                    Codec = session.Codec,
                    VideoTransport = session.VideoTransport,
                    Orientation = session.Orientation
                });

                // Start background loops for control channel, heartbeat, and worker telemetry
                _ = Task.Run(() => WorkerPipeReadLoopAsync(pipeServer, control, session.SessionId, ct));
                _ = Task.Run(() => ControlReceiveLoopAsync(control, ct));
                _ = Task.Run(() => HeartbeatLoopAsync(control, session.SessionId, session.Transport, ct));
                return true;
            }
            catch (Exception ex)
            {
                await DisconnectAsync(DisplayErrorCodes.InternalError).ConfigureAwait(false);
                SetError(session.DeviceId, session.DeviceName, DisplayErrorCodes.InternalError, ex.Message);
                return false;
            }
        }

        private async Task WorkerPipeReadLoopAsync(NamedPipeServerStream pipe, DisplayControlChannel control, string sessionId, CancellationToken ct)
        {
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                try
                {
                    string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line == null) break;
                    var msg = JsonSerializer.Deserialize(line, ConnectJsonContext.Default.DisplaySessionWorkerMessage);
                    if (msg == null) continue;

                    switch (msg.Type)
                    {
                        case "stats":
                            lock (_stateLock)
                            {
                                _sessionState.Fps = msg.Fps;
                                _sessionState.BitrateKbps = msg.BitrateKbps;
                                _sessionState.RttMs = _lastHeartbeatRttMs > 0 ? _lastHeartbeatRttMs : msg.RttMs;
                                _sessionState.DroppedFrames = msg.DroppedFrames;
                                if (!string.IsNullOrWhiteSpace(msg.EncoderName)) _sessionState.EncoderName = msg.EncoderName;
                            }
                            NotifyStateChanged();
                            break;

                        case "orientation":
                            lock (_stateLock)
                            {
                                if (msg.Width > 0) _sessionState.Width = msg.Width;
                                if (msg.Height > 0) _sessionState.Height = msg.Height;
                                if (msg.RefreshHz > 0) _sessionState.RefreshHz = msg.RefreshHz;
                                if (!string.IsNullOrWhiteSpace(msg.Orientation)) _sessionState.Orientation = msg.Orientation;
                            }
                            NotifyStateChanged();
                            _ = control.SendAsync(DisplayMessageTypes.OrientationChanged, new DisplayOrientationChangedPayload
                            {
                                Width = msg.Width,
                                Height = msg.Height,
                                Orientation = msg.Orientation ?? "landscape",
                                RotationDegrees = msg.RotationDegrees,
                                RefreshHz = msg.RefreshHz
                            }, ConnectJsonContext.Default.DisplayOrientationChangedPayload, sessionId, ct);
                            break;

                        case "dpi_changed":
                            if (msg.DpiScalePercent is >= 100 and <= 500)
                            {
                                string? devId;
                                lock (_stateLock)
                                {
                                    _sessionState.DpiScalePercent = msg.DpiScalePercent;
                                    devId = _sessionState.DeviceId;
                                }
                                if (!string.IsNullOrWhiteSpace(devId))
                                {
                                    TrustStore.UpdateSavedDpiScale(devId, msg.Width, msg.Height, msg.DpiScalePercent);
                                }
                                NotifyStateChanged();
                            }
                            break;

                        case "log":
                            EventBus.Publish(new LogMessageEvent(msg.Level ?? "INFO", "DISPLAY", msg.Message ?? ""));
                            break;

                        case "error":
                            EventBus.Publish(new LogMessageEvent("ERROR", "DISPLAY", msg.Message ?? msg.Code ?? "Session error"));
                            _ = DisconnectAsync(msg.Code ?? DisplayErrorCodes.EncoderError, msg.Message);
                            return;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    break;
                }
            }
        }

        private async Task ControlReceiveLoopAsync(DisplayControlChannel control, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var env = await control.ReceiveAsync(ct).ConfigureAwait(false);
                    if (env == null)
                    {
                        _ = DisconnectAsync(DisplayErrorCodes.TransportLost, "Connection closed by companion app.");
                        break;
                    }

                    switch (env.Type)
                    {
                        case DisplayMessageTypes.HeartbeatPing:
                            var ping = DisplayProtocolCodec.UnpackPayload(env, ConnectJsonContext.Default.DisplayHeartbeatPayload);
                            if (ping != null)
                            {
                                await control.SendAsync(DisplayMessageTypes.HeartbeatPong, ping, ConnectJsonContext.Default.DisplayHeartbeatPayload, env.SessionId, ct).ConfigureAwait(false);
                            }
                            break;

                        case DisplayMessageTypes.HeartbeatPong:
                            var pong = DisplayProtocolCodec.UnpackPayload(env, ConnectJsonContext.Default.DisplayHeartbeatPayload);
                            if (pong != null)
                            {
                                long nowUs = Stopwatch.GetTimestamp() * 1_000_000L / Stopwatch.Frequency;
                                long rttUs = Math.Max(0, nowUs - pong.TimestampUs);
                                long rttMs = rttUs / 1000;
                                Interlocked.Exchange(ref _lastHeartbeatRttMs, rttMs);
                                SendWorkerCommand(new DisplaySessionWorkerMessage { Type = "rtt", RttMs = rttMs });
                            }
                            break;

                        case DisplayMessageTypes.RequestKeyFrame:
                            SendWorkerCommand(new DisplaySessionWorkerMessage { Type = "keyframe" });
                            break;

                        case DisplayMessageTypes.Stop:
                            var stop = DisplayProtocolCodec.UnpackPayload(env, ConnectJsonContext.Default.DisplayStopPayload);
                            _ = DisconnectAsync(stop?.Reason ?? DisplayErrorCodes.UserStopped);
                            return;

                        case DisplayMessageTypes.Error:
                            var err = DisplayProtocolCodec.UnpackPayload(env, ConnectJsonContext.Default.DisplayErrorPayload);
                            _ = DisconnectAsync(err?.Code ?? DisplayErrorCodes.InternalError, err?.Message);
                            return;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    _ = DisconnectAsync(DisplayErrorCodes.TransportLost, "Control channel lost.");
                    break;
                }
            }
        }

        private async Task HeartbeatLoopAsync(DisplayControlChannel control, string sessionId, string transport, CancellationToken ct)
        {
            long seq = 0;
            int missCount = 0;
            int maxMisses = transport == "lan" ? 5 : 10; // 2.5 s timeout on LAN

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    long nowUs = Stopwatch.GetTimestamp() * 1_000_000L / Stopwatch.Frequency;
                    await control.SendAsync(DisplayMessageTypes.HeartbeatPing, new DisplayHeartbeatPayload
                    {
                        Seq = ++seq,
                        TimestampUs = nowUs
                    }, ConnectJsonContext.Default.DisplayHeartbeatPayload, sessionId, ct).ConfigureAwait(false);
                    missCount = 0;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    missCount++;
                    if (missCount >= maxMisses)
                    {
                        _ = DisconnectAsync(DisplayErrorCodes.TransportLost, "Heartbeat timed out.");
                        break;
                    }
                }
            }
        }

        private async Task HandleIncomingLanConnectionAsync(IncomingDisplayConnectionEventArgs args)
        {
            DisplayControlChannel? control = null;
            try
            {
                bool allowPairing = TrustStore.HasActivePairingPin();
                control = await DisplayControlChannel.AuthenticateAsServerAsync(
                    args.Client,
                    _certificateService.Certificate,
                    TrustStore,
                    allowUnpairedForPairing: allowPairing).ConfigureAwait(false);

                var firstEnv = await control.ReceiveAsync().ConfigureAwait(false);
                if (firstEnv == null)
                {
                    control.Dispose();
                    return;
                }

                if (firstEnv.Type == DisplayMessageTypes.PairRequest)
                {
                    await HandleIncomingPairRequestAsync(control, firstEnv, args.RemoteIp).ConfigureAwait(false);
                    control.Dispose();
                    return;
                }

                if (!control.IsTrusted)
                {
                    await control.SendAsync(DisplayMessageTypes.Error, new DisplayErrorPayload
                    {
                        Code = DisplayErrorCodes.Unpaired,
                        Message = "Device is not paired for Second Display."
                    }, ConnectJsonContext.Default.DisplayErrorPayload).ConfigureAwait(false);
                    control.Dispose();
                    return;
                }

                if (firstEnv.Type == DisplayMessageTypes.Hello)
                {
                    // Android-initiated launch!
                    if (HasActiveSession)
                    {
                        await DisconnectAsync(DisplayErrorCodes.UserStopped).ConfigureAwait(false);
                    }

                    var driverStatus = RefreshDriverStatus();
                    if (!driverStatus.IsInstalled)
                    {
                        await control.SendAsync(DisplayMessageTypes.Error, new DisplayErrorPayload
                        {
                            Code = DisplayErrorCodes.DriverMissing,
                            Message = "Virtual Display Driver is not installed on this PC."
                        }, ConnectJsonContext.Default.DisplayErrorPayload).ConfigureAwait(false);
                        control.Dispose();
                        return;
                    }

                    bool isUsbReverse = IPAddress.TryParse(args.RemoteIp, out var remIp) && IPAddress.IsLoopback(remIp);
                    string transport = isUsbReverse ? "usb" : "lan";
                    string? adbSerial = null;
                    if (isUsbReverse)
                    {
                        var matched = control.MatchedTrustedDevice;
                        var readyUsb = UsbTransport.GetReadyDevices().FirstOrDefault(u =>
                            (matched != null && string.Equals(u.DeviceId, matched.DeviceId, StringComparison.OrdinalIgnoreCase)) ||
                            (matched != null && !string.IsNullOrWhiteSpace(matched.LastAdbSerial) && string.Equals(u.AdbSerial, matched.LastAdbSerial, StringComparison.OrdinalIgnoreCase)));
                        adbSerial = readyUsb?.AdbSerial ?? matched?.LastAdbSerial;
                    }

                    EventBus.Publish(new LogMessageEvent("INFO", "DISPLAY",
                        $"Android-initiated display launch from {control.MatchedTrustedDevice?.DeviceName ?? args.RemoteIp} via {transport.ToUpperInvariant()}"));

                    _sessionCts = new CancellationTokenSource();
                    var neg = await NegotiatePreLaunchAsync(
                        control,
                        transport,
                        _configService.Settings,
                        adbSerial,
                        listenForMedia: true,
                        _sessionAdbForwards,
                        _sessionAdbReverses,
                        _sessionCts.Token).ConfigureAwait(false);

                    if (!neg.Ok || neg.Session == null)
                    {
                        control.Dispose();
                        SetError(control.MatchedTrustedDevice?.DeviceId, control.MatchedTrustedDevice?.DeviceName,
                            neg.ErrorCode ?? DisplayErrorCodes.AppNotReady, neg.ErrorMessage ?? "Handshake failed.");
                        return;
                    }

                    var s = neg.Session;
                    SetSessionState(new DisplaySessionStateDto
                    {
                        State = DisplaySessionPhase.StartingDriver,
                        DeviceId = s.DeviceId,
                        DeviceName = s.DeviceName,
                        Transport = s.Transport,
                        Width = s.Width,
                        Height = s.Height,
                        RefreshHz = s.RefreshHz,
                        DpiScalePercent = s.DpiScalePercent,
                        Codec = s.Codec,
                        VideoTransport = s.VideoTransport,
                        Orientation = s.Orientation
                    });

                    _activeControlChannel = control;
                    await ActivateDriverAndWorkerAsync(s, control, _sessionCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                control?.Dispose();
            }
        }

        private async Task HandleIncomingPairRequestAsync(DisplayControlChannel control, DisplayControlEnvelope env, string remoteIp)
        {
            var req = DisplayProtocolCodec.UnpackPayload(env, ConnectJsonContext.Default.DisplayPairRequestPayload);
            if (req == null)
            {
                await control.SendAsync(DisplayMessageTypes.PairResponse, new DisplayPairResponsePayload
                {
                    Accepted = false,
                    ErrorCode = DisplayErrorCodes.PairRejected,
                    Message = "Invalid pairing request."
                }, ConnectJsonContext.Default.DisplayPairResponsePayload).ConfigureAwait(false);
                return;
            }

            if (TrustStore.ValidateAndConsumePairingPin(req.Pin))
            {
                TrustStore.AddOrUpdateDevice(new DisplayTrustedDevice
                {
                    DeviceId = req.DeviceId,
                    DeviceName = req.DeviceName,
                    DeviceModel = req.DeviceModel,
                    CertFingerprintSha256 = control.RemoteCertificateFingerprint,
                    LastKnownIp = remoteIp,
                    ControlPort = _configService.Settings.DisplayControlPort
                });

                await control.SendAsync(DisplayMessageTypes.PairResponse, new DisplayPairResponsePayload
                {
                    Accepted = true,
                    DeviceId = _configService.Settings.DeviceId,
                    DeviceName = _configService.Settings.DeviceName,
                    DeviceModel = Environment.MachineName,
                    CertFingerprint = DisplayTrustStore.NormalizeFingerprint(_certificateService.CertificateSha256Fingerprint)
                }, ConnectJsonContext.Default.DisplayPairResponsePayload).ConfigureAwait(false);

                lock (_stateLock) _pendingPair = null;
                NotifyStateChanged();
                return;
            }

            await control.SendAsync(DisplayMessageTypes.PairResponse, new DisplayPairResponsePayload
            {
                Accepted = false,
                ErrorCode = DisplayErrorCodes.PairRejected,
                Message = "PIN did not match or expired."
            }, ConnectJsonContext.Default.DisplayPairResponsePayload).ConfigureAwait(false);
        }

        public async Task DisconnectAsync(string reason = DisplayErrorCodes.UserStopped, string? warningMessage = null)
        {
            if (_isUiSubprocess)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "display_disconnect", Text = reason });
                return;
            }

            CancellationTokenSource? cts;
            DisplayControlChannel? control;
            DisplaySessionEndpoints? endpoints;
            Process? worker;
            List<(string Serial, int LocalPort)> forwards;
            List<(string Serial, int RemotePort)> reverses;

            lock (_stateLock)
            {
                cts = _sessionCts;
                _sessionCts = null;
                control = _activeControlChannel;
                _activeControlChannel = null;
                endpoints = _activeEndpoints;
                _activeEndpoints = null;
                worker = _workerProcess;
                _workerProcess = null;
                forwards = _sessionAdbForwards.ToList();
                _sessionAdbForwards.Clear();
                reverses = _sessionAdbReverses.ToList();
                _sessionAdbReverses.Clear();
                _sessionState.State = DisplaySessionPhase.Stopping;
            }

            try { cts?.Cancel(); } catch { }

            if (control != null)
            {
                try
                {
                    using var stopCts = new CancellationTokenSource(500);
                    await control.SendAsync(DisplayMessageTypes.Stop, new DisplayStopPayload { Reason = reason },
                        ConnectJsonContext.Default.DisplayStopPayload, ct: stopCts.Token).ConfigureAwait(false);
                }
                catch { }
                control.Dispose();
            }

            SendWorkerCommand(new DisplaySessionWorkerMessage { Type = "stop", Message = reason });
            lock (_workerPipeLock)
            {
                try { _workerPipeWriter?.Dispose(); } catch { }
                _workerPipeWriter = null;
                try { _workerPipeServer?.Dispose(); } catch { }
                _workerPipeServer = null;
            }

            if (worker != null)
            {
                try
                {
                    if (!worker.HasExited && !worker.WaitForExit(1500))
                    {
                        worker.Kill(entireProcessTree: true);
                    }
                }
                catch { }
                finally
                {
                    worker.Dispose();
                }
            }

            if (DisableDriverAsync != null)
            {
                try { await DisableDriverAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            }

            foreach (var (serial, port) in forwards)
            {
                await AdbClientProtocol.KillForwardAsync(serial, port).ConfigureAwait(false);
            }

            foreach (var (serial, port) in reverses)
            {
                await AdbClientProtocol.KillReverseAsync(serial, port).ConfigureAwait(false);
            }

            if (endpoints != null)
            {
                await endpoints.DisposeAsync().ConfigureAwait(false);
            }

            cts?.Dispose();
            Interlocked.Exchange(ref _lastHeartbeatRttMs, 0);

            lock (_stateLock)
            {
                if (!string.IsNullOrWhiteSpace(warningMessage) && reason != DisplayErrorCodes.UserStopped)
                {
                    _sessionState = new DisplaySessionStateDto
                    {
                        State = DisplaySessionPhase.Error,
                        ErrorCode = reason,
                        WarningMessage = warningMessage
                    };
                }
                else
                {
                    _sessionState = new DisplaySessionStateDto { State = DisplaySessionPhase.Idle };
                }
            }

            NotifyStateChanged();
        }

        public bool SetTopology(string topology)
        {
            if (_isUiSubprocess)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "display_set_topology", Mode = topology });
                return true;
            }

            string clean = string.Equals(topology, "mirror", StringComparison.OrdinalIgnoreCase) ? "mirror" : "extend";
            bool ok = SetTopologyFunc?.Invoke(clean) ?? false;
            if (ok)
            {
                lock (_stateLock) _sessionState.Topology = clean;
                NotifyStateChanged();
            }
            return ok;
        }

        private async Task HandleUnexpectedWorkerExitAsync()
        {
            bool wasActive;
            lock (_stateLock)
            {
                wasActive = _sessionState.State is DisplaySessionPhase.Active or DisplaySessionPhase.StartingDriver;
            }
            if (wasActive)
            {
                await DisconnectAsync(DisplayErrorCodes.EncoderError, "Display session worker exited unexpectedly.").ConfigureAwait(false);
            }
        }

        private void SendWorkerCommand(DisplaySessionWorkerMessage msg)
        {
            try
            {
                lock (_workerPipeLock)
                {
                    if (_workerPipeWriter == null) return;
                    string json = JsonSerializer.Serialize(msg, ConnectJsonContext.Default.DisplaySessionWorkerMessage);
                    _workerPipeWriter.WriteLine(json);
                }
            }
            catch { }
        }

        private async Task CleanupFailedConnectAsync(DisplayControlChannel? control, DisplaySessionEndpoints? endpoints)
        {
            try { control?.Dispose(); } catch { }
            if (endpoints != null) await endpoints.DisposeAsync().ConfigureAwait(false);
            List<(string Serial, int LocalPort)> forwards;
            List<(string Serial, int RemotePort)> reverses;
            lock (_stateLock)
            {
                forwards = _sessionAdbForwards.ToList();
                _sessionAdbForwards.Clear();
                reverses = _sessionAdbReverses.ToList();
                _sessionAdbReverses.Clear();
            }
            foreach (var (serial, port) in forwards)
            {
                await AdbClientProtocol.KillForwardAsync(serial, port).ConfigureAwait(false);
            }

            foreach (var (serial, port) in reverses)
            {
                await AdbClientProtocol.KillReverseAsync(serial, port).ConfigureAwait(false);
            }
        }

        private static string SelectTransport(DisplayDeviceDto device, string? overrideTransport)
        {
            string pref = (overrideTransport ?? device.PreferredTransport ?? "auto").ToLowerInvariant();
            if (pref == "usb") return device.IsUsbReady ? "usb" : string.Empty;
            if (pref is "lan" or "wifi") return device.IsLanReady ? "lan" : string.Empty;
            if (device.IsUsbReady) return "usb";
            if (device.IsLanReady) return "lan";
            return string.Empty;
        }

        private static string SelectCodec(List<string>? supported, string preferred)
        {
            bool hasHevc = supported?.Any(c => string.Equals(c, "hevc", StringComparison.OrdinalIgnoreCase) || string.Equals(c, "h265", StringComparison.OrdinalIgnoreCase)) ?? false;
            if (string.Equals(preferred, "h264", StringComparison.OrdinalIgnoreCase)) return "h264";
            return hasHevc ? "hevc" : "h264";
        }

        private static int ComputeTargetBitrateKbps(int width, int height, int refreshHz, int deviceMaxKbps, string preset, string transport)
        {
            double mp = (width * (double)height) / 1_000_000.0;
            double fpsFactor = Math.Clamp(refreshHz / 60.0, 0.75, 2.0);
            int baseKbps = preset switch
            {
                "sharp" => (int)(mp * 8500 * fpsFactor),
                "low_latency" => (int)(mp * 4500 * fpsFactor),
                _ => (int)(mp * 6200 * fpsFactor)
            };

            int transportCap = transport == "usb" ? 60000 : 35000;
            int cap = deviceMaxKbps > 0 ? Math.Min(deviceMaxKbps, transportCap) : transportCap;
            return Math.Clamp(baseKbps, 4000, cap);
        }

        private static int AllocateEphemeralPort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static int AllocateEphemeralUdpPort()
        {
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        }

        private void SetSessionState(DisplaySessionStateDto state)
        {
            lock (_stateLock)
            {
                _sessionState = state;
            }
            NotifyStateChanged();
        }

        private void SetError(string? deviceId, string? deviceName, string errorCode, string message)
        {
            SetSessionState(new DisplaySessionStateDto
            {
                State = DisplaySessionPhase.Error,
                DeviceId = deviceId,
                DeviceName = deviceName,
                ErrorCode = errorCode,
                WarningMessage = message
            });
        }

        private void NotifyStateChanged()
        {
            StateChanged?.Invoke();
            EventBus.Publish(new DisplayStateUpdatedEvent());
        }

        private static DisplaySessionStateDto CloneSession(DisplaySessionStateDto s) => new()
        {
            State = s.State,
            DeviceId = s.DeviceId,
            DeviceName = s.DeviceName,
            Transport = s.Transport,
            Width = s.Width,
            Height = s.Height,
            RefreshHz = s.RefreshHz,
            DpiScalePercent = s.DpiScalePercent,
            Codec = s.Codec,
            VideoTransport = s.VideoTransport,
            EncoderName = s.EncoderName,
            Topology = s.Topology,
            Orientation = s.Orientation,
            Fps = s.Fps,
            BitrateKbps = s.BitrateKbps,
            RttMs = s.RttMs,
            DroppedFrames = s.DroppedFrames,
            WarningMessage = s.WarningMessage,
            ErrorCode = s.ErrorCode
        };

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _sessionCts?.Cancel(); } catch { }
            try { _activeControlChannel?.Dispose(); } catch { }
            try { UsbTransport.Dispose(); } catch { }
            try { LanTransport.Dispose(); } catch { }
            try { _sessionCts?.Dispose(); } catch { }
        }
    }
}
