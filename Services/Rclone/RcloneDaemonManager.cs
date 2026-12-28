using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Cryptography;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Rclone
{
    /// <summary>
    /// Coordinates Kerkenez Connect's LAN Share (Rclone) subsystem inside the headless daemon.
    /// Strictly dormant by default: binds zero ports and spawns zero helper processes until activated by
    /// the Rclone UI tab, a ~120s Scan/Pair lease, an active share/transfer, or RcloneAutoDiscoverWhenInstalled.
    /// </summary>
    public sealed class RcloneDaemonManager : IDisposable
    {
        private const int MaxDiscoveredPeers = 64;
        private readonly ConfigService _configService;
        private readonly CertificateService _certificateService;
        private readonly bool _isUiSubprocess;
        private readonly object _stateLock = new();
        private readonly SemaphoreSlim _incomingHandshakeGate = new(64, 64);

        public RclonePeerTrustStore TrustStore { get; }
        public RcloneEngineInstaller EngineInstaller { get; }
        public RcloneProcessHost ProcessHost { get; }
        public RcloneSessionRegistry SessionRegistry { get; }
        public RcloneShareStore ShareStore { get; }
        public RcloneServingHost ServingHost { get; }
        public RclonePresetStore PresetStore { get; }
        public RcloneTransferCoordinator TransferCoordinator { get; }

        public event Action? StateChanged;

        private readonly Dictionary<string, RclonePeerDto> _discoveredPeers = new(StringComparer.OrdinalIgnoreCase);
        private RclonePendingPairRequestDto? _pendingPairRequest;
        private TaskCompletionSource<bool>? _pendingPairDecision;
        private RcloneRuntimeSummaryDto? _uiImportedSummary;

        private CancellationTokenSource? _listenerCts;
        private TcpListener? _tcpListener;
        private UdpClient? _udpClient;
        private System.Threading.Timer? _leaseTimer;
        private bool _uiTabOpen;
        private long _scanLeaseExpiresAtUnixMs;
        private bool _isInstalling;
        private int _installProgressPercent;
        private string? _installStage;
        private string? _lastError;
        private string? _latestAvailableVersion;
        private bool _updateAvailable;
        private bool _disposed;

        public bool IsListenerActive => _listenerCts != null && !_listenerCts.IsCancellationRequested;
        public int BoundTcpPort => _tcpListener?.LocalEndpoint is IPEndPoint ep ? ep.Port : 0;
        public bool HasActiveShares => ServingHost.HasActiveServes;
        public bool HasActiveTransfers => TransferCoordinator.HasActiveTransfers;
        public bool HasActiveWorkload => HasActiveShares || HasActiveTransfers || ProcessHost.ActiveServeCount > 0 || ProcessHost.ActiveJobCount > 0;

        public RcloneDaemonManager(
            ConfigService configService,
            CertificateService certificateService,
            bool isUiSubprocess = false,
            RclonePeerTrustStore? trustStoreOverride = null,
            RcloneEngineInstaller? installerOverride = null,
            RcloneProcessHost? processHostOverride = null,
            RcloneShareStore? shareStoreOverride = null,
            RcloneServingHost? servingHostOverride = null,
            RclonePresetStore? presetStoreOverride = null,
            RcloneTransferCoordinator? transferCoordinatorOverride = null)
        {
            _configService = configService;
            _certificateService = certificateService;
            _isUiSubprocess = isUiSubprocess;

            TrustStore = trustStoreOverride ?? new RclonePeerTrustStore();
            EngineInstaller = installerOverride ?? new RcloneEngineInstaller();
            ProcessHost = processHostOverride ?? new RcloneProcessHost();
            SessionRegistry = new RcloneSessionRegistry();
            ShareStore = shareStoreOverride ?? new RcloneShareStore();
            ServingHost = servingHostOverride ?? new RcloneServingHost(
                rcClientProvider: ProcessHost.EnsureStartedAsync,
                sessionRegistry: SessionRegistry,
                onServeIncrement: ProcessHost.IncrementActiveServes,
                onServeDecrement: ProcessHost.DecrementActiveServes);
            PresetStore = presetStoreOverride ?? new RclonePresetStore();
            TransferCoordinator = transferCoordinatorOverride ?? new RcloneTransferCoordinator(
                rcClientProvider: ProcessHost.EnsureStartedAsync,
                onJobIncrement: ProcessHost.IncrementActiveJobs,
                onJobDecrement: ProcessHost.DecrementActiveJobs);

            TrustStore.PeersChanged += OnChildStateChanged;
            ProcessHost.StateChanged += OnChildStateChanged;
            ShareStore.SharesChanged += OnChildStateChanged;
            ServingHost.StateChanged += OnChildStateChanged;
            PresetStore.PresetsChanged += OnChildStateChanged;
            TransferCoordinator.StateChanged += OnChildStateChanged;
        }

        public Task StartIfAutoDiscoverEnabledAsync()
        {
            if (_isUiSubprocess || _disposed) return Task.CompletedTask;
            if (_configService.Settings.RcloneAutoDiscoverWhenInstalled && EngineInstaller.IsInstalled())
            {
                EnsureListenersStarted();
            }
            return Task.CompletedTask;
        }

        public void SetUiTabOpen(bool open)
        {
            if (_isUiSubprocess || _disposed) return;
            lock (_stateLock)
            {
                _uiTabOpen = open;
            }
            EvaluateListenerLifecycle();
            OnChildStateChanged();
        }

        public void ActivateDiscoveryLease(TimeSpan? duration = null)
        {
            if (_isUiSubprocess || _disposed) return;
            TimeSpan ttl = duration ?? TimeSpan.FromSeconds(RcloneProtocolConstants.DefaultScanLeaseSeconds);
            long expires = DateTimeOffset.UtcNow.Add(ttl).ToUnixTimeMilliseconds();
            lock (_stateLock)
            {
                if (expires > _scanLeaseExpiresAtUnixMs)
                {
                    _scanLeaseExpiresAtUnixMs = expires;
                }
                _leaseTimer?.Dispose();
                _leaseTimer = new System.Threading.Timer(_ => OnLeaseExpired(), null, ttl, Timeout.InfiniteTimeSpan);
            }
            EvaluateListenerLifecycle();
            BroadcastBeaconOnceSafe();
            OnChildStateChanged();
        }

        public bool ShouldListenersRun()
        {
            lock (_stateLock)
            {
                if (_uiTabOpen) return true;
                if (_scanLeaseExpiresAtUnixMs > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) return true;
            }
            if (HasActiveWorkload) return true;
            if (_configService.Settings.RcloneAutoDiscoverWhenInstalled && EngineInstaller.IsInstalled()) return true;
            return false;
        }

        public RcloneRuntimeSummaryDto? GetRuntimeSummary()
        {
            if (_isUiSubprocess)
            {
                return _uiImportedSummary;
            }

            bool installed = EngineInstaller.IsInstalled();
            bool running = ProcessHost.IsRunning;
            bool listenerActive = IsListenerActive;
            bool installing;
            int installPct;
            string? installStage;
            string? lastError;
            string? latestVersion;
            bool updateAvailable;
            long leaseExpires;
            RclonePendingPairRequestDto? pendingPair;

            lock (_stateLock)
            {
                installing = _isInstalling;
                installPct = _installProgressPercent;
                installStage = _installStage;
                lastError = _lastError;
                latestVersion = _latestAvailableVersion;
                updateAvailable = _updateAvailable;
                leaseExpires = _scanLeaseExpiresAtUnixMs;
                pendingPair = _pendingPairRequest;
            }

            var trustedPeers = TrustStore.GetPeers();
            var configuredShares = ShareStore.GetShares();
            bool hasPendingPin = TrustStore.TryGetActivePairingPin(out string pin, out long pinExpires);

            // Keep runtime_state.json completely lean when Rclone is uninstalled and dormant
            if (!installed && !installing && !running && !listenerActive &&
                trustedPeers.Count == 0 && configuredShares.Count == 0 &&
                pendingPair == null && !hasPendingPin &&
                !HasActiveWorkload && string.IsNullOrEmpty(lastError))
            {
                return null;
            }

            var meta = EngineInstaller.GetInstalledMetadata();
            var mergedPeers = BuildMergedPeersList(trustedPeers);
            var activeSessions = SessionRegistry.GetActiveSessions();
            var activeKcIds = new HashSet<string>(ServingHost.GetActiveKcShareIds(), StringComparer.Ordinal);
            foreach (var share in configuredShares)
            {
                share.IsActive = activeKcIds.Contains(share.ShareId);
                share.ActivePeerCount = activeSessions.Count(s => string.Equals(s.ShareId, share.ShareId, StringComparison.Ordinal));
            }

            return new RcloneRuntimeSummaryDto
            {
                Engine = new RcloneEngineStatusDto
                {
                    IsInstalled = installed,
                    IsRunning = running,
                    IsInstalling = installing,
                    InstallProgressPercent = installPct,
                    InstallStage = installStage,
                    InstalledVersion = meta?.Version,
                    UpstreamVersion = meta?.UpstreamVersion,
                    LatestAvailableVersion = latestVersion,
                    UpdateAvailable = updateAvailable,
                    LastError = lastError
                },
                ListenerActive = listenerActive,
                ScanLeaseExpiresAtUnixMs = leaseExpires > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() ? leaseExpires : 0,
                ActivePairingPin = hasPendingPin ? pin : null,
                ActivePairingPinExpiresAtUnixMs = hasPendingPin ? pinExpires : 0,
                Peers = mergedPeers,
                PendingPairRequest = pendingPair,
                Shares = configuredShares,
                ActivePeerSessions = activeSessions.Select(s => s.ToDto()).ToList(),
                WebServes = ServingHost.GetWebServeStatuses(),
                Transfers = TransferCoordinator.GetTransfers(),
                Presets = PresetStore.GetPresets(),
                ActiveBandwidthLimitMBs = _configService.Settings.RcloneDefaultBandwidthLimitMBs
            };
        }

        public void ImportSnapshot(RcloneRuntimeSummaryDto? summary)
        {
            if (!_isUiSubprocess) return;
            _uiImportedSummary = summary;
            StateChanged?.Invoke();
        }

        public async Task InstallEngineAsync(CancellationToken ct = default)
        {
            if (_isUiSubprocess || _disposed) return;
            lock (_stateLock)
            {
                if (_isInstalling) return;
                _isInstalling = true;
                _installProgressPercent = 0;
                _installStage = "Starting...";
                _lastError = null;
            }
            OnChildStateChanged();

            try
            {
                var meta = await EngineInstaller.InstallPinnedAsync((pct, stage) =>
                {
                    lock (_stateLock)
                    {
                        _installProgressPercent = pct;
                        _installStage = stage;
                    }
                    OnChildStateChanged();
                }, ct).ConfigureAwait(false);

                lock (_stateLock)
                {
                    _latestAvailableVersion = meta.Version;
                    _updateAvailable = false;
                }
            }
            catch (Exception ex)
            {
                lock (_stateLock)
                {
                    _lastError = ex.Message;
                }
            }
            finally
            {
                lock (_stateLock)
                {
                    _isInstalling = false;
                }
                EvaluateListenerLifecycle();
                OnChildStateChanged();
            }
        }

        public async Task UninstallEngineAsync(CancellationToken ct = default)
        {
            if (_isUiSubprocess || _disposed) return;
            try
            {
                await EngineInstaller.UninstallAsync(() => ProcessHost.StopSynchronously(), ct).ConfigureAwait(false);
                lock (_stateLock)
                {
                    _lastError = null;
                    _updateAvailable = false;
                }
            }
            catch (Exception ex)
            {
                lock (_stateLock)
                {
                    _lastError = ex.Message;
                }
            }
            finally
            {
                EvaluateListenerLifecycle();
                OnChildStateChanged();
            }
        }

        public async Task CheckEngineUpdatesAsync(CancellationToken ct = default)
        {
            if (_isUiSubprocess || _disposed) return;
            try
            {
                var manifest = await EngineInstaller.CheckForUpdatesAsync(ct).ConfigureAwait(false);
                var installed = EngineInstaller.GetInstalledMetadata();
                lock (_stateLock)
                {
                    _latestAvailableVersion = manifest.Version;
                    _updateAvailable = installed == null || !string.Equals(installed.Version, manifest.Version, StringComparison.OrdinalIgnoreCase);
                    _lastError = null;
                }
            }
            catch (Exception ex)
            {
                lock (_stateLock)
                {
                    _lastError = ex.Message;
                }
            }
            OnChildStateChanged();
        }

        public void AddManualPeer(string deviceId, string deviceName, string ip, int port)
        {
            if (string.IsNullOrWhiteSpace(ip)) return;
            string cleanId = string.IsNullOrWhiteSpace(deviceId) ? $"manual:{ip}:{port}" : deviceId;
            lock (_stateLock)
            {
                _discoveredPeers[cleanId] = new RclonePeerDto
                {
                    DeviceId = cleanId,
                    DeviceName = string.IsNullOrWhiteSpace(deviceName) ? ip : deviceName,
                    IpAddress = ip.Trim(),
                    ControlPort = port > 0 ? port : RcloneProtocolConstants.DefaultControlPort,
                    IsOnline = false,
                    IsManual = true,
                    IsPaired = TrustStore.TryGetById(cleanId, out _),
                    LastSeenUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
            }
            ActivateDiscoveryLease();
        }

        public (string Pin, long ExpiresAtUnixMs) CreatePairingPin(TimeSpan? ttl = null)
        {
            var result = TrustStore.CreatePairingPin(ttl);
            ActivateDiscoveryLease(ttl ?? TimeSpan.FromSeconds(RcloneProtocolConstants.DefaultScanLeaseSeconds));
            return result;
        }

        public void RespondToPendingPairRequest(bool accepted)
        {
            TaskCompletionSource<bool>? tcs;
            lock (_stateLock)
            {
                tcs = _pendingPairDecision;
                _pendingPairDecision = null;
                _pendingPairRequest = null;
            }
            tcs?.TrySetResult(accepted);
            OnChildStateChanged();
        }

        public bool ForgetPeer(string deviceId)
        {
            SessionRegistry.CancelPeerSessions(deviceId);
            bool removed = TrustStore.RemovePeer(deviceId);
            OnChildStateChanged();
            return removed;
        }

        public bool KickPeerSession(string sessionId)
        {
            bool cancelled = SessionRegistry.CancelSession(sessionId);
            if (cancelled) OnChildStateChanged();
            return cancelled;
        }

        public bool AddOrUpdateShare(RcloneShareConfigDto share, out string? errorMessage, bool requirePathExists = true)
            => ShareStore.AddOrUpdateShare(share, out errorMessage, requirePathExists);

        public async Task<bool> RemoveShareAsync(string shareId, CancellationToken ct = default)
        {
            await ServingHost.StopWebServeAsync(shareId, ct).ConfigureAwait(false);
            await ServingHost.StopKcShareAsync(shareId, ct).ConfigureAwait(false);
            bool removed = ShareStore.RemoveShare(shareId);
            EvaluateListenerLifecycle();
            OnChildStateChanged();
            return removed;
        }

        public async Task<(bool Ok, string? ErrorCode, string? ErrorMessage)> StartKcShareAsync(string shareId, CancellationToken ct = default)
        {
            if (!ShareStore.TryGetShare(shareId, out var share) || share == null)
            {
                return (false, RcloneErrorCodes.ShareNotFound, "Share not found.");
            }

            var result = await ServingHost.StartKcShareAsync(share, ct).ConfigureAwait(false);
            if (result.Ok)
            {
                EnsureListenersStarted();
            }
            OnChildStateChanged();
            return (result.Ok, result.ErrorCode, result.ErrorMessage);
        }

        public async Task<bool> StopKcShareAsync(string shareId, CancellationToken ct = default)
        {
            bool stopped = await ServingHost.StopKcShareAsync(shareId, ct).ConfigureAwait(false);
            EvaluateListenerLifecycle();
            OnChildStateChanged();
            return stopped;
        }

        public async Task<(bool Ok, RcloneWebServeStatusDto? Status, string? ErrorCode, string? ErrorMessage)> StartWebServeAsync(
            string shareId,
            IPAddress? listenAddress = null,
            int preferredPort = RcloneProtocolConstants.DefaultWebServePort,
            TimeSpan? expiry = null,
            string? optionalPin = null,
            bool disableZip = false,
            bool allowOnPublicNetwork = false,
            CancellationToken ct = default)
        {
            if (!ShareStore.TryGetShare(shareId, out var share) || share == null)
            {
                return (false, null, RcloneErrorCodes.ShareNotFound, "Share not found.");
            }

            var addr = listenAddress ?? IPAddress.Any;
            var result = await ServingHost.StartWebServeAsync(share, addr, preferredPort, expiry, optionalPin, disableZip, allowOnPublicNetwork, ct)
                .ConfigureAwait(false);
            if (result.Ok)
            {
                EnsureListenersStarted();
            }
            OnChildStateChanged();
            return result;
        }

        public async Task<bool> StopWebServeAsync(string shareId, CancellationToken ct = default)
        {
            bool stopped = await ServingHost.StopWebServeAsync(shareId, ct).ConfigureAwait(false);
            EvaluateListenerLifecycle();
            OnChildStateChanged();
            return stopped;
        }

        public async Task StopAllServesAsync(CancellationToken ct = default)
        {
            await ServingHost.StopAllAsync(ct).ConfigureAwait(false);
            EvaluateListenerLifecycle();
            OnChildStateChanged();
        }

        public long ClearBackups(string? backupsDirOverride = null)
        {
            string dir = backupsDirOverride ?? RclonePaths.BackupsDirectory;
            if (!Directory.Exists(dir)) return 0;

            long freed = 0;
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var fi = new FileInfo(file);
                    long len = fi.Length;
                    fi.Delete();
                    freed += len;
                }
                catch { }
            }

            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                try { Directory.Delete(sub, recursive: true); } catch { }
            }
            return freed;
        }

        public Task<(bool Ok, RclonePairResponsePayload? Response, string? ErrorMessage)> PairWithPeerAsync(
            string peerIp, int peerPort, string pin, CancellationToken ct = default)
        {
            return RcloneClientSession.PairWithPeerAsync(
                peerIp,
                peerPort,
                _certificateService.Certificate,
                TrustStore,
                _configService.Settings.DeviceId,
                _configService.Settings.DeviceName,
                pin,
                ct);
        }

        public async Task<(bool Ok, string? JobId, string? ErrorCode, string? ErrorMessage)> StartCopyJobAsync(
            string peerDeviceId, string shareId, string? remoteSubPath, string localPath,
            string direction, List<string>? excludeRules, bool verifyChecksum, CancellationToken ct = default)
        {
            if (!TrustStore.TryGetById(peerDeviceId, out var peer) || peer == null)
            {
                return (false, null, RcloneErrorCodes.Unpaired, "Peer is not paired.");
            }
            return await TransferCoordinator.StartCopyJobAsync(
                peer, shareId, remoteSubPath, localPath, direction, excludeRules, verifyChecksum,
                _certificateService.Certificate, TrustStore, ct).ConfigureAwait(false);
        }

        public async Task<(bool Ok, string? JobId, string? ErrorCode, string? ErrorMessage)> StartSyncJobAsync(
            string peerDeviceId, string shareId, string? remoteSubPath, string localPath,
            string direction, List<string>? excludeRules, bool verifyChecksum, bool useBackupDir,
            bool confirmedPreview, CancellationToken ct = default)
        {
            if (!TrustStore.TryGetById(peerDeviceId, out var peer) || peer == null)
            {
                return (false, null, RcloneErrorCodes.Unpaired, "Peer is not paired.");
            }
            return await TransferCoordinator.StartSyncJobAsync(
                peer, shareId, remoteSubPath, localPath, direction, excludeRules, verifyChecksum,
                useBackupDir, confirmedPreview, _certificateService.Certificate, TrustStore, ct).ConfigureAwait(false);
        }

        public Task<bool> CancelTransferJobAsync(string jobId, CancellationToken ct = default)
            => TransferCoordinator.CancelJobAsync(jobId, ct);

        public async Task<bool> SetBandwidthLimitAsync(int mbPerSec, CancellationToken ct = default, bool persistSetting = true)
        {
            int clean = Math.Max(0, mbPerSec);
            _configService.Settings.RcloneDefaultBandwidthLimitMBs = clean;
            if (persistSetting)
            {
                _configService.SaveConfig();
            }
            bool ok = true;
            if (ProcessHost.IsRunning || TransferCoordinator.HasActiveTransfers)
            {
                ok = await TransferCoordinator.SetBandwidthLimitAsync(clean, ct).ConfigureAwait(false);
            }
            OnChildStateChanged();
            return ok;
        }

        public RclonePresetDto SavePreset(RclonePresetDto preset)
        {
            var saved = PresetStore.AddOrUpdatePreset(preset);
            OnChildStateChanged();
            return saved;
        }

        public bool RemovePreset(string presetId)
        {
            bool removed = PresetStore.RemovePreset(presetId);
            if (removed) OnChildStateChanged();
            return removed;
        }

        /// <summary>
        /// Handles bidirectional RPC queries that should never bloat runtime_state.json
        /// (rclone_list_peer_shares, rclone_browse, rclone_sync_preview, rclone_verify).
        /// </summary>
        public async Task<RcloneRpcResponse> HandleRpcRequestAsync(RcloneRpcRequest request, CancellationToken ct = default)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Method))
            {
                return new RcloneRpcResponse
                {
                    RequestId = request?.RequestId ?? string.Empty,
                    Ok = false,
                    ErrorCode = RcloneErrorCodes.InvalidFrame,
                    ErrorMessage = "Missing RPC method."
                };
            }

            if (string.Equals(request.Method, "rclone_ping", StringComparison.OrdinalIgnoreCase))
            {
                return new RcloneRpcResponse { RequestId = request.RequestId, Ok = true };
            }

            if (string.IsNullOrWhiteSpace(request.PeerDeviceId) || !TrustStore.TryGetById(request.PeerDeviceId, out var peer) || peer == null)
            {
                return new RcloneRpcResponse
                {
                    RequestId = request.RequestId,
                    Ok = false,
                    ErrorCode = RcloneErrorCodes.Unpaired,
                    ErrorMessage = "Peer is not paired."
                };
            }

            switch (request.Method.ToLowerInvariant())
            {
                case "rclone_list_peer_shares":
                {
                    var res = await RcloneClientSession.ListPeerSharesAsync(
                        peer.LastKnownIp, peer.ControlPort, _certificateService.Certificate, TrustStore, _configService.Settings.DeviceId, ct)
                        .ConfigureAwait(false);
                    return new RcloneRpcResponse
                    {
                        RequestId = request.RequestId,
                        Ok = res.Ok,
                        PeerShares = res.Shares,
                        ErrorCode = res.ErrorCode,
                        ErrorMessage = res.ErrorMessage
                    };
                }

                case "rclone_browse":
                {
                    var res = await TransferCoordinator.BrowseRemoteShareAsync(
                        peer, request.ShareId ?? string.Empty, request.RemotePath, _certificateService.Certificate, TrustStore, ct)
                        .ConfigureAwait(false);
                    return new RcloneRpcResponse
                    {
                        RequestId = request.RequestId,
                        Ok = res.Ok,
                        Entries = res.Entries,
                        ErrorCode = res.ErrorCode,
                        ErrorMessage = res.ErrorMessage
                    };
                }

                case "rclone_sync_preview":
                {
                    var res = await TransferCoordinator.PreviewSyncAsync(
                        peer, request.ShareId ?? string.Empty, request.RemotePath, request.LocalPath ?? string.Empty,
                        request.Direction ?? "Pull", request.ExcludeRules, request.VerifyChecksum,
                        _certificateService.Certificate, TrustStore, ct).ConfigureAwait(false);
                    return new RcloneRpcResponse
                    {
                        RequestId = request.RequestId,
                        Ok = res.Ok,
                        SyncPreview = res.Preview,
                        ErrorCode = res.ErrorCode,
                        ErrorMessage = res.ErrorMessage
                    };
                }

                case "rclone_verify":
                {
                    var res = await TransferCoordinator.VerifyFolderAsync(
                        peer, request.ShareId ?? string.Empty, request.RemotePath, request.LocalPath ?? string.Empty,
                        request.ExcludeRules, _certificateService.Certificate, TrustStore, ct).ConfigureAwait(false);
                    return new RcloneRpcResponse
                    {
                        RequestId = request.RequestId,
                        Ok = res.Ok,
                        VerifyResult = res.Result,
                        ErrorCode = res.ErrorCode,
                        ErrorMessage = res.ErrorMessage
                    };
                }

                default:
                    return new RcloneRpcResponse
                    {
                        RequestId = request.RequestId,
                        Ok = false,
                        ErrorCode = RcloneErrorCodes.InvalidFrame,
                        ErrorMessage = $"Unknown RPC method: {request.Method}"
                    };
            }
        }

        private void EvaluateListenerLifecycle()
        {
            if (ShouldListenersRun())
            {
                EnsureListenersStarted();
            }
            else
            {
                StopListeners();
            }
        }

        private void EnsureListenersStarted()
        {
            lock (_stateLock)
            {
                if (_disposed || (_listenerCts != null && !_listenerCts.IsCancellationRequested)) return;
                _listenerCts = new CancellationTokenSource();
                var ct = _listenerCts.Token;
                int port = _configService.Settings.RcloneControlPort > 0
                    ? _configService.Settings.RcloneControlPort
                    : RcloneProtocolConstants.DefaultControlPort;

                try
                {
                    _tcpListener = new TcpListener(IPAddress.Any, port);
                    _tcpListener.Start();
                    _ = Task.Run(() => TcpAcceptLoopAsync(_tcpListener, ct));
                }
                catch { }

                try
                {
                    _udpClient = new UdpClient();
                    _udpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    _udpClient.Client.Bind(new IPEndPoint(IPAddress.Any, port));
                    _udpClient.EnableBroadcast = true;
                    _ = Task.Run(() => UdpReceiveLoopAsync(_udpClient, ct));
                }
                catch { }
            }
        }

        private void StopListeners()
        {
            CancellationTokenSource? cts;
            TcpListener? tcp;
            UdpClient? udp;
            lock (_stateLock)
            {
                cts = _listenerCts;
                tcp = _tcpListener;
                udp = _udpClient;
                _listenerCts = null;
                _tcpListener = null;
                _udpClient = null;
            }

            try { cts?.Cancel(); } catch { }
            try { tcp?.Stop(); } catch { }
            try { udp?.Dispose(); } catch { }
            cts?.Dispose();
        }

        private void OnLeaseExpired()
        {
            EvaluateListenerLifecycle();
            OnChildStateChanged();
        }

        private void BroadcastBeaconOnceSafe()
        {
            UdpClient? udp;
            lock (_stateLock) udp = _udpClient;
            if (udp == null) return;

            try
            {
                string shortFp = string.Empty;
                try
                {
                    shortFp = RclonePeerTrustStore.ShortFingerprint(_certificateService.CertificateSha256Fingerprint);
                }
                catch { }

                var beacon = new RcloneLanBeacon
                {
                    Protocol = RcloneProtocolConstants.ProtocolVersion,
                    DeviceId = _configService.Settings.DeviceId,
                    DeviceName = _configService.Settings.DeviceName,
                    Os = "windows",
                    TcpPort = _configService.Settings.RcloneControlPort > 0
                        ? _configService.Settings.RcloneControlPort
                        : RcloneProtocolConstants.DefaultControlPort,
                    CertFingerprintShort = shortFp,
                    HasActiveShares = HasActiveShares
                };

                byte[] payload = JsonSerializer.SerializeToUtf8Bytes(beacon, ConnectJsonContext.Default.RcloneLanBeacon);
                int port = beacon.TcpPort;
                udp.Send(payload, payload.Length, new IPEndPoint(IPAddress.Broadcast, port));
            }
            catch { }
        }

        private async Task UdpReceiveLoopAsync(UdpClient udp, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                    var beacon = JsonSerializer.Deserialize(result.Buffer, ConnectJsonContext.Default.RcloneLanBeacon);
                    if (beacon == null || !string.Equals(beacon.Protocol, RcloneProtocolConstants.ProtocolVersion, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(beacon.DeviceId) ||
                        beacon.DeviceId.Length > 128 ||
                        (beacon.DeviceName?.Length ?? 0) > 128 ||
                        beacon.TcpPort is < 0 or > 65535 ||
                        string.Equals(beacon.DeviceId, _configService.Settings.DeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string ip = result.RemoteEndPoint.Address.IsIPv4MappedToIPv6
                        ? result.RemoteEndPoint.Address.MapToIPv4().ToString()
                        : result.RemoteEndPoint.Address.ToString();

                    lock (_stateLock)
                    {
                        if (!_discoveredPeers.ContainsKey(beacon.DeviceId) && _discoveredPeers.Count >= MaxDiscoveredPeers)
                        {
                            string? oldestKey = null;
                            long oldestSeen = long.MaxValue;
                            foreach (var kv in _discoveredPeers)
                            {
                                if (kv.Value.LastSeenUnixMs < oldestSeen)
                                {
                                    oldestSeen = kv.Value.LastSeenUnixMs;
                                    oldestKey = kv.Key;
                                }
                            }
                            if (oldestKey != null) _discoveredPeers.Remove(oldestKey);
                        }

                        _discoveredPeers[beacon.DeviceId] = new RclonePeerDto
                        {
                            DeviceId = beacon.DeviceId,
                            DeviceName = string.IsNullOrWhiteSpace(beacon.DeviceName) ? ip : beacon.DeviceName,
                            IpAddress = ip,
                            ControlPort = beacon.TcpPort > 0 ? beacon.TcpPort : RcloneProtocolConstants.DefaultControlPort,
                            CertFingerprintShort = beacon.CertFingerprintShort,
                            IsPaired = TrustStore.TryGetById(beacon.DeviceId, out _),
                            IsOnline = true,
                            HasActiveShares = beacon.HasActiveShares,
                            LastSeenUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        };
                    }
                    OnChildStateChanged();
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch { }
            }
        }

        private async Task TcpAcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var tcp = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    _ = Task.Run(() => HandleIncomingConnectionAsync(tcp, ct));
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch { }
            }
        }

        private async Task HandleIncomingConnectionAsync(TcpClient tcp, CancellationToken ct)
        {
            bool gateHeld = false;
            try
            {
                if (!_incomingHandshakeGate.Wait(0))
                {
                    try { tcp.Dispose(); } catch { }
                    return;
                }
                gateHeld = true;

                bool allowPairing = TrustStore.HasActivePairingPin();
                using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handshakeCts.CancelAfter(TimeSpan.FromSeconds(15));

                using var channel = await RcloneControlChannel.AuthenticateAsServerAsync(
                    tcp,
                    _certificateService.Certificate,
                    TrustStore,
                    allowPairing,
                    handshakeCts.Token).ConfigureAwait(false);

                var envelope = await channel.ReceiveAsync(handshakeCts.Token).ConfigureAwait(false);
                gateHeld = false;
                try { _incomingHandshakeGate.Release(); } catch (ObjectDisposedException) { }
                if (envelope == null) return;

                switch (envelope.Type)
                {
                    case RcloneMessageTypes.Hello:
                        await channel.SendAsync(
                            RcloneMessageTypes.Hello,
                            new RcloneHelloPayload
                            {
                                DeviceId = _configService.Settings.DeviceId,
                                DeviceName = _configService.Settings.DeviceName,
                                Os = "windows",
                                ProtocolVersion = RcloneProtocolConstants.ProtocolVersion,
                                HasActiveShares = HasActiveShares,
                                SupportsEngine = EngineInstaller.IsInstalled()
                            },
                            ConnectJsonContext.Default.RcloneHelloPayload,
                            ct: ct).ConfigureAwait(false);
                        break;

                    case RcloneMessageTypes.PairRequest:
                        await HandleIncomingPairRequestAsync(channel, envelope, ct).ConfigureAwait(false);
                        break;

                    case RcloneMessageTypes.ListSharesRequest:
                        if (!channel.IsTrusted || channel.MatchedTrustedPeer == null)
                        {
                            await SendErrorAsync(channel, RcloneErrorCodes.Unpaired, "Peer is not trusted.", ct).ConfigureAwait(false);
                            return;
                        }
                        var peerId = channel.MatchedTrustedPeer.DeviceId;
                        var activeIds = new HashSet<string>(ServingHost.GetActiveKcShareIds(), StringComparer.Ordinal);
                        var allowedShares = ShareStore.GetShares()
                            .Where(s => activeIds.Contains(s.ShareId) && RcloneShareStore.IsPeerAllowed(s, peerId))
                            .Select(s => new RcloneShareSummaryDto
                            {
                                ShareId = s.ShareId,
                                Name = s.Name,
                                AccessMode = s.AccessMode,
                                IsActive = true
                            })
                            .ToList();
                        await channel.SendAsync(
                            RcloneMessageTypes.ListSharesResponse,
                            new RcloneListSharesResponsePayload { Shares = allowedShares },
                            ConnectJsonContext.Default.RcloneListSharesResponsePayload,
                            ct: ct).ConfigureAwait(false);
                        break;

                    case RcloneMessageTypes.OpenTunnelRequest:
                        await HandleOpenTunnelRequestAsync(channel, envelope, ct).ConfigureAwait(false);
                        break;

                    case RcloneMessageTypes.ProgressHeartbeat:
                        if (!channel.IsTrusted || channel.MatchedTrustedPeer == null)
                        {
                            await SendErrorAsync(channel, RcloneErrorCodes.Unpaired, "Peer is not trusted.", ct).ConfigureAwait(false);
                            return;
                        }
                        var hb = RcloneProtocolCodec.UnpackPayload(envelope, ConnectJsonContext.Default.RcloneProgressHeartbeatPayload);
                        if (hb != null &&
                            SessionRegistry.TryGetOwnedSession(hb.SessionId, channel.MatchedTrustedPeer.DeviceId, hb.ShareId, out var hbBinding) &&
                            hbBinding != null)
                        {
                            hbBinding.UpdateHeartbeat(hb.CurrentFile, hb.Percent, hb.BytesPerSec > 0 ? hb.BytesPerSec : null);
                            OnChildStateChanged();
                        }
                        await channel.ShutdownAsync(ct).ConfigureAwait(false);
                        break;

                    default:
                        await SendErrorAsync(channel, RcloneErrorCodes.InvalidFrame, $"Unsupported frame type: {envelope.Type}", ct).ConfigureAwait(false);
                        break;
                }
            }
            catch
            {
                try { tcp.Dispose(); } catch { }
            }
            finally
            {
                if (gateHeld)
                {
                    try { _incomingHandshakeGate.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }

        private async Task HandleOpenTunnelRequestAsync(RcloneControlChannel channel, RcloneControlEnvelope envelope, CancellationToken ct)
        {
            if (!channel.IsTrusted || channel.MatchedTrustedPeer == null ||
                !TrustStore.IsFingerprintTrusted(channel.RemoteCertificateFingerprint, out var trustedPeer) || trustedPeer == null)
            {
                await SendErrorAsync(channel, RcloneErrorCodes.Unpaired, "Peer is not trusted.", ct).ConfigureAwait(false);
                return;
            }

            var req = RcloneProtocolCodec.UnpackPayload(envelope, ConnectJsonContext.Default.RcloneOpenTunnelRequestPayload);
            if (req == null || string.IsNullOrWhiteSpace(req.ShareId) || string.IsNullOrWhiteSpace(req.SessionId))
            {
                await SendErrorAsync(channel, RcloneErrorCodes.InvalidFrame, "Invalid tunnel request.", ct).ConfigureAwait(false);
                return;
            }

            if (!ServingHost.TryGetActiveKcShare(req.ShareId, out var activeShare) || activeShare == null ||
                !ShareStore.TryGetShare(req.ShareId, out var shareConfig) || shareConfig == null)
            {
                await SendErrorAsync(channel, RcloneErrorCodes.ShareNotFound, "Requested share is not active.", ct).ConfigureAwait(false);
                return;
            }

            if (!RcloneShareStore.IsPeerAllowed(shareConfig, trustedPeer.DeviceId))
            {
                await SendErrorAsync(channel, RcloneErrorCodes.AccessDenied, "Peer is not permitted to access this share.", ct).ConfigureAwait(false);
                return;
            }

            if (!SessionRegistry.TryBindOrValidate(req.SessionId, trustedPeer.DeviceId, req.ShareId, out var binding, out string? bindErr) || binding == null)
            {
                await SendErrorAsync(channel, bindErr ?? RcloneErrorCodes.SessionOwnerMismatch, "Session ownership mismatch.", ct).ConfigureAwait(false);
                return;
            }

            binding.PeerName = trustedPeer.DeviceName;
            binding.ShareName = shareConfig.Name;

            // Connect loopback target BEFORE committing raw bridge upgrade
            using var loopbackTcp = new TcpClient { NoDelay = true };
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, binding.Cts.Token);
            try
            {
                await loopbackTcp.ConnectAsync(IPAddress.Loopback, activeShare.LoopbackPort, linkedCts.Token).ConfigureAwait(false);
            }
            catch
            {
                if (binding.ActiveSocketCount == 0) SessionRegistry.RemoveSession(req.SessionId);
                await SendErrorAsync(channel, RcloneErrorCodes.EngineUnavailable, "Local loopback share backend unreachable.", ct).ConfigureAwait(false);
                return;
            }

            try
            {
                await channel.SendAsync(
                    RcloneMessageTypes.OpenTunnelResponse,
                    new RcloneOpenTunnelResponsePayload
                    {
                        Accepted = true,
                        Username = activeShare.Username,
                        Password = activeShare.Password,
                        AccessMode = activeShare.AccessMode
                    },
                    ConnectJsonContext.Default.RcloneOpenTunnelResponsePayload,
                    sessionId: req.SessionId,
                    ct: linkedCts.Token).ConfigureAwait(false);
            }
            catch
            {
                if (binding.ActiveSocketCount == 0) SessionRegistry.RemoveSession(req.SessionId);
                throw;
            }

            // Switch immediately to raw bidirectional byte-copy bridge
            var (remoteStream, remoteTcp) = channel.DetachRawStream();
            binding.IncrementSocket();
            OnChildStateChanged();

            try
            {
                using (remoteTcp)
                using (remoteStream)
                using (var loopbackStream = loopbackTcp.GetStream())
                {
                    await RcloneTunnelBridge.BridgeStreamsAsync(
                        remoteStream,
                        loopbackStream,
                        onBytesToRemote: binding.RecordBytesSent,
                        onBytesFromRemote: binding.RecordBytesReceived,
                        linkedCts.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                if (binding.DecrementSocket() == 0)
                {
                    SessionRegistry.RemoveSession(req.SessionId);
                }
                OnChildStateChanged();
            }
        }

        private async Task HandleIncomingPairRequestAsync(RcloneControlChannel channel, RcloneControlEnvelope envelope, CancellationToken ct)
        {
            var req = RcloneProtocolCodec.UnpackPayload(envelope, ConnectJsonContext.Default.RclonePairRequestPayload);
            if (req == null || string.IsNullOrWhiteSpace(req.DeviceId))
            {
                await SendErrorAsync(channel, RcloneErrorCodes.InvalidFrame, "Invalid pair request.", ct).ConfigureAwait(false);
                return;
            }

            bool pinMatched = TrustStore.ValidateAndConsumePairingPin(req.Pin);
            if (!pinMatched)
            {
                await channel.SendAsync(
                    RcloneMessageTypes.PairResponse,
                    new RclonePairResponsePayload
                    {
                        Accepted = false,
                        PinMatched = false,
                        DeviceId = _configService.Settings.DeviceId,
                        DeviceName = _configService.Settings.DeviceName,
                        CertFingerprint = RclonePeerTrustStore.NormalizeFingerprint(_certificateService.CertificateSha256Fingerprint),
                        Reason = RcloneErrorCodes.InvalidPin
                    },
                    ConnectJsonContext.Default.RclonePairResponsePayload,
                    ct: ct).ConfigureAwait(false);
                return;
            }

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_stateLock)
            {
                _pendingPairDecision = tcs;
                _pendingPairRequest = new RclonePendingPairRequestDto
                {
                    RequestId = Guid.NewGuid().ToString("N"),
                    DeviceId = req.DeviceId,
                    DeviceName = req.DeviceName,
                    CertFingerprintSha256 = channel.RemoteCertificateFingerprint,
                    VerificationCode = req.Pin,
                    PinMatched = true,
                    ExpiresAtUnixMs = DateTimeOffset.UtcNow.AddSeconds(60).ToUnixTimeMilliseconds()
                };
            }
            OnChildStateChanged();

            bool accepted;
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
                using var reg = timeoutCts.Token.Register(() => tcs.TrySetResult(false));
                accepted = await tcs.Task.ConfigureAwait(false);
            }

            if (accepted)
            {
                TrustStore.AddOrUpdatePeer(new RcloneTrustedPeer
                {
                    DeviceId = req.DeviceId,
                    DeviceName = req.DeviceName,
                    CertFingerprintSha256 = channel.RemoteCertificateFingerprint,
                    ControlPort = RcloneProtocolConstants.DefaultControlPort
                });
            }

            await channel.SendAsync(
                RcloneMessageTypes.PairResponse,
                new RclonePairResponsePayload
                {
                    Accepted = accepted,
                    PinMatched = true,
                    DeviceId = _configService.Settings.DeviceId,
                    DeviceName = _configService.Settings.DeviceName,
                    CertFingerprint = RclonePeerTrustStore.NormalizeFingerprint(_certificateService.CertificateSha256Fingerprint),
                    Reason = accepted ? null : RcloneErrorCodes.PairRejected
                },
                ConnectJsonContext.Default.RclonePairResponsePayload,
                ct: ct).ConfigureAwait(false);
        }

        private static Task SendErrorAsync(RcloneControlChannel channel, string code, string message, CancellationToken ct)
        {
            return channel.SendAsync(
                RcloneMessageTypes.Error,
                new RcloneErrorPayload { Code = code, Message = message },
                ConnectJsonContext.Default.RcloneErrorPayload,
                ct: ct);
        }

        private List<RclonePeerDto> BuildMergedPeersList(List<RcloneTrustedPeer> trustedPeers)
        {
            var map = new Dictionary<string, RclonePeerDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var tp in trustedPeers)
            {
                map[tp.DeviceId] = new RclonePeerDto
                {
                    DeviceId = tp.DeviceId,
                    DeviceName = tp.DeviceName,
                    IpAddress = tp.LastKnownIp,
                    ControlPort = tp.ControlPort,
                    CertFingerprintShort = RclonePeerTrustStore.ShortFingerprint(tp.CertFingerprintSha256),
                    IsPaired = true,
                    IsOnline = false,
                    IsManual = tp.IsManual,
                    LastSeenUnixMs = tp.LastSeenUnixMs
                };
            }

            lock (_stateLock)
            {
                foreach (var kv in _discoveredPeers)
                {
                    if (map.TryGetValue(kv.Key, out var existing))
                    {
                        existing.IsOnline = kv.Value.IsOnline;
                        existing.HasActiveShares = kv.Value.HasActiveShares;
                        if (!string.IsNullOrWhiteSpace(kv.Value.IpAddress)) existing.IpAddress = kv.Value.IpAddress;
                        if (kv.Value.LastSeenUnixMs > existing.LastSeenUnixMs) existing.LastSeenUnixMs = kv.Value.LastSeenUnixMs;
                    }
                    else
                    {
                        map[kv.Key] = kv.Value;
                    }
                }
            }

            return map.Values.OrderByDescending(p => p.IsPaired).ThenBy(p => p.DeviceName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private void OnChildStateChanged()
        {
            StateChanged?.Invoke();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_stateLock)
            {
                _leaseTimer?.Dispose();
                _leaseTimer = null;
                _pendingPairDecision?.TrySetResult(false);
                _pendingPairDecision = null;
            }
            StopListeners();
            TransferCoordinator.Dispose();
            ServingHost.Dispose();
            SessionRegistry.Dispose();
            ProcessHost.Dispose();
            _incomingHandshakeGate.Dispose();
        }
    }
}
