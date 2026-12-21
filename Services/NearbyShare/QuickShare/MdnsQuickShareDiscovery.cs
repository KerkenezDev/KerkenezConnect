using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Network;

namespace KerkenezConnect.Services.NearbyShare.QuickShare
{
    /// <summary>
    /// Clean-room zero-dependency mDNS/DNS-SD advertiser & browser for Google Quick Share
    /// (_FC9F5ED42C8A._tcp.local on 224.0.0.251:5353), strictly derived from Apache-2.0
    /// google/nearby specifications.
    /// </summary>
    internal sealed class MdnsQuickShareDiscovery : IDisposable
    {
        public const string MulticastGroupAddress = "224.0.0.251";
        public const int MdnsPort = 5353;
        public const string ServiceType = "_FC9F5ED42C8A._tcp.local";
        private const byte PcpClusterByte = 0x23;
        private static readonly byte[] ServiceIdHash = { 0xFC, 0x9F, 0x5E };
        private static readonly IPAddress MulticastGroupIp = IPAddress.Parse(MulticastGroupAddress);
        private static readonly TimeSpan PeerExpiry = TimeSpan.FromSeconds(30);

        private const ushort DnsTypeA = 1;
        private const ushort DnsTypePtr = 12;
        private const ushort DnsTypeTxt = 16;
        private const ushort DnsTypeSrv = 33;
        private const ushort DnsClassIn = 1;
        private const ushort DnsClassInFlush = 0x8001;

        internal sealed record EndpointInfo(int Version, bool HasDeviceName, int DeviceTypeCode, byte[] Salt, byte[] EncryptedKeyHash, string? DeviceName);

        internal sealed class ParsedDnsPacket
        {
            public bool IsResponse { get; set; }
            public List<(string Name, ushort Type)> Questions { get; } = new();
            public List<(string Name, string Target, uint Ttl)> PtrRecords { get; } = new();
            public List<(string Name, ushort Port, string Target, uint Ttl)> SrvRecords { get; } = new();
            public List<(string Name, Dictionary<string, string> Entries, uint Ttl)> TxtRecords { get; } = new();
            public List<(string Name, IPAddress Address, uint Ttl)> ARecords { get; } = new();
        }

        private sealed class CachedInstance
        {
            public required string EndpointId { get; init; }
            public string? HostName { get; set; }
            public int Port { get; set; }
            public EndpointInfo? Info { get; set; }
            public IPAddress? TxtIpv4 { get; set; }
            public DateTimeOffset LastSeenUtc { get; set; }
            public DateTimeOffset LastFollowUpQueryUtc { get; set; }
        }

        private readonly Func<string> _getDeviceName;
        private readonly Func<string> _getDeviceType;
        private readonly Func<int> _getActivePort;
        private readonly Func<string, string?>? _resolveKnownDeviceNameByIp;
        private readonly ConcurrentDictionary<string, NearbyPeerDto> _peers = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, CachedInstance> _instanceCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, (IPAddress Address, DateTimeOffset LastSeenUtc)> _hostIpCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(Socket Socket, IPAddress LocalIp)> _nicSockets = new();

        private string _endpointId = "K001";
        private byte[] _localEndpointInfo = Array.Empty<byte>();
        private string _lastLocalDeviceName = string.Empty;
        private string _lastLocalDeviceType = string.Empty;
        private string _instanceName = string.Empty;
        private string _hostName = string.Empty;
        private bool _enableMdns;
        private CancellationTokenSource? _cts;
        private readonly List<Task> _tasks = new();
        private bool _disposed;

        public string EndpointId => _endpointId;
        public byte[] LocalEndpointInfo => _localEndpointInfo;
        public event Action? PeersChanged;

        public MdnsQuickShareDiscovery(
            Func<string> getDeviceName,
            Func<string> getDeviceType,
            Func<int> getActivePort,
            Func<string, string?>? resolveKnownDeviceNameByIp = null)
        {
            _getDeviceName = getDeviceName;
            _getDeviceType = getDeviceType;
            _getActivePort = getActivePort;
            _resolveKnownDeviceNameByIp = resolveKnownDeviceNameByIp;
            RegenerateIdentity();
        }

        public void RegenerateIdentity()
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
            Span<char> chars = stackalloc char[4];
            for (int i = 0; i < 4; i++)
            {
                chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
            }
            _endpointId = new string(chars);
            _instanceName = EncodeInstanceName(_endpointId);
            _hostName = $"kc-{_endpointId.ToLowerInvariant()}.local";
            _lastLocalDeviceName = _getDeviceName() ?? string.Empty;
            _lastLocalDeviceType = _getDeviceType() ?? string.Empty;
            _localEndpointInfo = EncodeEndpointInfo(_lastLocalDeviceName, MapDeviceTypeToCode(_lastLocalDeviceType));
        }

