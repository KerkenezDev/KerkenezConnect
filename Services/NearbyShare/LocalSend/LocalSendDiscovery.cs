using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Cryptography;
using KerkenezConnect.Models;
using KerkenezConnect.Network;

namespace KerkenezConnect.Services.NearbyShare.LocalSend
{
    /// <summary>
    /// Clean-room LocalSend v2 UDP multicast discovery (224.0.0.167:53317).
    /// Binds strictly to physical IPv4 interfaces with explicit MulticastInterface options.
    /// </summary>
    internal sealed class LocalSendDiscovery : IDisposable
    {
        public const string MulticastGroupAddress = "224.0.0.167";
        private static readonly IPAddress MulticastGroupIp = IPAddress.Parse(MulticastGroupAddress);
        private static readonly TimeSpan PeerExpiry = TimeSpan.FromSeconds(60);

        private readonly Func<LocalSendInfoDto> _getLocalInfo;
        private readonly Func<int> _getActivePort;
        private readonly Func<NearbyPeerDto, LocalSendInfoDto, CancellationToken, Task<bool>> _tryRegisterHttpAsync;
        private readonly ConcurrentDictionary<string, NearbyPeerDto> _peers = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(Socket Socket, IPAddress LocalIp)> _nicSockets = new();

        private CancellationTokenSource? _cts;
        private readonly List<Task> _tasks = new();
        private bool _enableMulticast;
        private int _port;
        private bool _disposed;

        public event Action? PeersChanged;

        public LocalSendDiscovery(
            Func<LocalSendInfoDto> getLocalInfo,
            Func<int> getActivePort,
            Func<NearbyPeerDto, LocalSendInfoDto, CancellationToken, Task<bool>> tryRegisterHttpAsync)
        {
            _getLocalInfo = getLocalInfo;
            _getActivePort = getActivePort;
            _tryRegisterHttpAsync = tryRegisterHttpAsync;
        }

        public void Start(int port, bool enableMulticast)
        {
            Stop();

            _port = port;
            _enableMulticast = enableMulticast;
            _cts = new CancellationTokenSource();

            _tasks.Add(Task.Run(() => ExpiryLoopAsync(_cts.Token)));

            if (!enableMulticast)
            {
                return;
            }

            var interfaces = UdpDiscoveryService.GetLocalIPv4Interfaces(excludeVirtual: true);
            foreach (var iface in interfaces)
            {
                try
                {
                    var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    sock.Bind(new IPEndPoint(IPAddress.Any, port));
                    sock.SetSocketOption(
                        SocketOptionLevel.IP,
                        SocketOptionName.AddMembership,
                        new MulticastOption(MulticastGroupIp, iface.Address));
                    sock.SetSocketOption(
                        SocketOptionLevel.IP,
                        SocketOptionName.MulticastInterface,
                        iface.Address.GetAddressBytes());
                    sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);

                    _nicSockets.Add((sock, iface.Address));
                    _tasks.Add(Task.Run(() => ListenLoopAsync(sock, _cts.Token)));
                }
                catch (SocketException ex)
                {
                    EventBus.Publish(new LogMessageEvent("WARN", "LOCALSEND", $"Multicast bind skipped on {iface.Address}:{port}: {ex.Message}"));
                }
                catch (Exception ex)
                {
                    EventBus.Publish(new LogMessageEvent("DEBUG", "LOCALSEND", $"Multicast init failed on {iface.Address}: {ex.Message}"));
                }
            }
        }

