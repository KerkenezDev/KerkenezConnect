using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Pairing;
using KerkenezConnect.Services;

namespace KerkenezConnect.Network
{
    public class UdpDiscoveryService : IDisposable
    {
        private readonly ConfigService _configService;
        private readonly PairingManager? _pairingManager;
        private Socket? _udpSocket;
        private CancellationTokenSource? _cts;
        private Task? _listenTask;
        private Task? _broadcastTimerTask;
        private byte[]? _cachedIdentityBytes;
        private bool _disposed;

        private static readonly object _interfaceCacheLock = new();
        private static List<(IPAddress LocalIp, IPAddress? BroadcastIp)>? _cachedInterfaces;
        private static HashSet<IPAddress>? _cachedLocalIpSet;
        private static long _interfaceCacheTick;

        public event Action<IdentityBody, IPEndPoint>? RemoteIdentityDiscovered;
        public event Action? BroadcastCompleted;

        public Func<IPAddress, bool>? HasActiveSessionForIp { get; set; }
        public Func<IPAddress, int, bool>? HasActiveSessionForEndpoint { get; set; }
        public Func<bool>? AreAllKnownDevicesConnected { get; set; }

        public UdpDiscoveryService(ConfigService configService, PairingManager? pairingManager = null)
        {
            _configService = configService;
            _pairingManager = pairingManager;
            _configService.SettingsChanged += OnSettingsChanged;
            if (!DaemonIpcService.IsUiSubprocess)
            {
                NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            }
        }

        private void OnSettingsChanged()
        {
            _cachedIdentityBytes = null;
        }

        private byte[] GetSerializedIdentityBytes()
        {
            var cached = _cachedIdentityBytes;
            if (cached != null) return cached;

            var identityPacket = CreateLocalIdentityPacket();
            string json = JsonSerializer.Serialize(identityPacket, ConnectJsonContext.Default.NetworkPacketIdentityBody) + "\n";
            cached = Encoding.UTF8.GetBytes(json);
            _cachedIdentityBytes = cached;
            return cached;
        }