        private void EnsureLocalEndpointInfoFresh()
        {
            string currentName = _getDeviceName() ?? string.Empty;
            string currentType = _getDeviceType() ?? string.Empty;
            if (!string.Equals(currentName, _lastLocalDeviceName, StringComparison.Ordinal) ||
                !string.Equals(currentType, _lastLocalDeviceType, StringComparison.OrdinalIgnoreCase))
            {
                _lastLocalDeviceName = currentName;
                _lastLocalDeviceType = currentType;
                _localEndpointInfo = EncodeEndpointInfo(currentName, MapDeviceTypeToCode(currentType));
            }
        }

        // ==================== Endpoint Info & Instance Name Codecs ====================
        public static string EncodeInstanceName(string endpointId4)
        {
            if (string.IsNullOrEmpty(endpointId4) || endpointId4.Length != 4)
            {
                throw new ArgumentException("Endpoint ID must be exactly 4 ASCII characters.", nameof(endpointId4));
            }

            byte[] raw = new byte[10];
            raw[0] = PcpClusterByte;
            Encoding.ASCII.GetBytes(endpointId4, raw.AsSpan(1, 4));
            raw[5] = ServiceIdHash[0];
            raw[6] = ServiceIdHash[1];
            raw[7] = ServiceIdHash[2];
            raw[8] = 0x00;
            raw[9] = 0x00;

            return ToBase64Url(raw);
        }

        public static bool TryDecodeInstanceName(string instanceLabel, out string endpointId4)
        {
            endpointId4 = string.Empty;
            if (string.IsNullOrWhiteSpace(instanceLabel)) return false;

            if (!TryFromBase64Url(instanceLabel, out byte[] raw) || raw.Length < 8)
            {
                return false;
            }

            if (raw[5] != ServiceIdHash[0] || raw[6] != ServiceIdHash[1] || raw[7] != ServiceIdHash[2])
            {
                return false;
            }

            endpointId4 = Encoding.ASCII.GetString(raw, 1, 4);
            return true;
        }

        public static byte[] EncodeEndpointInfo(string deviceName, int deviceTypeCode)
        {
            string safeName = string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName.Trim();
            byte[] nameBytes = Encoding.UTF8.GetBytes(safeName);
            if (nameBytes.Length > 255)
            {
                Array.Resize(ref nameBytes, 255);
            }

            byte[] salt = RandomNumberGenerator.GetBytes(2);
            byte[] keyHash = RandomNumberGenerator.GetBytes(14);

            // Bit layout from google/nearby/sharing/advertisement.cc:
            //   bits 5-7: version (0)
            //   bit  4:   visibility/no-name flag (0 = has device name)
            //   bits 1-3: device type (1=phone, 2=tablet, 3=laptop/computer)
            //   bit  0:   reserved (0)
            byte firstByte = (byte)((deviceTypeCode & 0x7) << 1);

            byte[] result = new byte[1 + 2 + 14 + 1 + nameBytes.Length];
            result[0] = firstByte;
            salt.CopyTo(result.AsSpan(1, 2));
            keyHash.CopyTo(result.AsSpan(3, 14));
            result[17] = (byte)nameBytes.Length;
            nameBytes.CopyTo(result.AsSpan(18));
            return result;
        }

        public static EndpointInfo? DecodeEndpointInfo(ReadOnlySpan<byte> bytes)
        {
            const int minSize = 1 + 2 + 14;
            if (bytes.Length < minSize) return null;

            byte first = bytes[0];
            int version = (first >> 5) & 0x7;
            if (version > 1) return null;

            bool hasName = ((first >> 4) & 0x1) == 0;
            int deviceTypeCode = (first >> 1) & 0x7;
            byte[] salt = bytes.Slice(1, 2).ToArray();
            byte[] keyHash = bytes.Slice(3, 14).ToArray();

            int offset = minSize;
            string? name = null;
            if (hasName && offset < bytes.Length)
            {
                int nameLen = bytes[offset++];
                if (nameLen > 0)
                {
                    if (bytes.Length - offset < nameLen) return null;
                    name = Encoding.UTF8.GetString(bytes.Slice(offset, nameLen));
                    offset += nameLen;
                }
            }

            // Safely skip any trailing TLV records (vendor ID, capabilities, QR code)
            while (bytes.Length - offset >= 2)
            {
                offset++; // type
                int tlvLen = bytes[offset++];
                if (bytes.Length - offset < tlvLen) break;
                offset += tlvLen;
            }

            return new EndpointInfo(version, hasName, deviceTypeCode, salt, keyHash, name);
        }

        public static string MapDeviceTypeToString(int code) => code switch
        {
            1 => "phone",
            2 => "tablet",
            3 => "laptop",
            _ => "phone"
        };

        public static int MapDeviceTypeToCode(string? deviceType) => (deviceType ?? string.Empty).ToLowerInvariant() switch
        {
            "phone" or "mobile" => 1,
            "tablet" => 2,
            "laptop" or "desktop" => 3,
            _ => 3
        };

