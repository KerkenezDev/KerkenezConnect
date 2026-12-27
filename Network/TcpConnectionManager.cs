using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Cryptography;
using KerkenezConnect.Models;
using KerkenezConnect.Pairing;
using KerkenezConnect.Services;

namespace KerkenezConnect.Network
{
    public class TcpConnectionManager : IDisposable
    {
        private readonly ConfigService _configService;
        private readonly CertificateService _certificateService;
        private readonly PairingManager _pairingManager;
        private readonly ConcurrentDictionary<string, DeviceSession> _activeSessions = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _pendingOutbound = new(StringComparer.OrdinalIgnoreCase);

        private TcpListener? _tcpListener;
        private CancellationTokenSource? _cts;
        private Task? _listenTask;
        private bool _disposed;

        public event Action<DeviceSession>? SessionStarted;
        public event Action<DeviceSession>? SessionEnded;

        public ICollection<DeviceSession> ActiveSessions => _activeSessions.Values;

        public void SyncProxySessions(IEnumerable<ConnectedSessionInfo>? sessionInfos)
        {
            var incomingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (sessionInfos != null)
            {
                foreach (var info in sessionInfos)
                {
                    if (info == null || string.IsNullOrWhiteSpace(info.DeviceId)) continue;
                    incomingIds.Add(info.DeviceId);

                    if (_activeSessions.TryGetValue(info.DeviceId, out var existing))
                    {
                        existing.UpdateFromProxyInfo(info);
                    }
                    else
                    {
                        var proxy = new DeviceSession(info, _pairingManager);
                        _activeSessions[info.DeviceId] = proxy;
                    }
                }
            }

            foreach (var key in _activeSessions.Keys.ToList())
            {
                if (!incomingIds.Contains(key))
                {
                    if (_activeSessions.TryRemove(key, out var removed))
                    {
                        _ = removed.DisposeAsync();
                    }
                }
            }
        }

        public bool HasActiveSessionForIp(IPAddress ip)
        {
            foreach (var session in _activeSessions.Values)
            {
                var addr = session.RemoteEndPoint.Address.IsIPv4MappedToIPv6
                    ? session.RemoteEndPoint.Address.MapToIPv4()
                    : session.RemoteEndPoint.Address;
                if (addr.Equals(ip))
                {
                    return true;
                }
            }
            return false;
        }

        public bool HasActiveSessionForEndpoint(IPAddress ip, int port)
        {
            int normalizedPort = port > 0 ? port : (_configService.Settings.TcpPort > 0 ? _configService.Settings.TcpPort : 1716);
            foreach (var session in _activeSessions.Values)
            {
                var addr = session.RemoteEndPoint.Address.IsIPv4MappedToIPv6
                    ? session.RemoteEndPoint.Address.MapToIPv4()
                    : session.RemoteEndPoint.Address;
                if (addr.Equals(ip) && (session.RemoteTcpPort == normalizedPort || session.RemoteEndPoint.Port == normalizedPort))
                {
                    return true;
                }
            }
            return false;
        }

        public TcpConnectionManager(
            ConfigService configService,
            CertificateService certificateService,
            PairingManager pairingManager)
        {
            _configService = configService;
            _certificateService = certificateService;
            _pairingManager = pairingManager;
        }

        public void Start()
        {
            if (_tcpListener != null) return;

            _cts = new CancellationTokenSource();

            try
            {
                _tcpListener = new TcpListener(IPAddress.Any, _configService.Settings.TcpPort);
                _tcpListener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _tcpListener.Start();

                _listenTask = Task.Run(() => AcceptLoopAsync(_cts.Token));

                EventBus.Publish(new LogMessageEvent("INFO", "TCP", $"[*] TCP Listener started on 0.0.0.0:{_configService.Settings.TcpPort}"));
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("ERROR", "TCP", $"[!] Failed starting TCP listener: {ex.Message}"));
            }
        }

