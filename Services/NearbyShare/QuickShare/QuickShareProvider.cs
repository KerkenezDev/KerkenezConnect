using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services.NearbyShare.LocalSend;

namespace KerkenezConnect.Services.NearbyShare.QuickShare
{
    /// <summary>
    /// Clean-room Google Quick Share (Android Nearby Share) LAN IPv4 provider implementing INearbyShareProvider.
    /// Zero external NuGet packages, zero WinForms/Drawing imports, zero overhead when Off.
    /// Scope: Everyone / Everyone (10 min) over IPv4 LAN.
    /// </summary>
    public sealed class QuickShareProvider : INearbyShareProvider, IDisposable
    {
        private readonly ConfigService _configService;
        private readonly IPAddress _bindAddress;
        private readonly bool _enableMdns;
        private readonly Func<string, string?>? _externalNameResolver;
        private readonly ConcurrentDictionary<string, string> _knownPeerNamesByIp = new(StringComparer.OrdinalIgnoreCase);
        private readonly MdnsQuickShareDiscovery _discovery;

        private readonly ConcurrentDictionary<string, (TaskCompletionSource<bool>? ApprovalTcs, CancellationTokenSource Cts)> _activeTransfers = new(StringComparer.Ordinal);
        private TcpListener? _listener;
        private CancellationTokenSource? _serverCts;
        private Task? _acceptTask;
        private bool _disposed;

        public string ProtocolId => "quickshare";
        public string DisplayName => "Quick Share";
        public bool SupportsFolders => true;
        public bool SupportsText => true;
        public bool SupportsVisibilityTimer => true;

        public bool IsRunning { get; private set; }
        public NearbyVisibilityMode VisibilityMode { get; private set; } = NearbyVisibilityMode.Off;
        public DateTimeOffset? VisibilityExpiresAtUtc { get; private set; }
        public int ActivePort { get; private set; }
        public string? LastError { get; private set; }

        public event Action<string>? PeersChanged;
        public event Action<NearbyTransferDto>? TransferUpdated;
        public event Action<NearbyTransferDto>? IncomingTransferRequested;
        public event Action<string>? StateChanged;

        public QuickShareProvider(ConfigService configService, Func<string, string?>? resolvePeerNameByIp = null)
            : this(configService, IPAddress.Any, enableMdns: true, resolvePeerNameByIp)
        {
        }

        internal QuickShareProvider(
            ConfigService configService,
            IPAddress bindAddress,
            bool enableMdns,
            Func<string, string?>? resolvePeerNameByIp = null)
        {
            _configService = configService;
            _bindAddress = bindAddress;
            _enableMdns = enableMdns;
            _externalNameResolver = resolvePeerNameByIp;

            _discovery = new MdnsQuickShareDiscovery(
                () => _configService.Settings.DeviceName,
                () => _configService.Settings.DeviceType,
                () => ActivePort,
                ResolveKnownPeerNameByIp);
            _discovery.PeersChanged += () => PeersChanged?.Invoke(ProtocolId);
        }

