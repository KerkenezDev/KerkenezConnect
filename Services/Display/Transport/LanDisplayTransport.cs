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

namespace KerkenezConnect.Services.Display.Transport
{
    /// <summary>
    /// Wi-Fi / Ethernet display transport using UDP presence beacons and TCP control listener.
    /// Strictly honors paired display_devices.dat identities for readiness and filters to physical NICs.
    /// </summary>
    public sealed class LanDisplayTransport : IDisplayTransport
    {
        private readonly ConfigService _configService;
        private readonly CertificateService _certificateService;
        private readonly DisplayTrustStore _trustStore;
        private readonly ConcurrentDictionary<string, DisplayDeviceDto> _readyPeers = new(StringComparer.OrdinalIgnoreCase);

        private Socket? _udpSocket;
        private TcpListener? _tcpListener;
        private CancellationTokenSource? _cts;
        private Task? _udpLoop;
        private Task? _tcpLoop;
        private Task? _beaconLoop;
        private bool _disposed;

        public string TransportId => "lan";
        public bool IsRunning => _cts != null && !_cts.IsCancellationRequested;
        public int ActiveControlPort { get; private set; }
        public bool IsUdpBound { get; private set; }
        public bool IsTcpBound { get; private set; }
        public string? LastBindError { get; private set; }

        public event Action? DeviceReadinessChanged;
        public event Action<IncomingDisplayConnectionEventArgs>? IncomingConnectionReceived;

        public LanDisplayTransport(ConfigService configService, CertificateService certificateService, DisplayTrustStore trustStore)
        {
            _configService = configService;
            _certificateService = certificateService;
            _trustStore = trustStore;
        }

        public Task StartAsync(CancellationToken ct = default)
        {
            if (IsRunning || _disposed) return Task.CompletedTask;

            int port = _configService.Settings.DisplayControlPort > 0 ? _configService.Settings.DisplayControlPort : 1760;
            ActiveControlPort = port;
            LastBindError = null;
            _cts = new CancellationTokenSource();

            try
            {
                _udpSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                _udpSocket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _udpSocket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);
                _udpSocket.Bind(new IPEndPoint(IPAddress.Any, port));
                IsUdpBound = true;
                _udpLoop = Task.Run(() => UdpReceiveLoopAsync(_cts.Token));
                _beaconLoop = Task.Run(() => BeaconLoopAsync(_cts.Token));
            }
            catch (Exception ex)
            {
                IsUdpBound = false;
                LastBindError = $"UDP port {port} bind failed: {ex.Message}";
                EventBus.Publish(new LogMessageEvent("WARN", "DISPLAY", LastBindError));
            }

            try
            {
                _tcpListener = new TcpListener(IPAddress.Any, port);
                _tcpListener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _tcpListener.Start();
                IsTcpBound = true;
                _tcpLoop = Task.Run(() => TcpAcceptLoopAsync(_cts.Token));
            }
            catch (Exception ex)
            {
                IsTcpBound = false;
                string err = $"TCP port {port} bind failed: {ex.Message}";
                LastBindError = string.IsNullOrWhiteSpace(LastBindError) ? err : $"{LastBindError} | {err}";
                EventBus.Publish(new LogMessageEvent("WARN", "DISPLAY", err));
            }

            return Task.CompletedTask;
        }

        public async Task StopAsync()
        {
            var cts = _cts;
            _cts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }

            try { _udpSocket?.Close(); _udpSocket?.Dispose(); } catch { }
            _udpSocket = null;
            IsUdpBound = false;

            try { _tcpListener?.Stop(); } catch { }
            _tcpListener = null;
            IsTcpBound = false;

            if (_udpLoop != null) { try { await _udpLoop.ConfigureAwait(false); } catch { } }
            if (_tcpLoop != null) { try { await _tcpLoop.ConfigureAwait(false); } catch { } }
            if (_beaconLoop != null) { try { await _beaconLoop.ConfigureAwait(false); } catch { } }