        // ==================== DNS-SD Wire Codec ====================
        public static byte[] BuildQueryPacket(string serviceFqdn = ServiceType)
        {
            using var ms = new MemoryStream();
            Span<byte> hdr = stackalloc byte[12];
            hdr.Clear();
            BinaryPrimitives.WriteUInt16BigEndian(hdr.Slice(4, 2), 1); // QDCOUNT = 1
            ms.Write(hdr);

            WriteDnsName(ms, serviceFqdn);
            WriteUInt16BE(ms, DnsTypePtr);
            WriteUInt16BE(ms, DnsClassIn);
            return ms.ToArray();
        }

        public static byte[] BuildInstanceQueryPacket(string fullInstanceName)
        {
            using var ms = new MemoryStream();
            Span<byte> hdr = stackalloc byte[12];
            hdr.Clear();
            BinaryPrimitives.WriteUInt16BigEndian(hdr.Slice(4, 2), 2); // QDCOUNT = 2 (SRV + TXT)
            ms.Write(hdr);

            WriteDnsName(ms, fullInstanceName);
            WriteUInt16BE(ms, DnsTypeSrv);
            WriteUInt16BE(ms, DnsClassIn);

            WriteDnsName(ms, fullInstanceName);
            WriteUInt16BE(ms, DnsTypeTxt);
            WriteUInt16BE(ms, DnsClassIn);
            return ms.ToArray();
        }

        public static byte[] BuildAnnouncementPacket(
            string instanceLabel,
            string hostName,
            ushort port,
            byte[] endpointInfo,
            IReadOnlyList<IPAddress> ipv4Addresses,
            uint ttlSeconds = 120)
        {
            string fullInstance = $"{instanceLabel}.{ServiceType}";
            string txtKv = "n=" + ToBase64Url(endpointInfo);
            byte[] txtBytes = Encoding.ASCII.GetBytes(txtKv);
            if (txtBytes.Length > 255) Array.Resize(ref txtBytes, 255);

            ushort answerCount = (ushort)(3 + ipv4Addresses.Count);

            using var ms = new MemoryStream();
            Span<byte> hdr = stackalloc byte[12];
            hdr.Clear();
            BinaryPrimitives.WriteUInt16BigEndian(hdr.Slice(2, 2), 0x8400); // QR=1, AA=1
            BinaryPrimitives.WriteUInt16BigEndian(hdr.Slice(6, 2), answerCount);
            ms.Write(hdr);

            // PTR: _FC9F5ED42C8A._tcp.local -> <instance>._FC9F5ED42C8A._tcp.local
            WriteDnsName(ms, ServiceType);
            WriteUInt16BE(ms, DnsTypePtr);
            WriteUInt16BE(ms, DnsClassIn);
            WriteUInt32BE(ms, ttlSeconds);
            byte[] ptrData = EncodeDnsNameToBytes(fullInstance);
            WriteUInt16BE(ms, (ushort)ptrData.Length);
            ms.Write(ptrData);

            // SRV: <instance> -> host:port
            WriteDnsName(ms, fullInstance);
            WriteUInt16BE(ms, DnsTypeSrv);
            WriteUInt16BE(ms, DnsClassInFlush);
            WriteUInt32BE(ms, ttlSeconds);
            byte[] hostBytes = EncodeDnsNameToBytes(hostName);
            WriteUInt16BE(ms, (ushort)(6 + hostBytes.Length));
            WriteUInt16BE(ms, 0); // priority
            WriteUInt16BE(ms, 0); // weight
            WriteUInt16BE(ms, port);
            ms.Write(hostBytes);

            // TXT: <instance> -> n=<base64url>
            WriteDnsName(ms, fullInstance);
            WriteUInt16BE(ms, DnsTypeTxt);
            WriteUInt16BE(ms, DnsClassInFlush);
            WriteUInt32BE(ms, ttlSeconds);
            WriteUInt16BE(ms, (ushort)(1 + txtBytes.Length));
            ms.WriteByte((byte)txtBytes.Length);
            ms.Write(txtBytes);

            // A records (physical IPv4 addresses only)
            foreach (var ip in ipv4Addresses)
            {
                if (ip.AddressFamily != AddressFamily.InterNetwork) continue;
                WriteDnsName(ms, hostName);
                WriteUInt16BE(ms, DnsTypeA);
                WriteUInt16BE(ms, DnsClassInFlush);
                WriteUInt32BE(ms, ttlSeconds);
                WriteUInt16BE(ms, 4);
                ms.Write(ip.GetAddressBytes());
            }

            return ms.ToArray();
        }

        public static byte[] BuildGoodbyePacket(string instanceLabel, string hostName, ushort port, byte[] endpointInfo, IReadOnlyList<IPAddress> ipv4Addresses)
        {
            return BuildAnnouncementPacket(instanceLabel, hostName, port, endpointInfo, ipv4Addresses, ttlSeconds: 0);
        }

