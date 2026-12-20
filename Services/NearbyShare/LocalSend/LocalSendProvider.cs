using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Cryptography;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.NearbyShare.LocalSend
{
    /// <summary>
    /// Clean-room MIT-compatible LocalSend v2.1 provider implementing INearbyShareProvider.
    /// Consumes zero sockets, threads, or memory when stopped.
    /// </summary>
    public sealed class LocalSendProvider : INearbyShareProvider, IDisposable
    {
        private readonly ConfigService _configService;
        private readonly CertificateService _certificateService;
        private readonly IPAddress _bindAddress;
        private readonly bool _enableMulticast;
        private readonly LocalSendClient _client;
        private readonly LocalSendDiscovery _discovery;
        private readonly LocalSendServer _server;
        private bool _disposed;

        public string ProtocolId => "localsend";
        public string DisplayName => "LocalSend";
        public bool SupportsFolders => true;
        public bool SupportsText => true;
        public bool SupportsVisibilityTimer => true;

        public bool IsRunning { get; private set; }
        public NearbyVisibilityMode VisibilityMode { get; private set; } = NearbyVisibilityMode.Off;
        public DateTimeOffset? VisibilityExpiresAtUtc { get; private set; }
        public int ActivePort => _server.ActivePort;
        public string? LastError { get; private set; }

        public event Action<string>? PeersChanged;
        public event Action<NearbyTransferDto>? TransferUpdated;
        public event Action<NearbyTransferDto>? IncomingTransferRequested;
        public event Action<string>? StateChanged;

        public LocalSendProvider(ConfigService configService, CertificateService certificateService)
            : this(configService, certificateService, IPAddress.Any, enableMulticast: true)
        {
        }

        internal LocalSendProvider(
            ConfigService configService,
            CertificateService certificateService,
            IPAddress bindAddress,
            bool enableMulticast)
        {
            _configService = configService;
            _certificateService = certificateService;
            _bindAddress = bindAddress;
            _enableMulticast = enableMulticast;

            _client = new LocalSendClient(BuildLocalInfo, dto => TransferUpdated?.Invoke(dto));
            _discovery = new LocalSendDiscovery(
                BuildLocalInfo,
                () => ActivePort,
                (peer, info, ct) => _client.RegisterAsync(peer, info, ct));
            _discovery.PeersChanged += () => PeersChanged?.Invoke(ProtocolId);

            _server = new LocalSendServer(
                () => _certificateService.Certificate,
                BuildLocalInfo,
                () => _configService.Settings.GetEffectiveNearbyIncomingPath(),
                () => (_configService.Settings.LocalSendRequirePin, _configService.Settings.LocalSendPin),
                (info, ip, port) => _discovery.UpsertPeer(info, ip, port, "https"),
                dto => IncomingTransferRequested?.Invoke(dto),
                dto => TransferUpdated?.Invoke(dto));
        }

        public async Task StartAsync(NearbyVisibilityMode mode, CancellationToken ct = default)
        {
            if (mode == NearbyVisibilityMode.Off)
            {
                await StopAsync().ConfigureAwait(false);
                return;
            }

            if (IsRunning)
            {
                VisibilityMode = mode;
                VisibilityExpiresAtUtc = mode == NearbyVisibilityMode.Everyone10Min
                    ? DateTimeOffset.UtcNow.AddMinutes(10)
                    : null;
                StateChanged?.Invoke(ProtocolId);
                return;
            }

            LastError = null;
            int port = _configService.Settings.LocalSendPort > 0 ? _configService.Settings.LocalSendPort : 53317;

            try
            {
                _server.Start(_bindAddress, port);
                _discovery.Start(_server.ActivePort, _enableMulticast);
                IsRunning = true;
                VisibilityMode = mode;
                VisibilityExpiresAtUtc = mode == NearbyVisibilityMode.Everyone10Min
                    ? DateTimeOffset.UtcNow.AddMinutes(10)
                    : null;

                EventBus.Publish(new LogMessageEvent("INFO", "LOCALSEND", $"LocalSend v2 listening on HTTPS port {_server.ActivePort} (multicast={_enableMulticast})."));
                StateChanged?.Invoke(ProtocolId);

                if (_enableMulticast)
                {
                    await _discovery.SendAnnouncementAsync(isAnnounce: true, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                IsRunning = false;
                VisibilityMode = NearbyVisibilityMode.Off;
                VisibilityExpiresAtUtc = null;
                _discovery.Stop();
                _server.Stop();
                EventBus.Publish(new LogMessageEvent("ERROR", "LOCALSEND", $"Failed to start LocalSend: {ex.Message}"));
                StateChanged?.Invoke(ProtocolId);
            }
        }

        public Task StopAsync()
        {
            _discovery.Stop();
            _server.Stop();
            IsRunning = false;
            VisibilityMode = NearbyVisibilityMode.Off;
            VisibilityExpiresAtUtc = null;
            StateChanged?.Invoke(ProtocolId);
            return Task.CompletedTask;
        }

        public async Task TriggerDiscoveryScanAsync(CancellationToken ct = default)
        {
            if (!IsRunning) return;
            await _discovery.SendAnnouncementAsync(isAnnounce: true, ct).ConfigureAwait(false);
        }

        public IReadOnlyList<NearbyPeerDto> GetPeers() => _discovery.GetPeers();

        public Task<string> SendFilesAsync(string peerId, IReadOnlyList<string> paths, CancellationToken ct = default)
        {
            if (!_discovery.TryGetPeer(peerId, out var peer) || peer == null)
            {
                throw new InvalidOperationException($"LocalSend peer '{peerId}' was not found.");
            }
            return _client.StartSendFilesAsync(peer, paths, ct);
        }

        public Task<string> SendTextAsync(string peerId, string text, CancellationToken ct = default)
        {
            if (!_discovery.TryGetPeer(peerId, out var peer) || peer == null)
            {
                throw new InvalidOperationException($"LocalSend peer '{peerId}' was not found.");
            }
            return _client.StartSendTextAsync(peer, text, ct);
        }

        public Task RespondToIncomingAsync(string transferId, bool accept, string? pin = null)
        {
            if (_server.OwnsTransfer(transferId))
            {
                _server.TryRespondToIncoming(transferId, accept);
            }
            else if (_client.OwnsTransfer(transferId))
            {
                _client.TrySubmitPinResponse(transferId, accept, pin);
            }
            return Task.CompletedTask;
        }

        public Task CancelTransferAsync(string transferId)
        {
            if (_server.OwnsTransfer(transferId))
            {
                _server.TryCancelTransfer(transferId);
            }
            else if (_client.OwnsTransfer(transferId))
            {
                _client.TryCancelTransfer(transferId);
            }
            return Task.CompletedTask;
        }

        internal void InjectPeerForTesting(NearbyPeerDto peer) => _discovery.InjectPeer(peer);

        private LocalSendInfoDto BuildLocalInfo()
        {
            var s = _configService.Settings;
            string alias = !string.IsNullOrWhiteSpace(s.LocalSendAlias) ? s.LocalSendAlias : s.DeviceName;
            string fp = FingerprintHelper.NormalizeFingerprint(_certificateService.CertificateSha256Fingerprint);
            return new LocalSendInfoDto
            {
                Alias = string.IsNullOrWhiteSpace(alias) ? Environment.MachineName : alias,
                Version = "2.1",
                DeviceModel = "Windows",
                DeviceType = string.IsNullOrWhiteSpace(s.DeviceType) ? "desktop" : s.DeviceType,
                Fingerprint = fp,
                Download = false
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _client.Dispose();
            _discovery.Dispose();
            _server.Dispose();
        }
    }
}