            cts?.Dispose();
            _readyPeers.Clear();
            DeviceReadinessChanged?.Invoke();
        }

        public IReadOnlyList<DisplayDeviceDto> GetReadyDevices()
        {
            long cutoff = DateTimeOffset.UtcNow.AddSeconds(-15).ToUnixTimeMilliseconds();
            var list = new List<DisplayDeviceDto>();
            foreach (var kv in _readyPeers)
            {
                if (kv.Value.LastSeenUnixMs >= cutoff)
                {
                    list.Add(kv.Value);
                }
                else
                {
                    _readyPeers.TryRemove(kv.Key, out _);
                }
            }
            return list;
        }

        public Task<DisplaySessionEndpoints> OpenSessionChannelsAsync(DisplayDeviceDto device, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(device.IpAddress))
            {
                throw new InvalidOperationException("No LAN IP address known for this device.");
            }

            return Task.FromResult(new DisplaySessionEndpoints
            {
                TransportId = TransportId,
                ControlHost = device.IpAddress,
                ControlPort = device.ControlPort > 0 ? device.ControlPort : ActiveControlPort,
                ListenForMedia = true
            });
        }

        public void BroadcastPresenceNow()
        {
            if (_disposed || !IsRunning) return;
            try
            {
                string fp;
                try { fp = _certificateService.CertificateSha256Fingerprint; }
                catch { return; }

                var beacon = new DisplayLanBeacon
                {
                    Protocol = DisplayMessageTypes.ProtocolVersion,
                    Role = "pc",
                    DeviceId = _configService.Settings.DeviceId,
                    DeviceName = _configService.Settings.DeviceName,
                    DeviceModel = Environment.MachineName,
                    ControlPort = ActiveControlPort,
                    CertFingerprint = DisplayTrustStore.NormalizeFingerprint(fp),
                    Ready = true
                };

                byte[] payload = JsonSerializer.SerializeToUtf8Bytes(beacon, ConnectJsonContext.Default.DisplayLanBeacon);
                var interfaces = GetPreferredPhysicalInterfaces();
                foreach (var (localIp, broadcastIp) in interfaces)
                {
                    if (_udpSocket != null && broadcastIp != null)
                    {
                        try { _udpSocket.SendTo(payload, new IPEndPoint(broadcastIp, ActiveControlPort)); } catch { }
                    }
                    try
                    {
                        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                        sender.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                        sender.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);
                        sender.Bind(new IPEndPoint(localIp, 0));
                        sender.SendTo(payload, new IPEndPoint(IPAddress.Broadcast, ActiveControlPort));
                        if (broadcastIp != null)
                        {
                            sender.SendTo(payload, new IPEndPoint(broadcastIp, ActiveControlPort));
                        }
                    }
                    catch { }
                }

                if (_udpSocket != null)
                {
                    try { _udpSocket.SendTo(payload, new IPEndPoint(IPAddress.Broadcast, ActiveControlPort)); } catch { }
                }

                // Also probe known paired IPs directly in case broadcast is blocked by router AP isolation
                foreach (var d in _trustStore.GetDevices())
                {
                    if (!string.IsNullOrWhiteSpace(d.LastKnownIp) && IPAddress.TryParse(d.LastKnownIp, out var ip) && !IPAddress.IsLoopback(ip))
                    {
                        try
                        {
                            _udpSocket?.SendTo(payload, new IPEndPoint(ip, d.ControlPort > 0 ? d.ControlPort : ActiveControlPort));
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        public static List<(IPAddress LocalIp, IPAddress? BroadcastIp)> GetPreferredPhysicalInterfaces()
        {
            var all = UdpDiscoveryService.GetLocalIPv4Interfaces(excludeVirtual: false);
            var physical = all.FindAll(i => !i.IsVirtual);
            var chosen = physical.Count > 0 ? physical : all;
            return chosen.Select(i => (i.Address, i.BroadcastAddress)).ToList();
        }

        public static string GetPrimaryLanIpAddress()
        {
            var list = GetPreferredPhysicalInterfaces();
            return list.Count > 0 ? list[0].LocalIp.ToString() : "127.0.0.1";
        }

        private async Task UdpReceiveLoopAsync(CancellationToken ct)
        {
            byte[] buffer = new byte[4096];
            while (!ct.IsCancellationRequested && _udpSocket != null)
            {
                try
                {
                    var result = await _udpSocket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false);
                    if (result.ReceivedBytes <= 0) continue;

                    var beacon = JsonSerializer.Deserialize(buffer.AsSpan(0, result.ReceivedBytes), ConnectJsonContext.Default.DisplayLanBeacon);
                    if (beacon == null || !string.Equals(beacon.Protocol, DisplayMessageTypes.ProtocolVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (!string.Equals(beacon.Role, "android", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // Strictly honor paired display_devices.dat identities for LAN readiness
                    if (!_trustStore.IsFingerprintTrusted(beacon.CertFingerprint, out var trusted) || trusted == null)
                    {
                        continue;
                    }

                    var ep = (IPEndPoint)result.RemoteEndPoint;
                    string ipStr = (ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address).ToString();

                    bool changed = false;
                    if (beacon.Ready)
                    {
                        bool existed = _readyPeers.ContainsKey(trusted.DeviceId);
                        _readyPeers[trusted.DeviceId] = new DisplayDeviceDto
                        {
                            DeviceId = trusted.DeviceId,
                            DeviceName = string.IsNullOrWhiteSpace(beacon.DeviceName) ? trusted.DeviceName : beacon.DeviceName,
                            DeviceModel = string.IsNullOrWhiteSpace(beacon.DeviceModel) ? trusted.DeviceModel : beacon.DeviceModel,
                            IpAddress = ipStr,
                            ControlPort = beacon.ControlPort > 0 ? beacon.ControlPort : ActiveControlPort,
                            IsPaired = true,
                            IsLanReady = true,
                            PreferredTransport = trusted.PreferredTransport,
                            AutoLaunchOnUsb = trusted.AutoLaunchOnUsb,
                            LastSeenUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        };
                        _trustStore.TouchLastSeen(trusted.DeviceId, ip: ipStr, controlPort: beacon.ControlPort > 0 ? beacon.ControlPort : ActiveControlPort);
                        changed = !existed;
                    }
                    else
                    {
                        changed = _readyPeers.TryRemove(trusted.DeviceId, out _);
                    }

                    if (changed) DeviceReadinessChanged?.Invoke();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch { }
            }
        }

        private async Task BeaconLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    BroadcastPresenceNow();
                    // Prune stale LAN peers
                    long cutoff = DateTimeOffset.UtcNow.AddSeconds(-15).ToUnixTimeMilliseconds();
                    bool removed = false;
                    foreach (var kv in _readyPeers)
                    {
                        if (kv.Value.LastSeenUnixMs < cutoff && _readyPeers.TryRemove(kv.Key, out _))
                        {
                            removed = true;
                        }
                    }
                    if (removed) DeviceReadinessChanged?.Invoke();

                    await Task.Delay(3000, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch { }
            }
        }

        private async Task TcpAcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _tcpListener != null)
            {
                try
                {
                    var client = await _tcpListener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    var remoteEp = client.Client.RemoteEndPoint as IPEndPoint;
                    string ipStr = remoteEp != null
                        ? (remoteEp.Address.IsIPv4MappedToIPv6 ? remoteEp.Address.MapToIPv4() : remoteEp.Address).ToString()
                        : "0.0.0.0";

                    IncomingConnectionReceived?.Invoke(new IncomingDisplayConnectionEventArgs
                    {
                        TransportId = TransportId,
                        Client = client,
                        RemoteIp = ipStr
                    });
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts?.Cancel(); } catch { }
            try { _udpSocket?.Dispose(); } catch { }
            try { _tcpListener?.Stop(); } catch { }
            try { _cts?.Dispose(); } catch { }
        }
    }
}