        public void HandleDiscoveredDevice(IdentityBody remoteIdentity, IPEndPoint remoteEndPoint)
        {
            if (_disposed || _cts == null || _cts.IsCancellationRequested) return;

            string localId = _configService.Settings.DeviceId;
            string remoteId = remoteIdentity.DeviceId;

            if (_pairingManager.IsSelf(remoteId, remoteIdentity.DeviceName) ||
                UdpDiscoveryService.IsLocalEndpoint(remoteEndPoint.Address))
            {
                return;
            }

            if (_activeSessions.ContainsKey(remoteId)) return;

            // KDE Connect tie-breaker: device with larger ID initiates connection immediately
            int comparison = string.CompareOrdinal(localId, remoteId);
            if (comparison > 0)
            {
                _ = TryConnectOutboundAsync(remoteIdentity, remoteEndPoint.Address, remoteIdentity.TcpPort);
            }
            else
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1200);
                    if (!_activeSessions.ContainsKey(remoteId) && !_disposed)
                    {
                        await TryConnectOutboundAsync(remoteIdentity, remoteEndPoint.Address, remoteIdentity.TcpPort);
                    }
                });
            }
        }

        private static void ConfigureSocketKeepAlive(Socket socket)
        {
            try
            {
                socket.NoDelay = true;
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
            }
            catch { }
        }

        public async Task ConnectToDeviceByIpAsync(IPAddress remoteIp, int remotePort = 1716)
        {
            if (DaemonIpcService.IsUiSubprocess)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand
                {
                    Command = "connect_ip",
                    TargetIp = remoteIp.ToString(),
                    TargetPort = remotePort > 0 ? remotePort : 1716
                });
                return;
            }

            if (UdpDiscoveryService.IsLocalEndpoint(remoteIp))
            {
                EventBus.Publish(new LogMessageEvent("WARN", "TCP", $"[!] Cannot connect to local IP {remoteIp} (self)."));
                return;
            }

            int targetPort = remotePort > 0 ? remotePort : (_configService.Settings.TcpPort > 0 ? _configService.Settings.TcpPort : 1716);

            if (HasActiveSessionForEndpoint(remoteIp, targetPort))
            {
                return;
            }

            string ipString = remoteIp.ToString();
            var matchingIpDevices = _pairingManager.GetAllDevices()
                .Where(d => string.Equals(d.LastKnownIp, ipString, StringComparison.OrdinalIgnoreCase) &&
                            !d.DeviceId.StartsWith("remote-ip-", StringComparison.OrdinalIgnoreCase))
                .ToList();

            TrustedDevice? knownForIp = matchingIpDevices.FirstOrDefault(d => d.LastKnownTcpPort == targetPort);
            if (knownForIp == null && matchingIpDevices.Count == 1 && matchingIpDevices[0].LastKnownTcpPort <= 0)
            {
                knownForIp = matchingIpDevices[0];
            }

            var placeholderIdentity = new IdentityBody
            {
                DeviceId = knownForIp?.DeviceId ?? $"remote-ip-{ipString.Replace(".", "_")}_{targetPort}",
                DeviceName = !string.IsNullOrWhiteSpace(knownForIp?.DeviceName) ? knownForIp.DeviceName : $"{ipString}:{targetPort}",
                DeviceType = !string.IsNullOrWhiteSpace(knownForIp?.DeviceType) ? knownForIp.DeviceType : "phone",
                TcpPort = targetPort
            };

            await TryConnectOutboundAsync(placeholderIdentity, remoteIp, placeholderIdentity.TcpPort);
        }

        private async Task TryConnectOutboundAsync(IdentityBody remoteIdentity, IPAddress remoteIp, int remotePort)
        {
            string remoteId = remoteIdentity.DeviceId;
            if (UdpDiscoveryService.IsLocalEndpoint(remoteIp) ||
                _pairingManager.IsSelf(remoteId, remoteIdentity.DeviceName))
            {
                return;
            }

            if (!_pendingOutbound.TryAdd(remoteId, 0)) return;

            try
            {
                if (_activeSessions.ContainsKey(remoteId)) return;

                EventBus.Publish(new LogMessageEvent("INFO", "TCP", $"[*] Dialing TCP connection to {remoteIdentity.DeviceName} ({remoteIp}:{remotePort})..."));

                var client = new TcpClient();
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(3500));
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_cts!.Token, timeoutCts.Token);

                await client.ConnectAsync(remoteIp, remotePort, linkedCts.Token);
                ConfigureSocketKeepAlive(client.Client);

                // In KDE Connect LAN protocol:
                // 1. Dialer sends unencrypted kdeconnect.identity packet over raw TCP first!
                var rawStream = client.GetStream();
                string identityJson = CreateRawIdentityPacketJson(remoteIdentity.DeviceId);
                byte[] rawBytes = Encoding.UTF8.GetBytes(identityJson);
                await rawStream.WriteAsync(rawBytes, 0, rawBytes.Length, linkedCts.Token);
                await rawStream.FlushAsync(linkedCts.Token);

                // 2. Dialer acts as the TLS SERVER (SslStream.AuthenticateAsServerAsync)
                X509Certificate2? capturedRemoteCert = null;

                var sslStream = new SslStream(
                    rawStream,
                    leaveInnerStreamOpen: false,
                    userCertificateValidationCallback: (sender, cert, chain, errors) =>
                    {
                        if (cert != null)
                        {
                            capturedRemoteCert = new X509Certificate2(cert);
                            string validationId = remoteId;
                            if (validationId.StartsWith("remote-ip-", StringComparison.OrdinalIgnoreCase))
                            {
                                string certId = ExtractDeviceIdFromCert(capturedRemoteCert);
                                if (!string.IsNullOrEmpty(certId))
                                {
                                    validationId = certId;
                                }
                            }
                            return ValidateRemoteCertificate(validationId, capturedRemoteCert);
                        }
                        return false;
                    });

                var serverOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificateService.Certificate,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                };

                await sslStream.AuthenticateAsServerAsync(serverOptions, linkedCts.Token);

                if (capturedRemoteCert == null)
                {
                    client.Close();
                    return;
                }

                string discoveredId = ExtractDeviceIdFromCert(capturedRemoteCert);
                if (!string.IsNullOrEmpty(discoveredId))
                {
                    bool wasPlaceholder = remoteIdentity.DeviceId.StartsWith("remote-ip-", StringComparison.OrdinalIgnoreCase);
                    if (wasPlaceholder)
                    {
                        remoteIdentity.DeviceId = discoveredId;
                    }

                    if (_pairingManager.TryGetDevice(discoveredId, out var knownDev) && knownDev != null)
                    {
                        if (string.IsNullOrWhiteSpace(remoteIdentity.DeviceName) ||
                            string.Equals(remoteIdentity.DeviceName, remoteIp.ToString(), StringComparison.OrdinalIgnoreCase))
                        {
                            remoteIdentity.DeviceName = knownDev.DeviceName;
                        }
                        if ((string.IsNullOrWhiteSpace(remoteIdentity.DeviceType) || wasPlaceholder) &&
                            !string.IsNullOrWhiteSpace(knownDev.DeviceType))
                        {
                            remoteIdentity.DeviceType = knownDev.DeviceType;
                        }
                    }
                }

                // If an inbound session already won the race while we were dialing, keep the healthy session
                if (_activeSessions.ContainsKey(remoteIdentity.DeviceId))
                {
                    try { sslStream.Dispose(); } catch { }
                    try { client.Close(); } catch { }
                    return;
                }

                var channel = new TlsPacketChannel(sslStream);
                var session = new DeviceSession(
                    remoteIdentity.DeviceId,
                    remoteIdentity.DeviceName,
                    remoteIdentity.DeviceType,
                    capturedRemoteCert,
                    client,
                    channel,
                    _pairingManager,
                    _configService,
                    _certificateService,
                    remotePort);

                if ((remoteIdentity.IncomingCapabilities != null && remoteIdentity.IncomingCapabilities.Count > 0) ||
                    (remoteIdentity.OutgoingCapabilities != null && remoteIdentity.OutgoingCapabilities.Count > 0))
                {
                    session.ApplyRemoteCapabilities(remoteIdentity.IncomingCapabilities, remoteIdentity.OutgoingCapabilities);
                }

                RegisterSession(session);
                await session.StartAsync();

                EventBus.Publish(new LogMessageEvent("INFO", "TCP", $"[✓] Established encrypted mTLS session with {remoteIdentity.DeviceName}"));
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("DEBUG", "TCP", $"[!] Outbound connection to {remoteIdentity.DeviceName} ({remoteIp}:{remotePort}) ended: {ex.Message}"));
            }
            finally
            {
                _pendingOutbound.TryRemove(remoteId, out _);
            }
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _tcpListener != null)
            {
                try
                {
                    var client = await _tcpListener.AcceptTcpClientAsync(ct);
                    _ = HandleInboundConnectionAsync(client, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        System.Diagnostics.Debug.WriteLine($"[TCP] Accept error: {ex.Message}");
                    }
                }
            }
        }

        private async Task HandleInboundConnectionAsync(TcpClient client, CancellationToken ct)
        {
            try
            {
                string clientEndpoint = client.Client.RemoteEndPoint?.ToString() ?? "Unknown";
                if (client.Client.RemoteEndPoint is IPEndPoint rep && UdpDiscoveryService.IsLocalEndpoint(rep.Address))
                {
                    EventBus.Publish(new LogMessageEvent("DEBUG", "TCP", $"[!] Ignored loopback inbound connection from {clientEndpoint}"));
                    try { client.Close(); } catch { }
                    return;
                }

                ConfigureSocketKeepAlive(client.Client);

                EventBus.Publish(new LogMessageEvent("INFO", "TCP", $"[*] Inbound TCP connection from {clientEndpoint}..."));

                var rawStream = client.GetStream();
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

                // 1. In KDE Connect LAN protocol:
                // Incoming connection sends unencrypted identity packet over raw TCP first!
                string initialPacketJson = await ReadLineFromStreamAsync(rawStream, linkedCts.Token);
                string discoveredDeviceId = string.Empty;
                string discoveredDeviceName = "Android Device";
                string discoveredDeviceType = "phone";
                int discoveredTcpPort = 1716;
                bool hasExplicitDeviceType = false;
                List<string>? discoveredIncomingCaps = null;
                List<string>? discoveredOutgoingCaps = null;

                if (!string.IsNullOrEmpty(initialPacketJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(initialPacketJson);
                        if (doc.RootElement.TryGetProperty("body", out var body))
                        {
                            discoveredDeviceId = body.TryGetProperty("deviceId", out var did) ? did.GetString() ?? "" : "";
                            discoveredDeviceName = body.TryGetProperty("deviceName", out var dn) ? dn.GetString() ?? "Android Device" : "Android Device";
                            if (body.TryGetProperty("deviceType", out var dt))
                            {
                                string? dtVal = dt.GetString();
                                if (!string.IsNullOrWhiteSpace(dtVal))
                                {
                                    discoveredDeviceType = dtVal;
                                    hasExplicitDeviceType = true;
                                }
                            }
                            if (body.TryGetProperty("tcpPort", out var tp))
                            {
                                if (tp.ValueKind == JsonValueKind.Number && tp.TryGetInt32(out int p) && p > 0) discoveredTcpPort = p;
                                else if (tp.ValueKind == JsonValueKind.String && int.TryParse(tp.GetString(), out int p2) && p2 > 0) discoveredTcpPort = p2;
                            }
                            if (body.TryGetProperty("incomingCapabilities", out var inCaps) && inCaps.ValueKind == JsonValueKind.Array)
                            {
                                discoveredIncomingCaps = new List<string>();
                                foreach (var capElem in inCaps.EnumerateArray())
                                {
                                    string? cap = capElem.ValueKind == JsonValueKind.String ? capElem.GetString() : null;
                                    if (!string.IsNullOrWhiteSpace(cap)) discoveredIncomingCaps.Add(cap);
                                }
                            }
                            if (body.TryGetProperty("outgoingCapabilities", out var outCaps) && outCaps.ValueKind == JsonValueKind.Array)
                            {
                                discoveredOutgoingCaps = new List<string>();
                                foreach (var capElem in outCaps.EnumerateArray())
                                {
                                    string? cap = capElem.ValueKind == JsonValueKind.String ? capElem.GetString() : null;
                                    if (!string.IsNullOrWhiteSpace(cap)) discoveredOutgoingCaps.Add(cap);
                                }
                            }
                        }
                    }
                    catch { }
                }

                if (!string.IsNullOrEmpty(discoveredDeviceId) && _pairingManager.TryGetDevice(discoveredDeviceId, out var pairedDevice) && pairedDevice != null)
                {
                    if (!string.IsNullOrWhiteSpace(pairedDevice.DeviceName) &&
                        (string.IsNullOrWhiteSpace(discoveredDeviceName) || string.Equals(discoveredDeviceName, "Android Device", StringComparison.OrdinalIgnoreCase)))
                    {
                        discoveredDeviceName = pairedDevice.DeviceName;
                    }
                    if (!hasExplicitDeviceType && !string.IsNullOrWhiteSpace(pairedDevice.DeviceType))
                    {
                        discoveredDeviceType = pairedDevice.DeviceType;
                    }
                }

                if (!string.IsNullOrEmpty(discoveredDeviceId) && _pairingManager.IsSelf(discoveredDeviceId, discoveredDeviceName))
                {
                    EventBus.Publish(new LogMessageEvent("DEBUG", "TCP", $"[!] Ignored self connection from {discoveredDeviceName} ({discoveredDeviceId})"));
                    try { client.Close(); } catch { }
                    return;
                }

                // 2. Incoming listener acts as the TLS CLIENT (SslStream.AuthenticateAsClientAsync)
                X509Certificate2? capturedRemoteCert = null;

                var sslStream = new SslStream(
                    rawStream,
                    leaveInnerStreamOpen: false,
                    userCertificateValidationCallback: (sender, cert, chain, errors) =>
                    {
                        if (cert != null)
                        {
                            capturedRemoteCert = new X509Certificate2(cert);
                            if (string.IsNullOrEmpty(discoveredDeviceId))
                            {
                                discoveredDeviceId = ExtractDeviceIdFromCert(capturedRemoteCert);
                            }
                            return ValidateRemoteCertificate(discoveredDeviceId, capturedRemoteCert);
                        }
                        return false;
                    });

                var clientOptions = new SslClientAuthenticationOptions
                {
                    TargetHost = !string.IsNullOrEmpty(discoveredDeviceId) ? discoveredDeviceId : "kdeconnect",
                    ClientCertificates = new X509CertificateCollection { _certificateService.Certificate },
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                };

                await sslStream.AuthenticateAsClientAsync(clientOptions, linkedCts.Token);

                if (capturedRemoteCert == null)
                {
                    client.Close();
                    return;
                }

                if (string.IsNullOrEmpty(discoveredDeviceId))
                {
                    discoveredDeviceId = ExtractDeviceIdFromCert(capturedRemoteCert);
                }

                string certFp = FingerprintHelper.ComputeSha256Fingerprint(capturedRemoteCert);
                if (_pairingManager.IsSelf(discoveredDeviceId, discoveredDeviceName, certFp))
                {
                    EventBus.Publish(new LogMessageEvent("DEBUG", "TCP", $"[!] Ignored self connection after TLS from {discoveredDeviceName} ({discoveredDeviceId})"));
                    try { client.Close(); } catch { }
                    return;
                }

                var channel = new TlsPacketChannel(sslStream);
                var session = new DeviceSession(
                    discoveredDeviceId,
                    discoveredDeviceName,
                    discoveredDeviceType,
                    capturedRemoteCert,
                    client,
                    channel,
                    _pairingManager,
                    _configService,
                    _certificateService,
                    discoveredTcpPort);

                if (discoveredIncomingCaps != null || discoveredOutgoingCaps != null)
                {
                    session.ApplyRemoteCapabilities(discoveredIncomingCaps, discoveredOutgoingCaps);
                }

                RegisterSession(session);
                await session.StartAsync();

                EventBus.Publish(new LogMessageEvent("INFO", "TCP", $"[✓] Inbound mTLS session established with {discoveredDeviceName} ({discoveredDeviceId})"));
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("DEBUG", "TCP", $"[!] Inbound TLS handshake error: {ex.Message}"));
                try { client.Close(); } catch { }
            }
        }

        private static async Task<string> ReadLineFromStreamAsync(NetworkStream stream, CancellationToken ct)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
            int length = 0;
            try
            {
                // Read 1 byte at a time so we never consume bytes belonging to the subsequent TLS handshake
                while (!ct.IsCancellationRequested && length < buffer.Length)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(length, 1), ct);
                    if (read <= 0) break;
                    byte b = buffer[length];
                    if (b == (byte)'\n') break;
                    if (b != (byte)'\r') length++;
                }
                return length > 0 ? Encoding.UTF8.GetString(buffer, 0, length) : string.Empty;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private string CreateRawIdentityPacketJson(string? targetDeviceId)
        {
            var s = _configService.Settings;
            var packet = new NetworkPacket<IdentityBody>
            {
                Id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Type = "kdeconnect.identity",
                Body = new IdentityBody
                {
                    DeviceId = s.DeviceId,
                    DeviceName = s.DeviceName,
                    DeviceType = s.DeviceType,
                    ProtocolVersion = 8,
                    TcpPort = s.TcpPort,
                    IncomingCapabilities = IdentityBody.DefaultIncomingCapabilities,
                    OutgoingCapabilities = IdentityBody.DefaultOutgoingCapabilities
                }
            };

            return JsonSerializer.Serialize(packet, ConnectJsonContext.Default.NetworkPacketIdentityBody) + "\n";
        }

        private bool ValidateRemoteCertificate(string deviceId, X509Certificate2 certificate)
        {
            string fingerprint = FingerprintHelper.ComputeSha256Fingerprint(certificate);

            if (_pairingManager.TryGetDevice(deviceId, out var trustedDev) && trustedDev != null && trustedDev.IsPaired)
            {
                bool match = FingerprintHelper.FingerprintsMatch(trustedDev.CertificateSha256, fingerprint);
                if (!match)
                {
                    EventBus.Publish(new LogMessageEvent("WARN", "TLS", $"[!] Certificate fingerprint mismatch for paired device {deviceId}! Rejected."));
                }
                return match;
            }

            // Trust On First Use (TOFU)
            return true;
        }

        private static string ExtractDeviceIdFromCert(X509Certificate2 cert)
        {
            try
            {
                string subject = cert.Subject;
                foreach (var part in subject.Split(','))
                {
                    var trimmed = part.Trim();
                    if (trimmed.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
                    {
                        return trimmed.Substring(3).Trim();
                    }
                }
            }
            catch { }
            return string.Empty;
        }

        private void RegisterSession(DeviceSession session)
        {
            session.DeviceIdUpdated += OnSessionDeviceIdUpdated;
            session.Disconnected += OnSessionDisconnected;

            DeviceSession? oldSession = null;
            _activeSessions.AddOrUpdate(
                session.DeviceId,
                session,
                (key, existing) =>
                {
                    oldSession = existing;
                    return session;
                });

            if (oldSession != null && !ReferenceEquals(oldSession, session))
            {
                oldSession.MarkSuperseded();
                oldSession.DeviceIdUpdated -= OnSessionDeviceIdUpdated;
                oldSession.Disconnected -= OnSessionDisconnected;
                if (oldSession.PairRequestedByUs)
                {
                    session.InheritPendingPairRequest();
                }
                _ = oldSession.DisposeAsync();
            }

            SessionStarted?.Invoke(session);
        }

        private void OnSessionDeviceIdUpdated(DeviceSession session, string oldDeviceId)
        {
            if (!string.IsNullOrEmpty(oldDeviceId))
            {
                _activeSessions.TryRemove(new KeyValuePair<string, DeviceSession>(oldDeviceId, session));
            }
            _activeSessions[session.DeviceId] = session;
        }

        private void OnSessionDisconnected(DeviceSession session)
        {
            session.DeviceIdUpdated -= OnSessionDeviceIdUpdated;
            session.Disconnected -= OnSessionDisconnected;
            if (_activeSessions.TryRemove(new KeyValuePair<string, DeviceSession>(session.DeviceId, session)))
            {
                SessionEnded?.Invoke(session);
            }
        }

        public async Task BroadcastPacketToPairedDevicesAsync<T>(string packetType, T body)
        {
            foreach (var session in _activeSessions.Values)
            {
                if (session.IsPaired)
                {
                    try
                    {
                        await session.SendPacketAsync(packetType, body);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[TCP] Error broadcasting {packetType} to {session.DeviceName}: {ex.Message}");
                    }
                }
            }
        }

        public bool TryGetSession(string deviceId, out DeviceSession? session)
        {
            return _activeSessions.TryGetValue(deviceId, out session);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _cts?.Cancel();

            foreach (var session in _activeSessions.Values)
            {
                _ = session.DisposeAsync();
            }
            _activeSessions.Clear();

            try
            {
                _tcpListener?.Stop();
            }
            catch { }

            _cts?.Dispose();
        }
    }
}