        public static bool TryParsePacket(ReadOnlySpan<byte> data, out ParsedDnsPacket packet)
        {
            packet = new ParsedDnsPacket();
            if (data.Length < 12) return false;

            ushort flags = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
            ushort qdCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
            ushort anCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(6, 2));
            ushort nsCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(8, 2));
            ushort arCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(10, 2));

            packet.IsResponse = (flags & 0x8000) != 0;
            int offset = 12;

            for (int i = 0; i < qdCount; i++)
            {
                if (!TryReadDnsName(data, ref offset, out string qName)) return false;
                if (offset + 4 > data.Length) return false;
                ushort qType = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
                offset += 4; // qtype + qclass
                packet.Questions.Add((qName, qType));
            }

            int totalRrs = anCount + nsCount + arCount;
            if (totalRrs > 256) return false;

            for (int i = 0; i < totalRrs; i++)
            {
                if (!TryReadDnsName(data, ref offset, out string rrName)) return false;
                if (offset + 10 > data.Length) return false;

                ushort rrType = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
                uint ttl = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset + 4, 4));
                ushort rdLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 8, 2));
                offset += 10;

                if (offset + rdLen > data.Length) return false;
                int rdataStart = offset;

                switch (rrType)
                {
                    case DnsTypePtr:
                        int ptrOff = rdataStart;
                        if (TryReadDnsName(data, ref ptrOff, out string target))
                        {
                            packet.PtrRecords.Add((rrName, target, ttl));
                        }
                        break;

                    case DnsTypeSrv when rdLen >= 7:
                        ushort port = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(rdataStart + 4, 2));
                        int srvOff = rdataStart + 6;
                        if (TryReadDnsName(data, ref srvOff, out string srvTarget))
                        {
                            packet.SrvRecords.Add((rrName, port, srvTarget, ttl));
                        }
                        break;

                    case DnsTypeTxt:
                        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        int txtOff = rdataStart;
                        int txtEnd = rdataStart + rdLen;
                        while (txtOff < txtEnd)
                        {
                            int len = data[txtOff++];
                            if (txtOff + len > txtEnd) break;
                            string kv = Encoding.UTF8.GetString(data.Slice(txtOff, len));
                            txtOff += len;
                            int eq = kv.IndexOf('=');
                            if (eq > 0) entries[kv.Substring(0, eq)] = kv.Substring(eq + 1);
                            else if (kv.Length > 0) entries[kv] = string.Empty;
                        }
                        packet.TxtRecords.Add((rrName, entries, ttl));
                        break;

                    case DnsTypeA when rdLen == 4:
                        var ip = new IPAddress(data.Slice(rdataStart, 4));
                        packet.ARecords.Add((rrName, ip, ttl));
                        break;
                }

                offset += rdLen;
            }

            return true;
        }

        private static bool TryReadDnsName(ReadOnlySpan<byte> data, ref int offset, out string name)
        {
            var labels = new List<string>();
            int cur = offset;
            int jumpCount = 0;
            bool jumped = false;
            int endOffset = offset;

            while (true)
            {
                if (cur >= data.Length)
                {
                    name = string.Empty;
                    return false;
                }

                byte len = data[cur];
                if (len == 0)
                {
                    if (!jumped) endOffset = cur + 1;
                    break;
                }

                if ((len & 0xC0) == 0xC0)
                {
                    if (cur + 1 >= data.Length)
                    {
                        name = string.Empty;
                        return false;
                    }

                    int pointer = ((len & 0x3F) << 8) | data[cur + 1];
                    if (pointer >= data.Length || ++jumpCount > 16)
                    {
                        // Guard against compression pointer loops and out-of-bounds jumps.
                        name = string.Empty;
                        return false;
                    }

                    if (!jumped) endOffset = cur + 2;
                    jumped = true;
                    cur = pointer;
                    continue;
                }

                if ((len & 0xC0) != 0)
                {
                    name = string.Empty;
                    return false;
                }

                cur++;
                if (cur + len > data.Length)
                {
                    name = string.Empty;
                    return false;
                }

                labels.Add(Encoding.UTF8.GetString(data.Slice(cur, len)));
                cur += len;
                if (labels.Count > 64)
                {
                    name = string.Empty;
                    return false;
                }
            }

            offset = endOffset;
            name = string.Join(".", labels);
            return true;
        }

        // ==================== Lifecycle & Network Loop ====================
        public void Start(bool enableMdns)
        {
            CloseSocketsAndReset();
            RegenerateIdentity();
            _enableMdns = enableMdns;
            _cts = new CancellationTokenSource();

            _tasks.Add(Task.Run(() => ExpiryLoopAsync(_cts.Token)));

            if (!enableMdns) return;

            var interfaces = UdpDiscoveryService.GetLocalIPv4Interfaces(excludeVirtual: true);
            foreach (var iface in interfaces)
            {
                try
                {
                    var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    sock.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
                    sock.SetSocketOption(
                        SocketOptionLevel.IP,
                        SocketOptionName.AddMembership,
                        new MulticastOption(MulticastGroupIp, iface.Address));
                    sock.SetSocketOption(
                        SocketOptionLevel.IP,
                        SocketOptionName.MulticastInterface,
                        iface.Address.GetAddressBytes());
                    sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);

                    _nicSockets.Add((sock, iface.Address));
                    _tasks.Add(Task.Run(() => ListenLoopAsync(sock, _cts.Token)));
                }
                catch (SocketException ex)
                {
                    EventBus.Publish(new LogMessageEvent("WARN", "QUICKSHARE", $"mDNS bind skipped on {iface.Address}: {ex.Message}"));
                }
                catch (Exception ex)
                {
                    EventBus.Publish(new LogMessageEvent("DEBUG", "QUICKSHARE", $"mDNS init failed on {iface.Address}: {ex.Message}"));
                }
            }
        }

        public async Task AnnounceAndQueryAsync(CancellationToken ct = default)
        {
            if (!_enableMdns || _nicSockets.Count == 0) return;

            EnsureLocalEndpointInfoFresh();
            var physicalIps = _nicSockets.Select(x => x.LocalIp).Distinct().ToList();
            byte[] announce = BuildAnnouncementPacket(_instanceName, _hostName, (ushort)_getActivePort(), _localEndpointInfo, physicalIps, 120);
            byte[] query = BuildQueryPacket(ServiceType);
            var ep = new IPEndPoint(MulticastGroupIp, MdnsPort);

            foreach (var (sock, _) in _nicSockets.ToArray())
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    await sock.SendToAsync(query, SocketFlags.None, ep, ct).ConfigureAwait(false);
                    await sock.SendToAsync(announce, SocketFlags.None, ep, ct).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        private async Task SendInstanceQueryAsync(string fullInstanceName, CancellationToken ct)
        {
            if (!_enableMdns || _nicSockets.Count == 0) return;
            byte[] query = BuildInstanceQueryPacket(fullInstanceName);
            var ep = new IPEndPoint(MulticastGroupIp, MdnsPort);
            foreach (var (sock, _) in _nicSockets.ToArray())
            {
                if (ct.IsCancellationRequested) break;
                try { await sock.SendToAsync(query, SocketFlags.None, ep, ct).ConfigureAwait(false); } catch { }
            }
        }

        public void UpdatePeerNameByIp(string ipAddress, string knownName)
        {
            if (string.IsNullOrWhiteSpace(ipAddress) || string.IsNullOrWhiteSpace(knownName)) return;
            string cleanName = knownName.Trim();
            bool updated = false;

            foreach (var kvp in _peers)
            {
                var peer = kvp.Value;
                if (!string.Equals(peer.IpAddress, ipAddress, StringComparison.OrdinalIgnoreCase)) continue;
                bool isFallback = string.IsNullOrWhiteSpace(peer.DisplayName) ||
                                  string.Equals(peer.Model, "Name hidden by device", StringComparison.Ordinal) ||
                                  peer.DisplayName.EndsWith($"({peer.PeerId})", StringComparison.OrdinalIgnoreCase);
                if (!isFallback) continue;

                peer.DisplayName = cleanName;
                if (string.Equals(peer.Model, "Name hidden by device", StringComparison.Ordinal))
                {
                    peer.Model = null;
                }
                updated = true;
            }

            if (updated) PeersChanged?.Invoke();
        }

        public void InjectPeer(NearbyPeerDto peer)
        {
            _peers[peer.PeerId] = peer;
            PeersChanged?.Invoke();
        }

        public bool TryGetPeer(string peerId, out NearbyPeerDto? peer) => _peers.TryGetValue(peerId, out peer);

        public IReadOnlyList<NearbyPeerDto> GetPeers() => _peers.Values.OrderByDescending(p => p.LastSeenUnixMs).ToList();

        private async Task ListenLoopAsync(Socket sock, CancellationToken ct)
        {
            byte[] buffer = new byte[4096];
            var remoteEp = new IPEndPoint(IPAddress.Any, 0);

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var result = await sock.ReceiveFromAsync(buffer, SocketFlags.None, remoteEp, ct).ConfigureAwait(false);
                    if (result.ReceivedBytes <= 0 || result.RemoteEndPoint is not IPEndPoint senderEp) continue;

                    if (!TryParsePacket(buffer.AsSpan(0, result.ReceivedBytes), out var pkt)) continue;

                    if (!pkt.IsResponse && pkt.Questions.Any(q =>
                            q.Name.Equals(ServiceType, StringComparison.OrdinalIgnoreCase) &&
                            (q.Type == DnsTypePtr || q.Type == 255)))
                    {
                        _ = SendAnnouncementOnlyAsync(ct);
                    }

                    if (pkt.IsResponse)
                    {
                        ProcessResponsePacket(pkt, senderEp.Address);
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
                catch
                {
                }
            }
        }

        private async Task SendAnnouncementOnlyAsync(CancellationToken ct)
        {
            if (!_enableMdns || _nicSockets.Count == 0) return;
            EnsureLocalEndpointInfoFresh();
            var physicalIps = _nicSockets.Select(x => x.LocalIp).Distinct().ToList();
            byte[] announce = BuildAnnouncementPacket(_instanceName, _hostName, (ushort)_getActivePort(), _localEndpointInfo, physicalIps, 120);
            var ep = new IPEndPoint(MulticastGroupIp, MdnsPort);

            foreach (var (sock, _) in _nicSockets.ToArray())
            {
                if (ct.IsCancellationRequested) break;
                try { await sock.SendToAsync(announce, SocketFlags.None, ep, ct).ConfigureAwait(false); } catch { }
            }
        }

        internal void ProcessResponsePacket(ParsedDnsPacket pkt, IPAddress senderIp)
        {
            var now = DateTimeOffset.UtcNow;
            var changedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var aRec in pkt.ARecords)
            {
                if (string.IsNullOrWhiteSpace(aRec.Name)) continue;
                string hostKey = aRec.Name.TrimEnd('.');
                if (aRec.Ttl == 0)
                {
                    _hostIpCache.TryRemove(hostKey, out _);
                }
                else
                {
                    _hostIpCache[hostKey] = (aRec.Address, now);
                    changedHosts.Add(hostKey);
                }
            }

            var matchedInstances = pkt.PtrRecords
                .Where(p => p.Name.Equals(ServiceType, StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Target)
                .Union(pkt.SrvRecords
                    .Where(s => s.Name.EndsWith("." + ServiceType, StringComparison.OrdinalIgnoreCase))
                    .Select(s => s.Name), StringComparer.OrdinalIgnoreCase)
                .Union(pkt.TxtRecords
                    .Where(t => t.Name.EndsWith("." + ServiceType, StringComparison.OrdinalIgnoreCase))
                    .Select(t => t.Name), StringComparer.OrdinalIgnoreCase)
                .Union(_instanceCache
                    .Where(kv => !string.IsNullOrEmpty(kv.Value.HostName) && changedHosts.Contains(kv.Value.HostName.TrimEnd('.')))
                    .Select(kv => kv.Key), StringComparer.OrdinalIgnoreCase)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            bool anyPeerChanged = false;

            foreach (string fullName in matchedInstances)
            {
                string normalizedFull = fullName.TrimEnd('.');
                int dotIdx = normalizedFull.IndexOf('.');
                if (dotIdx <= 0) continue;
                string label = normalizedFull.Substring(0, dotIdx);

                if (string.Equals(label, _instanceName, StringComparison.Ordinal)) continue;
                if (!TryDecodeInstanceName(label, out string remoteEndpointId)) continue;
                if (string.Equals(remoteEndpointId, _endpointId, StringComparison.Ordinal)) continue;

                bool isGoodbye =
                    pkt.PtrRecords.Any(p => p.Name.Equals(ServiceType, StringComparison.OrdinalIgnoreCase) && p.Target.TrimEnd('.').Equals(normalizedFull, StringComparison.OrdinalIgnoreCase) && p.Ttl == 0) ||
                    pkt.SrvRecords.Any(s => s.Name.TrimEnd('.').Equals(normalizedFull, StringComparison.OrdinalIgnoreCase) && s.Ttl == 0) ||
                    pkt.TxtRecords.Any(t => t.Name.TrimEnd('.').Equals(normalizedFull, StringComparison.OrdinalIgnoreCase) && t.Ttl == 0);

                if (isGoodbye)
                {
                    _instanceCache.TryRemove(normalizedFull, out _);
                    if (_peers.TryRemove(remoteEndpointId, out _)) anyPeerChanged = true;
                    continue;
                }

                var cached = _instanceCache.GetOrAdd(normalizedFull, _ => new CachedInstance { EndpointId = remoteEndpointId });
                cached.LastSeenUtc = now;

                var srv = pkt.SrvRecords.FirstOrDefault(s => s.Name.TrimEnd('.').Equals(normalizedFull, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(srv.Name))
                {
                    if (srv.Port > 0) cached.Port = srv.Port;
                    if (!string.IsNullOrWhiteSpace(srv.Target)) cached.HostName = srv.Target.TrimEnd('.');
                }

                var txt = pkt.TxtRecords.FirstOrDefault(t => t.Name.TrimEnd('.').Equals(normalizedFull, StringComparison.OrdinalIgnoreCase));
                if (txt.Entries != null)
                {
                    if (txt.Entries.TryGetValue("n", out string? nVal) && TryFromBase64Url(nVal, out byte[] infoBytes))
                    {
                        var decoded = DecodeEndpointInfo(infoBytes);
                        if (decoded != null)
                        {
                            cached.Info = decoded;
                        }
                        else
                        {
                            EventBus.Publish(new LogMessageEvent("DEBUG", "QUICKSHARE", $"mDNS n= payload ({infoBytes.Length} bytes) could not be decoded for {remoteEndpointId}."));
                        }
                    }

                    if (txt.Entries.TryGetValue("IPv4", out string? txtIpStr) &&
                        IPAddress.TryParse(txtIpStr.Trim(), out var txtIp) &&
                        txtIp.AddressFamily == AddressFamily.InterNetwork)
                    {
                        cached.TxtIpv4 = txtIp;
                    }
                }

                // Wait for both SRV (real ephemeral port) and TXT (EndpointInfo) before publishing peer.
                if (cached.Port <= 0 || cached.Info == null)
                {
                    if (_enableMdns && _nicSockets.Count > 0 && (now - cached.LastFollowUpQueryUtc) >= TimeSpan.FromSeconds(3))
                    {
                        cached.LastFollowUpQueryUtc = now;
                        _ = SendInstanceQueryAsync(normalizedFull, _cts?.Token ?? CancellationToken.None);
                    }
                    continue;
                }

                IPAddress? resolvedIp = null;
                if (!string.IsNullOrEmpty(cached.HostName))
                {
                    var aRec = pkt.ARecords.FirstOrDefault(a => a.Name.TrimEnd('.').Equals(cached.HostName, StringComparison.OrdinalIgnoreCase) && a.Ttl > 0);
                    if (aRec.Address != null)
                    {
                        resolvedIp = aRec.Address;
                    }
                    else if (_hostIpCache.TryGetValue(cached.HostName, out var cachedHost))
                    {
                        resolvedIp = cachedHost.Address;
                    }
                }
                resolvedIp ??= cached.TxtIpv4;
                resolvedIp ??= senderIp.IsIPv4MappedToIPv6 ? senderIp.MapToIPv4() : senderIp;

                string ipStr = resolvedIp.ToString();
                _peers.TryGetValue(remoteEndpointId, out var existingPeer);
                var (displayName, model) = ResolveDisplayNameAndModel(cached.Info, remoteEndpointId, ipStr, cached.HostName, existingPeer);

                var peer = new NearbyPeerDto
                {
                    PeerId = remoteEndpointId,
                    ProtocolId = "quickshare",
                    DisplayName = displayName,
                    DeviceType = MapDeviceTypeToString(cached.Info.DeviceTypeCode),
                    IpAddress = ipStr,
                    Port = cached.Port,
                    Model = model,
                    LastSeenUnixMs = now.ToUnixTimeMilliseconds(),
                    SupportsFolders = true
                };

                _peers[peer.PeerId] = peer;
                anyPeerChanged = true;
            }

            if (anyPeerChanged) PeersChanged?.Invoke();
        }

        private (string DisplayName, string? Model) ResolveDisplayNameAndModel(
            EndpointInfo info,
            string remoteEndpointId,
            string ipStr,
            string? srvHostName,
            NearbyPeerDto? existingPeer)
        {
            string? cleanHost = CleanSrvHostName(srvHostName);
            string fallbackLabel = $"{GetDeviceTypeDisplayLabel(info.DeviceTypeCode)} ({remoteEndpointId})";

            // 1. Embedded display name from mDNS TXT n= payload
            if (!string.IsNullOrWhiteSpace(info.DeviceName))
            {
                string embedded = info.DeviceName.Trim();
                string? model = (cleanHost != null && !string.Equals(cleanHost, embedded, StringComparison.OrdinalIgnoreCase)) ? cleanHost : null;
                return (embedded, model);
            }

            // 2. Known device name from PairingManager, LocalSend, or previous incoming Quick Share transfer
            string? knownName = null;
            try
            {
                knownName = _resolveKnownDeviceNameByIp?.Invoke(ipStr);
            }
            catch
            {
            }
            if (!string.IsNullOrWhiteSpace(knownName))
            {
                string trimmed = knownName.Trim();
                string? model = (cleanHost != null && !string.Equals(cleanHost, trimmed, StringComparison.OrdinalIgnoreCase)) ? cleanHost : null;
                return (trimmed, model);
            }

            // 3. Meaningful mDNS SRV hostname (e.g. Galaxy-S24-Ultra.local -> Galaxy-S24-Ultra)
            if (!string.IsNullOrWhiteSpace(cleanHost))
            {
                return (cleanHost, null);
            }

            // 4. Preserve a previously resolved real name for the same peer ID and IP
            if (existingPeer != null &&
                string.Equals(existingPeer.IpAddress, ipStr, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(existingPeer.DisplayName) &&
                !string.Equals(existingPeer.Model, "Name hidden by device", StringComparison.Ordinal) &&
                !existingPeer.DisplayName.EndsWith($"({remoteEndpointId})", StringComparison.OrdinalIgnoreCase))
            {
                return (existingPeer.DisplayName, existingPeer.Model);
            }

            // 5. Fallback placeholder with explicit explanation
            return (fallbackLabel, "Name hidden by device");
        }

        private static string GetDeviceTypeDisplayLabel(int deviceTypeCode) => deviceTypeCode switch
        {
            1 => "Phone",
            2 => "Tablet",
            3 => "Laptop",
            _ => "Android"
        };

        private static string? CleanSrvHostName(string? srvHostName)
        {
            if (string.IsNullOrWhiteSpace(srvHostName)) return null;
            string clean = srvHostName.Trim().TrimEnd('.');
            if (clean.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            {
                clean = clean.Substring(0, clean.Length - ".local".Length);
            }
            clean = clean.Trim();
            if (clean.Length == 0) return null;
            if (IPAddress.TryParse(clean, out _)) return null;
            if (string.Equals(clean, "localhost", StringComparison.OrdinalIgnoreCase)) return null;
            if (string.Equals(clean, "android", StringComparison.OrdinalIgnoreCase)) return null;
            if (clean.StartsWith("kc-", StringComparison.OrdinalIgnoreCase)) return null;
            return clean;
        }

        private async Task ExpiryLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    long cutoff = DateTimeOffset.UtcNow.Subtract(PeerExpiry).ToUnixTimeMilliseconds();
                    var cacheCutoff = DateTimeOffset.UtcNow.Subtract(PeerExpiry);
                    bool removed = false;
                    foreach (var kvp in _peers)
                    {
                        if (kvp.Value.LastSeenUnixMs < cutoff && _peers.TryRemove(kvp.Key, out _))
                        {
                            removed = true;
                        }
                    }
                    foreach (var kvp in _instanceCache)
                    {
                        if (kvp.Value.LastSeenUtc < cacheCutoff)
                        {
                            _instanceCache.TryRemove(kvp.Key, out _);
                        }
                    }
                    foreach (var kvp in _hostIpCache)
                    {
                        if (kvp.Value.LastSeenUtc < cacheCutoff)
                        {
                            _hostIpCache.TryRemove(kvp.Key, out _);
                        }
                    }
                    if (removed) PeersChanged?.Invoke();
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

        public async Task StopAsync()
        {
            if (_enableMdns && _nicSockets.Count > 0)
            {
                try
                {
                    var physicalIps = _nicSockets.Select(x => x.LocalIp).Distinct().ToList();
                    byte[] goodbye = BuildGoodbyePacket(_instanceName, _hostName, (ushort)_getActivePort(), _localEndpointInfo, physicalIps);
                    var ep = new IPEndPoint(MulticastGroupIp, MdnsPort);
                    foreach (var (sock, _) in _nicSockets.ToArray())
                    {
                        try { await sock.SendToAsync(goodbye, SocketFlags.None, ep).ConfigureAwait(false); } catch { }
                    }
                }
                catch
                {
                }
            }

            CloseSocketsAndReset();
        }

        private void CloseSocketsAndReset()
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
                try { Task.WhenAll(_tasks).Wait(TimeSpan.FromMilliseconds(300)); } catch { }
                _tasks.Clear();
            }

            cts?.Dispose();
            _instanceCache.Clear();
            _hostIpCache.Clear();
            bool hadPeers = !_peers.IsEmpty;
            _peers.Clear();
            if (hadPeers) PeersChanged?.Invoke();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { StopAsync().Wait(TimeSpan.FromMilliseconds(300)); } catch { }
        }

        // ==================== Helpers ====================
        private static byte[] EncodeDnsNameToBytes(string fqdn)
        {
            using var ms = new MemoryStream();
            WriteDnsName(ms, fqdn);
            return ms.ToArray();
        }

        private static void WriteDnsName(Stream s, string fqdn)
        {
            string trimmed = fqdn.Trim('.');
            if (trimmed.Length > 0)
            {
                foreach (string label in trimmed.Split('.'))
                {
                    byte[] lb = Encoding.UTF8.GetBytes(label);
                    if (lb.Length == 0 || lb.Length > 63) continue;
                    s.WriteByte((byte)lb.Length);
                    s.Write(lb);
                }
            }
            s.WriteByte(0);
        }

        private static void WriteUInt16BE(Stream s, ushort value)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(buf, value);
            s.Write(buf);
        }

        private static void WriteUInt32BE(Stream s, uint value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(buf, value);
            s.Write(buf);
        }

        internal static string ToBase64Url(ReadOnlySpan<byte> bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        internal static bool TryFromBase64Url(string input, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (string.IsNullOrEmpty(input)) return false;

            string b64 = input.Replace('-', '+').Replace('_', '/');
            int mod = b64.Length % 4;
            if (mod == 2) b64 += "==";
            else if (mod == 3) b64 += "=";
            else if (mod == 1) return false;

            try
            {
                bytes = Convert.FromBase64String(b64);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