        public async Task SendAnnouncementAsync(bool isAnnounce, CancellationToken ct = default)
        {
            if (!_enableMulticast || _nicSockets.Count == 0) return;

            var localInfo = _getLocalInfo();
            var dto = new LocalSendAnnouncementDto
            {
                Alias = localInfo.Alias,
                Version = localInfo.Version,
                DeviceModel = localInfo.DeviceModel,
                DeviceType = localInfo.DeviceType,
                Fingerprint = localInfo.Fingerprint,
                Download = localInfo.Download,
                Port = _getActivePort(),
                Protocol = "https",
                Announce = isAnnounce
            };

            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(dto, ConnectJsonContext.Default.LocalSendAnnouncementDto);
            var endpoint = new IPEndPoint(MulticastGroupIp, _port);

            foreach (var (sock, _) in _nicSockets.ToArray())
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    await sock.SendToAsync(payload, SocketFlags.None, endpoint, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                }
            }
        }

        public void UpsertPeer(LocalSendInfoDto info, string ipAddress, int port, string? protocol = "https")
        {
            if (!string.Equals(protocol, "https", StringComparison.OrdinalIgnoreCase))
            {
                EventBus.Publish(new LogMessageEvent("DEBUG", "LOCALSEND", $"Skipping plain HTTP peer '{info.Alias}' at {ipAddress}:{port} (HTTPS required)."));
                return;
            }

            string localFp = FingerprintHelper.NormalizeFingerprint(_getLocalInfo().Fingerprint);
            string remoteFp = FingerprintHelper.NormalizeFingerprint(info.Fingerprint ?? string.Empty);
            if (string.IsNullOrEmpty(remoteFp) || FingerprintHelper.FingerprintsMatch(localFp, remoteFp))
            {
                return;
            }

            var peer = new NearbyPeerDto
            {
                PeerId = remoteFp,
                ProtocolId = "localsend",
                DisplayName = string.IsNullOrWhiteSpace(info.Alias) ? ipAddress : info.Alias,
                DeviceType = NormalizeDeviceType(info.DeviceType),
                IpAddress = ipAddress,
                Port = port > 0 ? port : 53317,
                Model = info.DeviceModel,
                Fingerprint = remoteFp,
                LastSeenUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                SupportsFolders = true
            };

            _peers[peer.PeerId] = peer;
            PeersChanged?.Invoke();
        }

        public void InjectPeer(NearbyPeerDto peer)
        {
            _peers[peer.PeerId] = peer;
            PeersChanged?.Invoke();
        }

        public bool TryGetPeer(string peerId, out NearbyPeerDto? peer)
        {
            return _peers.TryGetValue(peerId, out peer);
        }

        public IReadOnlyList<NearbyPeerDto> GetPeers()
        {
            return _peers.Values
                .OrderByDescending(p => p.LastSeenUnixMs)
                .ToList();
        }

        private async Task ListenLoopAsync(Socket sock, CancellationToken ct)
        {
            byte[] buffer = new byte[4096];
            var remoteEp = new IPEndPoint(IPAddress.Any, 0);

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var result = await sock.ReceiveFromAsync(buffer, SocketFlags.None, remoteEp, ct).ConfigureAwait(false);
                    if (result.ReceivedBytes <= 0 || result.RemoteEndPoint is not IPEndPoint senderEp)
                    {
                        continue;
                    }

                    var addr = senderEp.Address.IsIPv4MappedToIPv6
                        ? senderEp.Address.MapToIPv4()
                        : senderEp.Address;

                    var announcement = JsonSerializer.Deserialize(
                        buffer.AsSpan(0, result.ReceivedBytes),
                        ConnectJsonContext.Default.LocalSendAnnouncementDto);

                    if (announcement == null) continue;

                    if (!string.Equals(announcement.Protocol, "https", StringComparison.OrdinalIgnoreCase))
                    {
                        EventBus.Publish(new LogMessageEvent("DEBUG", "LOCALSEND", $"Ignored non-HTTPS LocalSend announcement from {addr}:{announcement.Port} (protocol={announcement.Protocol})."));
                        continue;
                    }

                    string localFp = FingerprintHelper.NormalizeFingerprint(_getLocalInfo().Fingerprint);
                    string remoteFp = FingerprintHelper.NormalizeFingerprint(announcement.Fingerprint ?? string.Empty);
                    if (string.IsNullOrEmpty(remoteFp) || FingerprintHelper.FingerprintsMatch(localFp, remoteFp))
                    {
                        continue;
                    }

                    UpsertPeer(announcement, addr.ToString(), announcement.Port, announcement.Protocol);

                    if (announcement.Announce && _peers.TryGetValue(remoteFp, out var peer))
                    {
                        _ = ReplyToAnnouncementAsync(peer, ct);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    EventBus.Publish(new LogMessageEvent("DEBUG", "LOCALSEND", $"Multicast parse/receive error: {ex.Message}"));
                }
            }
        }

        private async Task ReplyToAnnouncementAsync(NearbyPeerDto peer, CancellationToken ct)
        {
            try
            {
                bool registered = await _tryRegisterHttpAsync(peer, _getLocalInfo(), ct).ConfigureAwait(false);
                if (!registered && !ct.IsCancellationRequested)
                {
                    await SendAnnouncementAsync(isAnnounce: false, ct).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }

        private async Task ExpiryLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                    long cutoff = DateTimeOffset.UtcNow.Subtract(PeerExpiry).ToUnixTimeMilliseconds();
                    bool removedAny = false;

                    foreach (var kvp in _peers)
                    {
                        if (kvp.Value.LastSeenUnixMs < cutoff)
                        {
                            if (_peers.TryRemove(kvp.Key, out _))
                            {
                                removedAny = true;
                            }
                        }
                    }

                    if (removedAny)
                    {
                        PeersChanged?.Invoke();
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                }
            }
        }

        private static string NormalizeDeviceType(string? raw)
        {
            return (raw ?? string.Empty).ToLowerInvariant() switch
            {
                "mobile" or "phone" => "phone",
                "tablet" => "tablet",
                "laptop" => "laptop",
                "desktop" => "desktop",
                _ => "phone"
            };
        }

        public void Stop()
        {
            var cts = _cts;
            _cts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }

            foreach (var (sock, _) in _nicSockets)
            {
                try { sock.Close(); } catch { }
                try { sock.Dispose(); } catch { }
            }
            _nicSockets.Clear();

            if (_tasks.Count > 0)
            {
                try
                {
                    Task.WhenAll(_tasks).Wait(TimeSpan.FromMilliseconds(250));
                }
                catch
                {
                }
                _tasks.Clear();
            }

            cts?.Dispose();
            bool hadPeers = !_peers.IsEmpty;
            _peers.Clear();
            if (hadPeers)
            {
                PeersChanged?.Invoke();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
        }
    }
}
