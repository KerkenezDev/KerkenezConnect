using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.NearbyShare
{
    /// <summary>
    /// Coordinates all registered driverless LAN sharing providers (LocalSend v2, Quick Share, etc.),
    /// enforces the temporary Everyone (10 min) auto-off timer, tracks bounded transfer history,
    /// and exposes read-only snapshot hydration for the --ui subprocess.
    /// Zero WinForms/Drawing dependencies so --daemon stays lightweight.
    /// </summary>
    public sealed class NearbyShareManager : IDisposable
    {
        public const int MaxTransferHistory = 50;

        private readonly ConfigService _configService;
        private readonly object _lock = new();
        private readonly List<INearbyShareProvider> _orderedProviders = new();
        private readonly Dictionary<string, INearbyShareProvider> _providersById = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CancellationTokenSource> _visibilityTimers = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _transferOwners = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<NearbyTransferDto> _transfers = new();

        // Snapshot cache used only when running inside --ui subprocess
        private List<NearbyProviderStatusDto> _proxyProviders = new();
        private List<NearbyPeerDto> _proxyPeers = new();
        private bool _isProxyMode;
        private bool _disposed;

        public TimeSpan TemporaryVisibilityDuration { get; internal set; } = TimeSpan.FromMinutes(10);

        public event Action<string>? StateChanged;
        public event Action<string>? PeersChanged;
        public event Action<NearbyTransferDto>? TransferUpdated;
        public event Action<NearbyTransferDto>? IncomingTransferRequested;

        public NearbyShareManager(ConfigService configService, bool isUiSubprocess = false, TimeSpan? temporaryVisibilityDuration = null)
        {
            _configService = configService;
            _isProxyMode = isUiSubprocess;
            if (temporaryVisibilityDuration.HasValue)
            {
                TemporaryVisibilityDuration = temporaryVisibilityDuration.Value;
            }
        }

        public bool HasActiveTransfers
        {
            get
            {
                lock (_lock)
                {
                    return _transfers.Any(t =>
                        t.Status == NearbyTransferStatus.PendingApproval ||
                        t.Status == NearbyTransferStatus.Transferring);
                }
            }
        }

        public void RegisterProvider(INearbyShareProvider provider)
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));

            lock (_lock)
            {
                if (_providersById.ContainsKey(provider.ProtocolId))
                {
                    return;
                }

                _orderedProviders.Add(provider);
                _providersById[provider.ProtocolId] = provider;
            }

            provider.PeersChanged += OnProviderPeersChanged;
            provider.TransferUpdated += OnProviderTransferUpdated;
            provider.IncomingTransferRequested += OnProviderIncomingTransferRequested;
            provider.StateChanged += OnProviderStateChanged;
        }

        public bool TryGetProvider(string protocolId, out INearbyShareProvider? provider)
        {
            lock (_lock)
            {
                return _providersById.TryGetValue(protocolId, out provider);
            }
        }

        public async Task StartConfiguredProvidersAsync(CancellationToken ct = default)
        {
            if (_isProxyMode || _disposed) return;

            var s = _configService.Settings;
            if (s.LocalSendStartEnabled && TryGetProvider("localsend", out var localSend) && localSend != null)
            {
                await SetProviderModeAsync("localsend", NearbyVisibilityMode.AlwaysEveryone, ct);
            }

            if (s.QuickShareStartEnabled && TryGetProvider("quickshare", out var quickShare) && quickShare != null)
            {
                var mode = Enum.TryParse<NearbyVisibilityMode>(s.QuickShareDefaultVisibility, true, out var parsed) &&
                           parsed != NearbyVisibilityMode.Off
                    ? parsed
                    : NearbyVisibilityMode.Everyone10Min;
                await SetProviderModeAsync("quickshare", mode, ct);
            }
        }

        public async Task SetProviderModeAsync(string protocolId, NearbyVisibilityMode mode, CancellationToken ct = default)
        {
            if (_disposed || _isProxyMode) return;
            if (!TryGetProvider(protocolId, out var provider) || provider == null)
            {
                return;
            }

            CancelVisibilityTimer(protocolId);

            if (mode == NearbyVisibilityMode.Off)
            {
                await provider.StopAsync();
                StateChanged?.Invoke(protocolId);
                PeersChanged?.Invoke(protocolId);
                if (!HasActiveTransfers)
                {
                    NativeMethods.EmptyWorkingSetOnly();
                }
                return;
            }

            await provider.StartAsync(mode, ct);

            if (mode == NearbyVisibilityMode.Everyone10Min && provider.SupportsVisibilityTimer && provider.IsRunning)
            {
                ScheduleVisibilityAutoOff(protocolId, TemporaryVisibilityDuration);
            }

            StateChanged?.Invoke(protocolId);
            PeersChanged?.Invoke(protocolId);
        }

        public async Task TriggerScanAsync(string? protocolId = null, CancellationToken ct = default)
        {
            if (_disposed || _isProxyMode) return;

            List<INearbyShareProvider> targets;
            lock (_lock)
            {
                if (!string.IsNullOrWhiteSpace(protocolId) && !string.Equals(protocolId, "all", StringComparison.OrdinalIgnoreCase))
                {
                    targets = _providersById.TryGetValue(protocolId, out var single) && single.IsRunning
                        ? new List<INearbyShareProvider> { single }
                        : new List<INearbyShareProvider>();
                }
                else
                {
                    targets = _orderedProviders.Where(p => p.IsRunning).ToList();
                }
            }

            foreach (var p in targets)
            {
                try
                {
                    await p.TriggerDiscoveryScanAsync(ct);
                }
                catch (Exception ex)
                {
                    EventBus.Publish(new LogMessageEvent("WARN", "NEARBY", $"[{p.ProtocolId}] Discovery scan error: {ex.Message}"));
                }
            }
        }

        public async Task<string?> SendFilesAsync(string protocolId, string peerId, IReadOnlyList<string> paths, CancellationToken ct = default)
        {
            if (_disposed || _isProxyMode) return null;
            if (!TryGetProvider(protocolId, out var provider) || provider == null)
            {
                return null;
            }

            string transferId = await provider.SendFilesAsync(peerId, paths, ct);
            if (!string.IsNullOrWhiteSpace(transferId))
            {
                lock (_lock)
                {
                    _transferOwners[transferId] = provider.ProtocolId;
                }
            }
            return transferId;
        }

        public async Task<string?> SendTextAsync(string protocolId, string peerId, string text, CancellationToken ct = default)
        {
            if (_disposed || _isProxyMode) return null;
            if (!TryGetProvider(protocolId, out var provider) || provider == null)
            {
                return null;
            }

            string transferId = await provider.SendTextAsync(peerId, text, ct);
            if (!string.IsNullOrWhiteSpace(transferId))
            {
                lock (_lock)
                {
                    _transferOwners[transferId] = provider.ProtocolId;
                }
            }
            return transferId;
        }

        public async Task RespondToTransferAsync(string transferId, bool accept, string? pin = null)
        {
            if (_disposed || _isProxyMode || string.IsNullOrWhiteSpace(transferId)) return;

            INearbyShareProvider? provider = FindProviderForTransfer(transferId);
            if (provider != null)
            {
                await provider.RespondToIncomingAsync(transferId, accept, pin);
            }
        }

        public async Task CancelTransferAsync(string transferId)
        {
            if (_disposed || _isProxyMode || string.IsNullOrWhiteSpace(transferId)) return;

            INearbyShareProvider? provider = FindProviderForTransfer(transferId);
            if (provider != null)
            {
                await provider.CancelTransferAsync(transferId);
            }
        }

        public List<NearbyProviderStatusDto> GetProviderStatuses()
        {
            lock (_lock)
            {
                if (_isProxyMode)
                {
                    return _proxyProviders.Select(p => new NearbyProviderStatusDto
                    {
                        ProtocolId = p.ProtocolId,
                        DisplayName = p.DisplayName,
                        IsRunning = p.IsRunning,
                        VisibilityMode = p.VisibilityMode,
                        ExpiresAtUnixMs = p.ExpiresAtUnixMs,
                        ActivePort = p.ActivePort,
                        SupportsFolders = p.SupportsFolders,
                        SupportsText = p.SupportsText,
                        SupportsVisibilityTimer = p.SupportsVisibilityTimer,
                        LastError = p.LastError
                    }).ToList();
                }

                var list = new List<NearbyProviderStatusDto>(_orderedProviders.Count);
                foreach (var p in _orderedProviders)
                {
                    list.Add(new NearbyProviderStatusDto
                    {
                        ProtocolId = p.ProtocolId,
                        DisplayName = p.DisplayName,
                        IsRunning = p.IsRunning,
                        VisibilityMode = p.VisibilityMode,
                        ExpiresAtUnixMs = p.VisibilityExpiresAtUtc?.ToUnixTimeMilliseconds(),
                        ActivePort = p.ActivePort,
                        SupportsFolders = p.SupportsFolders,
                        SupportsText = p.SupportsText,
                        SupportsVisibilityTimer = p.SupportsVisibilityTimer,
                        LastError = p.LastError
                    });
                }
                return list;
            }
        }

        public List<NearbyPeerDto> GetAllPeers(string? protocolId = null)
        {
            bool filter = !string.IsNullOrWhiteSpace(protocolId) && !string.Equals(protocolId, "all", StringComparison.OrdinalIgnoreCase);

            List<INearbyShareProvider> providers;
            lock (_lock)
            {
                if (_isProxyMode)
                {
                    return _proxyPeers
                        .Where(p => !filter || string.Equals(p.ProtocolId, protocolId, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }

                providers = _orderedProviders
                    .Where(p => !filter || string.Equals(p.ProtocolId, protocolId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            var peers = new List<NearbyPeerDto>();
            foreach (var p in providers)
            {
                try
                {
                    peers.AddRange(p.GetPeers());
                }
                catch { }
            }
            return peers;
        }

        public List<NearbyTransferDto> GetTransfers()
        {
            lock (_lock)
            {
                return _transfers.Select(t => t.Clone()).ToList();
            }
        }

        public bool TryGetTransfer(string transferId, out NearbyTransferDto? transfer)
        {
            lock (_lock)
            {
                var found = _transfers.FirstOrDefault(t => string.Equals(t.TransferId, transferId, StringComparison.OrdinalIgnoreCase));
                transfer = found?.Clone();
                return transfer != null;
            }
        }

        public void ImportSnapshot(
            List<NearbyProviderStatusDto>? providers,
            List<NearbyPeerDto>? peers,
            List<NearbyTransferDto>? transfers)
        {
            lock (_lock)
            {
                _isProxyMode = true;
                _proxyProviders = providers ?? new List<NearbyProviderStatusDto>();
                _proxyPeers = peers ?? new List<NearbyPeerDto>();
                _transfers.Clear();
                if (transfers != null)
                {
                    foreach (var t in transfers.Take(MaxTransferHistory))
                    {
                        if (t != null)
                        {
                            _transfers.Add(t.Clone());
                        }
                    }
                }
            }

            StateChanged?.Invoke("all");
        }

        private INearbyShareProvider? FindProviderForTransfer(string transferId)
        {
            lock (_lock)
            {
                if (_transferOwners.TryGetValue(transferId, out var protocolId) &&
                    _providersById.TryGetValue(protocolId, out var owner))
                {
                    return owner;
                }

                var found = _transfers.FirstOrDefault(t => string.Equals(t.TransferId, transferId, StringComparison.OrdinalIgnoreCase));
                if (found != null && _providersById.TryGetValue(found.ProtocolId, out var fallbackOwner))
                {
                    return fallbackOwner;
                }

                return null;
            }
        }

        private void RecordOrUpdateTransfer(NearbyTransferDto transfer)
        {
            lock (_lock)
            {
                _transferOwners[transfer.TransferId] = transfer.ProtocolId;

                int existingIdx = _transfers.FindIndex(t =>
                    string.Equals(t.TransferId, transfer.TransferId, StringComparison.OrdinalIgnoreCase));

                var copy = transfer.Clone();
                if (existingIdx >= 0)
                {
                    _transfers.RemoveAt(existingIdx);
                }

                _transfers.Insert(0, copy);

                while (_transfers.Count > MaxTransferHistory)
                {
                    var removed = _transfers[^1];
                    _transfers.RemoveAt(_transfers.Count - 1);
                    _transferOwners.Remove(removed.TransferId);
                }
            }
        }

        private void ScheduleVisibilityAutoOff(string protocolId, TimeSpan duration)
        {
            if (duration <= TimeSpan.Zero) return;

            var cts = new CancellationTokenSource();
            CancellationTokenSource? previous;
            lock (_lock)
            {
                _visibilityTimers.TryGetValue(protocolId, out previous);
                _visibilityTimers[protocolId] = cts;
            }
            try { previous?.Cancel(); previous?.Dispose(); } catch { }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(duration, cts.Token);
                    if (cts.IsCancellationRequested || _disposed) return;

                    EventBus.Publish(new LogMessageEvent("INFO", "NEARBY", $"[{protocolId}] Temporary visibility expired; stopping provider."));
                    await SetProviderModeAsync(protocolId, NearbyVisibilityMode.Off);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    EventBus.Publish(new LogMessageEvent("WARN", "NEARBY", $"[{protocolId}] Visibility timer error: {ex.Message}"));
                }
            });
        }

        private void CancelVisibilityTimer(string protocolId)
        {
            CancellationTokenSource? cts;
            lock (_lock)
            {
                if (_visibilityTimers.TryGetValue(protocolId, out cts))
                {
                    _visibilityTimers.Remove(protocolId);
                }
            }

            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }
        }

        private void OnProviderPeersChanged(string protocolId)
        {
            PeersChanged?.Invoke(protocolId);
        }

        private void OnProviderStateChanged(string protocolId)
        {
            StateChanged?.Invoke(protocolId);
        }

        private void OnProviderTransferUpdated(NearbyTransferDto transfer)
        {
            RecordOrUpdateTransfer(transfer);
            TransferUpdated?.Invoke(transfer.Clone());
        }

        private void OnProviderIncomingTransferRequested(NearbyTransferDto transfer)
        {
            RecordOrUpdateTransfer(transfer);
            IncomingTransferRequested?.Invoke(transfer.Clone());
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            List<CancellationTokenSource> timers;
            List<INearbyShareProvider> providers;
            lock (_lock)
            {
                timers = _visibilityTimers.Values.ToList();
                _visibilityTimers.Clear();
                providers = _orderedProviders.ToList();
            }

            foreach (var cts in timers)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }

            foreach (var p in providers)
            {
                p.PeersChanged -= OnProviderPeersChanged;
                p.TransferUpdated -= OnProviderTransferUpdated;
                p.IncomingTransferRequested -= OnProviderIncomingTransferRequested;
                p.StateChanged -= OnProviderStateChanged;

                try
                {
                    if (p.IsRunning)
                    {
                        p.StopAsync().GetAwaiter().GetResult();
                    }
                }
                catch { }
            }
        }
    }
}