        private string? ResolveKnownPeerNameByIp(string ip)
        {
            try
            {
                string? external = _externalNameResolver?.Invoke(ip);
                if (!string.IsNullOrWhiteSpace(external)) return external;
            }
            catch
            {
            }
            return _knownPeerNamesByIp.TryGetValue(ip, out var cached) ? cached : null;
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
            int preferredPort = _configService.Settings.QuickSharePort > 0 ? _configService.Settings.QuickSharePort : 53318;

            try
            {
                TcpListener listener;
                try
                {
                    listener = new TcpListener(_bindAddress, preferredPort);
                    listener.Start();
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                {
                    // Fallback cleanly to an ephemeral port and advertise actual bound port via mDNS SRV.
                    listener = new TcpListener(_bindAddress, 0);
                    listener.Start();
                }

                _listener = listener;
                ActivePort = ((IPEndPoint)listener.LocalEndpoint).Port;
                _serverCts = new CancellationTokenSource();
                _acceptTask = Task.Run(() => AcceptLoopAsync(listener, _serverCts.Token));

                _discovery.Start(_enableMdns);

                IsRunning = true;
                VisibilityMode = mode;
                VisibilityExpiresAtUtc = mode == NearbyVisibilityMode.Everyone10Min
                    ? DateTimeOffset.UtcNow.AddMinutes(10)
                    : null;

                EventBus.Publish(new LogMessageEvent("INFO", "QUICKSHARE", $"Quick Share listening on TCP port {ActivePort} (mDNS={_enableMdns})."));
                StateChanged?.Invoke(ProtocolId);

                if (_enableMdns)
                {
                    await _discovery.AnnounceAndQueryAsync(ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                IsRunning = false;
                VisibilityMode = NearbyVisibilityMode.Off;
                VisibilityExpiresAtUtc = null;
                await StopAsync().ConfigureAwait(false);
                EventBus.Publish(new LogMessageEvent("ERROR", "QUICKSHARE", $"Failed to start Quick Share: {ex.Message}"));
            }
        }

        public async Task StopAsync()
        {
            var cts = _serverCts;
            _serverCts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }

            foreach (var entry in _activeTransfers.Values.ToArray())
            {
                try { entry.Cts.Cancel(); } catch { }
                entry.ApprovalTcs?.TrySetResult(false);
            }
            _activeTransfers.Clear();

            await _discovery.StopAsync().ConfigureAwait(false);

            var listener = _listener;
            _listener = null;
            ActivePort = 0;
            if (listener != null)
            {
                try { listener.Stop(); } catch { }
            }

            if (_acceptTask != null)
            {
                try { await _acceptTask.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false); } catch { }
                _acceptTask = null;
            }

            cts?.Dispose();
            IsRunning = false;
            VisibilityMode = NearbyVisibilityMode.Off;
            VisibilityExpiresAtUtc = null;
            StateChanged?.Invoke(ProtocolId);
        }

        public async Task TriggerDiscoveryScanAsync(CancellationToken ct = default)
        {
            if (!IsRunning) return;
            await _discovery.AnnounceAndQueryAsync(ct).ConfigureAwait(false);
        }

        public IReadOnlyList<NearbyPeerDto> GetPeers() => _discovery.GetPeers();

        public Task<string> SendFilesAsync(string peerId, IReadOnlyList<string> paths, CancellationToken ct = default)
        {
            if (!_discovery.TryGetPeer(peerId, out var peer) || peer == null)
            {
                throw new InvalidOperationException($"Quick Share peer '{peerId}' was not found.");
            }

            var expanded = ExpandFilesFlattened(paths);
            if (expanded.Count == 0)
            {
                throw new FileNotFoundException("No valid files were found in the selected paths.");
            }

            string transferId = $"qs-tx-{Guid.NewGuid():N}";
            var txCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _activeTransfers[transferId] = (null, txCts);

            var session = new QuickShareSession();
            _ = Task.Run(async () =>
            {
                try
                {
                    await session.RunOutgoingAsync(
                        transferId,
                        peer,
                        _discovery.EndpointId,
                        _configService.Settings.DeviceName,
                        _discovery.LocalEndpointInfo,
                        expanded,
                        textPayload: null,
                        txCts.Token,
                        dto => TransferUpdated?.Invoke(dto)).ConfigureAwait(false);
                }
                finally
                {
                    _activeTransfers.TryRemove(transferId, out _);
                    txCts.Dispose();
                }
            }, CancellationToken.None);

            return Task.FromResult(transferId);
        }

        public Task<string> SendTextAsync(string peerId, string text, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(text))
            {
                throw new ArgumentException("Cannot send empty text via Quick Share.", nameof(text));
            }
            if (!_discovery.TryGetPeer(peerId, out var peer) || peer == null)
            {
                throw new InvalidOperationException($"Quick Share peer '{peerId}' was not found.");
            }

            string transferId = $"qs-tx-{Guid.NewGuid():N}";
            var txCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _activeTransfers[transferId] = (null, txCts);

            var session = new QuickShareSession();
            _ = Task.Run(async () =>
            {
                try
                {
                    await session.RunOutgoingAsync(
                        transferId,
                        peer,
                        _discovery.EndpointId,
                        _configService.Settings.DeviceName,
                        _discovery.LocalEndpointInfo,
                        files: null,
                        textPayload: text,
                        txCts.Token,
                        dto => TransferUpdated?.Invoke(dto)).ConfigureAwait(false);
                }
                finally
                {
                    _activeTransfers.TryRemove(transferId, out _);
                    txCts.Dispose();
                }
            }, CancellationToken.None);

            return Task.FromResult(transferId);
        }