        public void Start()
        {
            if (_udpSocket != null) return;

            _cts = new CancellationTokenSource();

            try
            {
                _udpSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                _udpSocket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _udpSocket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);
                _udpSocket.Bind(new IPEndPoint(IPAddress.Any, _configService.Settings.UdpPort));

                _listenTask = Task.Run(() => ListenLoopAsync(_cts.Token));
                _broadcastTimerTask = Task.Run(() => BroadcastLoopAsync(_cts.Token));

                EventBus.Publish(new LogMessageEvent("INFO", "UDP", $"[*] Discovery listening on 0.0.0.0:{_configService.Settings.UdpPort}"));
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("ERROR", "UDP", $"[!] Failed to bind UDP port {_configService.Settings.UdpPort}: {ex.Message}"));
            }
        }

        public void BroadcastIdentity()
        {
            if (DaemonIpcService.IsUiSubprocess)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "broadcast" });
                return;
            }

            try
            {
                if (_disposed) return;

                byte[] bytes = GetSerializedIdentityBytes();
                int port = _configService.Settings.UdpPort;

                // Send through each physical active IPv4 interface directly
                var activeInterfaces = GetActiveLocalIPv4Addresses();
                foreach (var (localIp, subnetBroadcast) in activeInterfaces)
                {
                    try
                    {
                        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                        sender.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                        sender.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);
                        sender.Bind(new IPEndPoint(localIp, 0));

                        // 1. Universal Broadcast on this interface
                        sender.SendTo(bytes, new IPEndPoint(IPAddress.Broadcast, port));

                        // 2. Subnet Directed Broadcast on this interface
                        if (subnetBroadcast != null)
                        {
                            sender.SendTo(bytes, new IPEndPoint(subnetBroadcast, port));
                        }

                        // 3. Direct packet to active LAN neighbors in ARP table (bypasses Wi-Fi AP isolation)
                        var neighbors = GetSubnetNeighbors(localIp);
                        foreach (var neighbor in neighbors)
                        {
                            if (HasActiveSessionForIp != null && HasActiveSessionForIp(neighbor)) continue;
                            try
                            {
                                sender.SendTo(bytes, new IPEndPoint(neighbor, port));
                            }
                            catch { }
                        }

                        // 4. Direct packets to configured CustomDevices (KDE Connect customDevices parity)
                        if (_configService.Settings.CustomDevices != null)
                        {
                            foreach (var customStr in _configService.Settings.CustomDevices)
                            {
                                if (ConfigService.TryParseCustomEndpoint(customStr, port, out var customIp, out int customPort) &&
                                    !IsLocalEndpoint(customIp) &&
                                    !(HasActiveSessionForEndpoint?.Invoke(customIp, customPort) ?? HasActiveSessionForIp?.Invoke(customIp) ?? false))
                                {
                                    try
                                    {
                                        sender.SendTo(bytes, new IPEndPoint(customIp, customPort));
                                        if (customPort != port)
                                        {
                                            sender.SendTo(bytes, new IPEndPoint(customIp, port));
                                        }
                                    }
                                    catch { }
                                }
                            }
                        }

                        // 5. Direct packets to known paired/remembered devices' LastKnownIp
                        if (_pairingManager != null)
                        {
                            foreach (var dev in _pairingManager.GetAllDevices())
                            {
                                if (!string.IsNullOrWhiteSpace(dev.LastKnownIp) &&
                                    IPAddress.TryParse(dev.LastKnownIp, out var knownIp) &&
                                    !IsLocalEndpoint(knownIp))
                                {
                                    int knownPort = dev.LastKnownTcpPort > 0 ? dev.LastKnownTcpPort : port;
                                    bool active = HasActiveSessionForEndpoint?.Invoke(knownIp, knownPort) ?? HasActiveSessionForIp?.Invoke(knownIp) ?? false;
                                    if (!active)
                                    {
                                        try
                                        {
                                            sender.SendTo(bytes, new IPEndPoint(knownIp, knownPort));
                                            if (knownPort != port)
                                            {
                                                sender.SendTo(bytes, new IPEndPoint(knownIp, port));
                                            }
                                        }
                                        catch { }
                                    }
                                }
                            }
                        }

                        EventBus.Publish(new LogMessageEvent("DEBUG", "UDP", $"[*] Broadcasted identity via {localIp} -> {subnetBroadcast}:{port} (reached {neighbors.Count} LAN neighbors)"));
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[UDP] Broadcast via {localIp} error: {ex.Message}");
                    }
                }

                BroadcastCompleted?.Invoke();
                NativeMethods.EmptyWorkingSetOnly();
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("ERROR", "UDP", $"[!] Broadcast error: {ex.Message}"));
            }
        }

        public void SendIdentityToIp(IPAddress targetIp, int port = 1716)
        {
            if (DaemonIpcService.IsUiSubprocess)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand
                {
                    Command = "connect_ip",
                    TargetIp = targetIp.ToString(),
                    TargetPort = port > 0 ? port : 1716
                });
                return;
            }

            try
            {
                byte[] bytes = GetSerializedIdentityBytes();

                using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sender.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);
                sender.SendTo(bytes, new IPEndPoint(targetIp, port));

                EventBus.Publish(new LogMessageEvent("INFO", "UDP", $"[✓] Sent direct discovery packet to {targetIp}:{port}"));
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("ERROR", "UDP", $"[!] Failed sending direct packet to {targetIp}: {ex.Message}"));
            }
        }

        public void SendDirectIdentitySilently(IPAddress targetIp, int port = 1716)
        {
            if (DaemonIpcService.IsUiSubprocess || _disposed) return;

            try
            {
                byte[] bytes = GetSerializedIdentityBytes();
                int targetPort = port > 0 ? port : 1716;

                using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sender.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);
                sender.SendTo(bytes, new IPEndPoint(targetIp, targetPort));

                EventBus.Publish(new LogMessageEvent("DEBUG", "UDP", $"[*] Sent targeted discovery probe to {targetIp}:{targetPort}"));
            }
            catch { }
        }

        private async Task BroadcastLoopAsync(CancellationToken ct)
        {
            // Initial discovery broadcast on startup
            BroadcastIdentity();
            await Task.Delay(1500, ct);
            if (!ct.IsCancellationRequested && (AreAllKnownDevicesConnected == null || !AreAllKnownDevicesConnected()))
            {
                BroadcastIdentity();
            }

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    int intervalSeconds = Math.Max(15, _configService.Settings.DiscoveryIntervalSeconds);
                    await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), ct);

                    // Do not broadcast UDP if all known paired/custom devices already have active mTLS sessions.
                    // Broadcasting UDP while connected causes Android KDE Connect and LAN peers to tear down and re-handshake TLS!
                    if (AreAllKnownDevicesConnected != null &&
                        AreAllKnownDevicesConnected())
                    {
                        continue;
                    }

                    BroadcastIdentity();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[UDP] Broadcast loop error: {ex.Message}");
                }
            }
        }

        private async Task ListenLoopAsync(CancellationToken ct)
        {
            byte[] buffer = new byte[2048];

            while (!ct.IsCancellationRequested && _udpSocket != null)
            {
                try
                {
                    var result = await _udpSocket.ReceiveFromAsync(
                        new ArraySegment<byte>(buffer),
                        SocketFlags.None,
                        new IPEndPoint(IPAddress.Any, 0));

                    if (result.ReceivedBytes > 0 && result.RemoteEndPoint is IPEndPoint remoteEndPoint)
                    {
                        ProcessReceivedPacket(buffer.AsMemory(0, result.ReceivedBytes), remoteEndPoint);
                    }
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        System.Diagnostics.Debug.WriteLine($"[UDP] Listen error: {ex.Message}");
                    }
                }
            }
        }

        private void ProcessReceivedPacket(ReadOnlyMemory<byte> data, IPEndPoint remoteEndPoint)
        {
            try
            {
                // Drop self-broadcast / loopback packets immediately before allocating or parsing JSON
                if (IsLocalEndpoint(remoteEndPoint.Address))
                {
                    return;
                }

                var span = data.Span;
                int len = span.Length;
                while (len > 0 && (span[len - 1] == (byte)'\n' || span[len - 1] == (byte)'\r' || span[len - 1] == (byte)' '))
                {
                    len--;
                }

                if (len == 0) return;
                data = data.Slice(0, len);

                // Robust JsonDocument parsing (avoids strict deserializer crashes on string IDs or unexpected fields)
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;

                if (!root.TryGetProperty("type", out var typeProp) || typeProp.GetString() != "kdeconnect.identity")
                {
                    return;
                }

                if (!root.TryGetProperty("body", out var body))
                {
                    return;
                }

                string deviceId = body.TryGetProperty("deviceId", out var did) ? did.GetString() ?? "" : "";
                if (string.IsNullOrEmpty(deviceId)) return;

                // Ignore self-broadcasts
                if (string.Equals(deviceId, _configService.Settings.DeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                string deviceName = body.TryGetProperty("deviceName", out var dn) ? dn.GetString() ?? "KDE Device" : "KDE Device";
                string deviceType = body.TryGetProperty("deviceType", out var dt) ? dt.GetString() ?? "phone" : "phone";

                // Reject if device name matches this PC
                string cleanName = deviceName.Trim().Replace("'", "");
                string cleanLocal = (_configService.Settings.DeviceName ?? "").Trim().Replace("'", "");
                if (!string.IsNullOrEmpty(cleanLocal) && string.Equals(cleanName, cleanLocal, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                if (!string.IsNullOrEmpty(Environment.MachineName) && string.Equals(cleanName, Environment.MachineName.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                
                int tcpPort = 1716;
                if (body.TryGetProperty("tcpPort", out var tp))
                {
                    if (tp.ValueKind == JsonValueKind.Number && tp.TryGetInt32(out int p)) tcpPort = p;
                    else if (tp.ValueKind == JsonValueKind.String && int.TryParse(tp.GetString(), out int p2)) tcpPort = p2;
                }
                else if (root.TryGetProperty("tcpPort", out var tpRoot))
                {
                    if (tpRoot.ValueKind == JsonValueKind.Number && tpRoot.TryGetInt32(out int p)) tcpPort = p;
                    else if (tpRoot.ValueKind == JsonValueKind.String && int.TryParse(tpRoot.GetString(), out int p2)) tcpPort = p2;
                }

                int protocolVersion = 7;
                if (body.TryGetProperty("protocolVersion", out var pv))
                {
                    if (pv.ValueKind == JsonValueKind.Number && pv.TryGetInt32(out int v)) protocolVersion = v;
                    else if (pv.ValueKind == JsonValueKind.String && int.TryParse(pv.GetString(), out int v2)) protocolVersion = v2;
                }

                var inCaps = new List<string>();
                if (body.TryGetProperty("incomingCapabilities", out var inc) && inc.ValueKind == JsonValueKind.Array)
                {
                    foreach (var elem in inc.EnumerateArray())
                    {
                        if (elem.GetString() is string s) inCaps.Add(s);
                    }
                }

                var outCaps = new List<string>();
                if (body.TryGetProperty("outgoingCapabilities", out var outc) && outc.ValueKind == JsonValueKind.Array)
                {
                    foreach (var elem in outc.EnumerateArray())
                    {
                        if (elem.GetString() is string s) outCaps.Add(s);
                    }
                }

                var identity = new IdentityBody
                {
                    DeviceId = deviceId,
                    DeviceName = deviceName,
                    DeviceType = deviceType,
                    ProtocolVersion = protocolVersion,
                    TcpPort = tcpPort,
                    IncomingCapabilities = inCaps,
                    OutgoingCapabilities = outCaps
                };

                EventBus.Publish(new LogMessageEvent("INFO", "UDP", $"[✓] Discovered '{deviceName}' ({deviceType}) at {remoteEndPoint.Address}:{tcpPort}"));

                EventBus.Publish(new DeviceDiscoveredEvent(
                    deviceId,
                    deviceName,
                    deviceType,
                    remoteEndPoint.Address.ToString(),
                    tcpPort));

                RemoteIdentityDiscovered?.Invoke(identity, remoteEndPoint);
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("DEBUG", "UDP", $"[!] UDP packet parse exception from {remoteEndPoint}: {ex.Message}"));
            }
        }

        public NetworkPacket<IdentityBody> CreateLocalIdentityPacket()
        {
            return new NetworkPacket<IdentityBody>
            {
                Id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Type = "kdeconnect.identity",
                Body = new IdentityBody
                {
                    DeviceId = _configService.Settings.DeviceId,
                    DeviceName = _configService.Settings.DeviceName,
                    DeviceType = _configService.Settings.DeviceType,
                    ProtocolVersion = 8,
                    TcpPort = _configService.Settings.TcpPort,
                    IncomingCapabilities = IdentityBody.DefaultIncomingCapabilities,
                    OutgoingCapabilities = IdentityBody.DefaultOutgoingCapabilities
                }
            };
        }

        private static void InvalidateInterfaceCache()
        {
            lock (_interfaceCacheLock)
            {
                _cachedInterfaces = null;
                _cachedLocalIpSet = null;
                _interfaceCacheTick = 0;
            }
        }

        public sealed record LocalIPv4InterfaceInfo(
            IPAddress Address,
            IPAddress? BroadcastAddress,
            int InterfaceIndex,
            bool HasGateway,
            bool IsVirtual);

        private static readonly string[] VirtualInterfaceTokens =
        {
            "vethernet",
            "hyper-v",
            "wsl",
            "docker",
            "podman",
            "vmware",
            "virtualbox",
            "vbox",
            "wireguard",
            "tailscale",
            "zerotier",
            "tap-windows",
            "wintun",
            "nordlynx",
            "openvpn",
            "cisco anyconnect",
            "fortinet",
            "radmin",
            "hamachi",
            "npcap"
        };

        internal static bool IsVirtualOrVpnInterface(NetworkInterface ni)
        {
            return IsVirtualOrVpnInterface(ni.Name, ni.Description, ni.NetworkInterfaceType);
        }

        internal static bool IsVirtualOrVpnInterface(string name, string description, NetworkInterfaceType type)
        {
            if (type == NetworkInterfaceType.Loopback || type == NetworkInterfaceType.Tunnel)
            {
                return true;
            }

            string combined = $"{name} {description}".ToLowerInvariant();
            for (int i = 0; i < VirtualInterfaceTokens.Length; i++)
            {
                if (combined.Contains(VirtualInterfaceTokens[i], StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        public static List<LocalIPv4InterfaceInfo> GetLocalIPv4Interfaces(bool excludeVirtual = true)
        {
            var all = new List<LocalIPv4InterfaceInfo>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    bool isVirtual = IsVirtualOrVpnInterface(ni);
                    var ipProps = ni.GetIPProperties();
                    int ifIndex = 0;
                    try { ifIndex = ipProps.GetIPv4Properties()?.Index ?? 0; } catch { }

                    bool hasGateway = false;
                    foreach (var gw in ipProps.GatewayAddresses)
                    {
                        if (gw.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !gw.Address.Equals(IPAddress.Any))
                        {
                            hasGateway = true;
                            break;
                        }
                    }

                    foreach (var u in ipProps.UnicastAddresses)
                    {
                        if (u.Address.AddressFamily != AddressFamily.InterNetwork) continue;

                        byte[] ipBytes = u.Address.GetAddressBytes();
                        // Exclude APIPA (169.254.x.x) and Loopback (127.x.x.x)
                        if ((ipBytes[0] == 169 && ipBytes[1] == 254) || ipBytes[0] == 127) continue;

                        IPAddress? broadcast = null;
                        if (u.IPv4Mask != null)
                        {
                            byte[] maskBytes = u.IPv4Mask.GetAddressBytes();
                            byte[] broadcastBytes = new byte[4];
                            for (int i = 0; i < 4; i++)
                            {
                                broadcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
                            }
                            broadcast = new IPAddress(broadcastBytes);
                        }

                        all.Add(new LocalIPv4InterfaceInfo(u.Address, broadcast, ifIndex, hasGateway, isVirtual));
                    }
                }
            }
            catch { }

            List<LocalIPv4InterfaceInfo> selected;
            if (excludeVirtual)
            {
                var physical = all.FindAll(i => !i.IsVirtual);
                selected = physical.Count > 0 ? physical : all;
            }
            else
            {
                selected = all;
            }

            selected.Sort((a, b) =>
            {
                int gwCmp = b.HasGateway.CompareTo(a.HasGateway);
                if (gwCmp != 0) return gwCmp;
                return a.IsVirtual.CompareTo(b.IsVirtual);
            });

            return selected;
        }

        private static void EnsureInterfaceCache()
        {
            long now = Environment.TickCount64;
            if (_cachedInterfaces != null && _cachedLocalIpSet != null && (now - _interfaceCacheTick) < 60_000)
            {
                return;
            }

            lock (_interfaceCacheLock)
            {
                if (_cachedInterfaces != null && _cachedLocalIpSet != null && (now - _interfaceCacheTick) < 60_000)
                {
                    return;
                }

                var results = new List<(IPAddress LocalIp, IPAddress? BroadcastIp)>();
                var ipSet = new HashSet<IPAddress>();

                var allInterfaces = GetLocalIPv4Interfaces(excludeVirtual: false);
                foreach (var info in allInterfaces)
                {
                    ipSet.Add(info.Address);
                }

                var preferredInterfaces = allInterfaces.FindAll(i => !i.IsVirtual);
                foreach (var info in (preferredInterfaces.Count > 0 ? preferredInterfaces : allInterfaces))
                {
                    results.Add((info.Address, info.BroadcastAddress));
                }

                _cachedInterfaces = results;
                _cachedLocalIpSet = ipSet;
                _interfaceCacheTick = now;
            }
        }

        public static bool IsLocalEndpoint(IPAddress address)
        {
            if (IPAddress.IsLoopback(address)) return true;
            try
            {
                EnsureInterfaceCache();
                var set = _cachedLocalIpSet;
                if (set != null && set.Contains(address)) return true;
            }
            catch { }
            return false;
        }

        public static List<(IPAddress LocalIp, IPAddress? BroadcastIp)> GetActiveLocalIPv4Addresses()
        {
            EnsureInterfaceCache();
            return _cachedInterfaces ?? new List<(IPAddress LocalIp, IPAddress? BroadcastIp)>();
        }

        public static List<IPAddress> GetSubnetNeighbors(IPAddress localIp)
        {
            var neighbors = new List<IPAddress>();
            try
            {
                int bytesNeeded = 0;
                NativeMethods.GetIpNetTable(IntPtr.Zero, ref bytesNeeded, false);
                if (bytesNeeded > 0)
                {
                    IntPtr buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(bytesNeeded);
                    try
                    {
                        if (NativeMethods.GetIpNetTable(buffer, ref bytesNeeded, false) == 0)
                        {
                            int entries = System.Runtime.InteropServices.Marshal.ReadInt32(buffer);
                            IntPtr current = IntPtr.Add(buffer, 4);
                            const int structSize = 24;

                            byte[] localBytes = localIp.GetAddressBytes();
                            uint localPrefix = (uint)(localBytes[0] | (localBytes[1] << 8) | (localBytes[2] << 16));
                            uint localHost = localBytes[3];

                            for (int i = 0; i < entries; i++)
                            {
                                uint ipUint = (uint)System.Runtime.InteropServices.Marshal.ReadInt32(current, 4);
                                uint prefix = ipUint & 0x00FFFFFFu;
                                uint host = (ipUint >> 24) & 0xFFu;

                                // Check if in same /24 subnet and not self and not router .1 or broadcast .255
                                if (prefix == localPrefix &&
                                    host != localHost &&
                                    host != 1 &&
                                    host != 255 &&
                                    host != 0)
                                {
                                    neighbors.Add(new IPAddress(ipUint));
                                }

                                current = IntPtr.Add(current, structSize);
                            }
                        }
                    }
                    finally
                    {
                        System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
                    }
                }
            }
            catch { }
            return neighbors;
        }

        private void OnNetworkAddressChanged(object? sender, EventArgs e)
        {
            InvalidateInterfaceCache();
            BroadcastIdentity();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _configService.SettingsChanged -= OnSettingsChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            _cts?.Cancel();

            try
            {
                _udpSocket?.Close();
                _udpSocket?.Dispose();
            }
            catch { }

            _cts?.Dispose();
        }
    }
}