        public Task RespondToIncomingAsync(string transferId, bool accept, string? pin = null)
        {
            if (_activeTransfers.TryGetValue(transferId, out var entry))
            {
                entry.ApprovalTcs?.TrySetResult(accept);
            }
            return Task.CompletedTask;
        }

        public Task CancelTransferAsync(string transferId)
        {
            if (_activeTransfers.TryGetValue(transferId, out var entry))
            {
                try { entry.Cts.Cancel(); } catch { }
                entry.ApprovalTcs?.TrySetResult(false);
            }
            return Task.CompletedTask;
        }

        internal void InjectPeerForTesting(NearbyPeerDto peer) => _discovery.InjectPeer(peer);

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    var captured = client;
                    client = null;
                    string remoteIp = (captured.Client.RemoteEndPoint as IPEndPoint)?.Address is IPAddress addr
                        ? (addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4() : addr).ToString()
                        : "127.0.0.1";

                    _ = Task.Run(async () =>
                    {
                        using (captured)
                        {
                            var session = new QuickShareSession();
                            await session.RunIncomingAsync(
                                captured,
                                remoteIp,
                                _configService.Settings.GetEffectiveNearbyIncomingPath(),
                                (id, tcs, txCts, _) => _activeTransfers.TryAdd(id, (tcs, txCts)),
                                id => _activeTransfers.TryRemove(id, out _),
                                dto => IncomingTransferRequested?.Invoke(dto),
                                dto => TransferUpdated?.Invoke(dto),
                                ct,
                                (ip, discoveredName) =>
                                {
                                    _knownPeerNamesByIp[ip] = discoveredName;
                                    _discovery.UpdatePeerNameByIp(ip, discoveredName);
                                }).ConfigureAwait(false);
                        }
                    }, CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    client?.Dispose();
                    break;
                }
                catch (ObjectDisposedException)
                {
                    client?.Dispose();
                    break;
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    client?.Dispose();
                    break;
                }
                catch
                {
                    client?.Dispose();
                }
            }
        }

        private static List<(string FullPath, string Name, long Size, string MimeType)> ExpandFilesFlattened(IReadOnlyList<string> paths)
        {
            var results = new List<(string, string, long, string)>();
            foreach (string rawPath in paths)
            {
                if (string.IsNullOrWhiteSpace(rawPath)) continue;
                if (File.Exists(rawPath))
                {
                    var fi = new FileInfo(rawPath);
                    results.Add((fi.FullName, fi.Name, fi.Length, LocalSendPathHelper.GuessMimeType(fi.FullName)));
                }
                else if (Directory.Exists(rawPath))
                {
                    foreach (string file in Directory.EnumerateFiles(rawPath, "*", SearchOption.AllDirectories))
                    {
                        var fi = new FileInfo(file);
                        results.Add((fi.FullName, fi.Name, fi.Length, LocalSendPathHelper.GuessMimeType(fi.FullName)));
                    }
                }
            }
            return results;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { StopAsync().Wait(TimeSpan.FromMilliseconds(400)); } catch { }
            _discovery.Dispose();
        }
    }
}
