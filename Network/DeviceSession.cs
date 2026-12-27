using System;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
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
    public class DeviceSession : IAsyncDisposable
    {
        private readonly TcpClient? _tcpClient;
        private readonly TlsPacketChannel? _channel;
        private readonly PairingManager _pairingManager;
        private readonly ConfigService? _configService;
        private readonly CertificateService? _certificateService;
        private readonly CancellationTokenSource _cts = new();
        private readonly bool _isProxy;
        private int _superseded;
        private bool _disposed;
        private bool _pairRequestedByUs;

        public string DeviceId { get; private set; }
        public string DeviceName { get; private set; }
        public string DeviceType { get; private set; }
        public string CertificateFingerprint { get; }
        public X509Certificate2? RemoteCertificate { get; }
        public IPEndPoint RemoteEndPoint { get; private set; }
        public int RemoteTcpPort { get; private set; } = 1716;
        public bool IsPaired => _pairingManager.IsDevicePaired(DeviceId, CertificateFingerprint);
        public TlsPacketChannel? Channel => _channel;

        public bool HasPendingIncomingPairRequest { get; private set; }
        public string? PendingVerificationKey { get; private set; }
        public bool PairRequestedByUs => _pairRequestedByUs;
        public bool HasReceivedRemoteCapabilities { get; private set; }
        public System.Collections.Generic.HashSet<string> RemoteIncomingCapabilities { get; } = new(StringComparer.OrdinalIgnoreCase);
        public System.Collections.Generic.HashSet<string> RemoteOutgoingCapabilities { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool SupportsIncomingCapability(string capability)
        {
            if (!HasReceivedRemoteCapabilities) return true;
            return RemoteIncomingCapabilities.Contains(capability);
        }

        internal void ApplyRemoteCapabilities(
            System.Collections.Generic.IEnumerable<string>? incoming,
            System.Collections.Generic.IEnumerable<string>? outgoing = null)
        {
            HasReceivedRemoteCapabilities = true;
            RemoteIncomingCapabilities.Clear();
            RemoteOutgoingCapabilities.Clear();
            if (incoming != null)
            {
                foreach (var cap in incoming)
                {
                    if (!string.IsNullOrWhiteSpace(cap)) RemoteIncomingCapabilities.Add(cap);
                }
            }
            if (outgoing != null)
            {
                foreach (var cap in outgoing)
                {
                    if (!string.IsNullOrWhiteSpace(cap)) RemoteOutgoingCapabilities.Add(cap);
                }
            }
        }

        internal void SetRemoteCapabilitiesForTesting(
            System.Collections.Generic.IEnumerable<string>? incoming,
            System.Collections.Generic.IEnumerable<string>? outgoing = null) =>
            ApplyRemoteCapabilities(incoming, outgoing);

        internal void InheritPendingPairRequest() => _pairRequestedByUs = true;
        internal void MarkSuperseded() => Interlocked.Exchange(ref _superseded, 1);

        public event Action<DeviceSession, string, JsonElement, long, long?, int?>? PacketReceived;
        public event Action<DeviceSession, string>? DeviceIdUpdated;
        public event Action<DeviceSession>? Disconnected;

        /// <summary>
        /// Lightweight proxy session used in the UI subprocess (zero sockets/TLS allocated).
        /// </summary>
        public DeviceSession(ConnectedSessionInfo info, PairingManager pairingManager)
        {
            _isProxy = true;
            _pairingManager = pairingManager;
            DeviceId = info.DeviceId;
            DeviceName = info.DeviceName;
            DeviceType = info.DeviceType;
            CertificateFingerprint = info.CertificateFingerprint;
            RemoteEndPoint = new IPEndPoint(
                IPAddress.TryParse(info.RemoteIp, out var ip) ? ip : IPAddress.Loopback,
                info.RemotePort > 0 ? info.RemotePort : 1716);
            RemoteTcpPort = info.RemoteTcpPort > 0 ? info.RemoteTcpPort : (info.RemotePort > 0 ? info.RemotePort : 1716);
            HasPendingIncomingPairRequest = info.HasPendingIncomingPairRequest;
            PendingVerificationKey = info.PendingVerificationKey;
        }

        public void UpdateFromProxyInfo(ConnectedSessionInfo info)
        {
            DeviceName = info.DeviceName;
            DeviceType = info.DeviceType;
            HasPendingIncomingPairRequest = info.HasPendingIncomingPairRequest;
            PendingVerificationKey = info.PendingVerificationKey;
            RemoteTcpPort = info.RemoteTcpPort > 0 ? info.RemoteTcpPort : (info.RemotePort > 0 ? info.RemotePort : 1716);
            if (IPAddress.TryParse(info.RemoteIp, out var ip))
            {
                RemoteEndPoint = new IPEndPoint(ip, info.RemotePort > 0 ? info.RemotePort : 1716);
            }
        }

        public DeviceSession(
            string initialDeviceId,
            string initialDeviceName,
            string initialDeviceType,
            X509Certificate2 remoteCert,
            TcpClient tcpClient,
            TlsPacketChannel channel,
            PairingManager pairingManager,
            ConfigService configService,
            CertificateService certificateService,
            int remoteTcpPort = 1716)
        {
            DeviceId = initialDeviceId;
            DeviceName = initialDeviceName;
            DeviceType = initialDeviceType;
            RemoteCertificate = remoteCert;
            CertificateFingerprint = FingerprintHelper.ComputeSha256Fingerprint(remoteCert);
            RemoteEndPoint = (IPEndPoint)tcpClient.Client.RemoteEndPoint!;
            RemoteTcpPort = remoteTcpPort > 0 ? remoteTcpPort : 1716;
            _tcpClient = tcpClient;
            _channel = channel;
            _pairingManager = pairingManager;
            _configService = configService;
            _certificateService = certificateService;

            _channel.PacketReceived += OnPacketReceived;
            _channel.ChannelFaulted += OnChannelFaulted;
        }

        public async Task StartAsync()
        {
            if (_isProxy || _channel == null) return;

            // Immediately register discovered device with pairing manager so UI sees it
            _pairingManager.RegisterOrUpdateDiscoveredDevice(
                DeviceId,
                DeviceName,
                DeviceType,
                CertificateFingerprint,
                RemoteEndPoint.Address.ToString(),
                RemoteTcpPort);

            // Send our local identity packet inside the TLS tunnel to confirm identity
            await SendLocalIdentityAsync();

            // Start background reading loop
            _ = Task.Run(() => _channel.StartReadingLoopAsync(_cts.Token));

            EventBus.Publish(new DeviceConnectedEvent(DeviceId, DeviceName, DeviceType, IsPaired));
            EventBus.Publish(new LogMessageEvent("INFO", "SESSION", $"[✓] Connected to {DeviceName} ({DeviceId}) [Paired: {IsPaired}]"));
        }

        private async Task SendLocalIdentityAsync()
        {
            if (_channel == null || _configService == null) return;

            var identity = new IdentityBody
            {
                DeviceId = _configService.Settings.DeviceId,
                DeviceName = _configService.Settings.DeviceName,
                DeviceType = _configService.Settings.DeviceType,
                ProtocolVersion = 8,
                TcpPort = _configService.Settings.TcpPort,
                IncomingCapabilities = IdentityBody.DefaultIncomingCapabilities,
                OutgoingCapabilities = IdentityBody.DefaultOutgoingCapabilities
            };

            await _channel.SendPacketAsync("kdeconnect.identity", identity, _cts.Token);
        }

        private async void OnPacketReceived(string type, JsonElement body, long id, long? payloadSize, int? payloadPort)
        {
            try
            {
                EventBus.Publish(new LogMessageEvent("DEBUG", "PACKET", $"[{DeviceName}] <= {type} (id: {id})"));

                if (type == "kdeconnect.identity")
                {
                    try
                    {
                        string did = body.TryGetProperty("deviceId", out var d) ? d.GetString() ?? "" : "";
                        string dn = body.TryGetProperty("deviceName", out var n) ? n.GetString() ?? "" : "";
                        string dt = body.TryGetProperty("deviceType", out var t) ? t.GetString() ?? "" : "";
                        int tcpPort = RemoteTcpPort;
                        if (body.TryGetProperty("tcpPort", out var tp))
                        {
                            if (tp.ValueKind == JsonValueKind.Number && tp.TryGetInt32(out int p) && p > 0) tcpPort = p;
                            else if (tp.ValueKind == JsonValueKind.String && int.TryParse(tp.GetString(), out int p2) && p2 > 0) tcpPort = p2;
                        }

                        System.Collections.Generic.List<string>? incomingList = null;
                        System.Collections.Generic.List<string>? outgoingList = null;
                        if (body.TryGetProperty("incomingCapabilities", out var inCaps) && inCaps.ValueKind == JsonValueKind.Array)
                        {
                            incomingList = new System.Collections.Generic.List<string>();
                            foreach (var capElem in inCaps.EnumerateArray())
                            {
                                string? cap = capElem.ValueKind == JsonValueKind.String ? capElem.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(cap)) incomingList.Add(cap);
                            }
                        }

                        if (body.TryGetProperty("outgoingCapabilities", out var outCaps) && outCaps.ValueKind == JsonValueKind.Array)
                        {
                            outgoingList = new System.Collections.Generic.List<string>();
                            foreach (var capElem in outCaps.EnumerateArray())
                            {
                                string? cap = capElem.ValueKind == JsonValueKind.String ? capElem.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(cap)) outgoingList.Add(cap);
                            }
                        }

                        if (incomingList != null || outgoingList != null)
                        {
                            ApplyRemoteCapabilities(
                                incomingList ?? (System.Collections.Generic.IEnumerable<string>)RemoteIncomingCapabilities,
                                outgoingList ?? (System.Collections.Generic.IEnumerable<string>)RemoteOutgoingCapabilities);
                        }

                        string oldId = DeviceId;
                        if (!string.IsNullOrEmpty(did)) DeviceId = did;
                        if (!string.IsNullOrEmpty(dn)) DeviceName = dn;
                        if (!string.IsNullOrEmpty(dt)) DeviceType = dt;
                        if (tcpPort > 0) RemoteTcpPort = tcpPort;

                        if (!string.Equals(oldId, DeviceId, StringComparison.OrdinalIgnoreCase))
                        {
                            DeviceIdUpdated?.Invoke(this, oldId);
                        }

                        _pairingManager.RegisterOrUpdateDiscoveredDevice(
                            DeviceId,
                            DeviceName,
                            DeviceType,
                            CertificateFingerprint,
                            RemoteEndPoint.Address.ToString(),
                            RemoteTcpPort);
                    }
                    catch { }
                }
                else if (type == "kdeconnect.pair")
                {
                    bool pair = body.TryGetProperty("pair", out var pairProp) && pairProp.GetBoolean();
                    if (pair)
                    {
                        if (IsPaired)
                        {
                            _pairRequestedByUs = false;
                            HasPendingIncomingPairRequest = false;
                            _pairingManager.SetPairingStatus(DeviceId, true, CertificateFingerprint, DeviceName);
                            EventBus.Publish(new DevicePairingChangedEvent(DeviceId, true));
                            EventBus.Publish(new LogMessageEvent("INFO", "PAIR", $"[✓] Confirmed pairing state with {DeviceName}"));
                            _ = SendPacketAsync("kdeconnect.pair", new PairBody { Pair = true });
                            return;
                        }

                        if (_pairRequestedByUs)
                        {
                            // The phone accepted our pairing request!
                            _pairRequestedByUs = false;
                            HasPendingIncomingPairRequest = false;
                            _pairingManager.SetPairingStatus(DeviceId, true, CertificateFingerprint, DeviceName);
                            EventBus.Publish(new DevicePairingChangedEvent(DeviceId, true));
                            EventBus.Publish(new LogMessageEvent("INFO", "PAIR", $"[✓] Pairing accepted by {DeviceName}!"));
                            NotificationService.ShowToast("Device Paired", $"Successfully paired with {DeviceName}.", "Kerkenez Connect");
                            return;
                        }

                        // Remote device is requesting pairing from us!
                        long? timestamp = null;
                        if (body.TryGetProperty("timestamp", out var tsProp) && tsProp.TryGetInt64(out var tsVal))
                        {
                            timestamp = tsVal;
                        }

                        string verificationKey = FingerprintHelper.ComputeVerificationKey(_certificateService!.Certificate, RemoteCertificate!, timestamp);
                        PendingVerificationKey = verificationKey;
                        HasPendingIncomingPairRequest = true;

                        EventBus.Publish(new LogMessageEvent("INFO", "PAIR", $"[!] Incoming pairing request from {DeviceName} (Verification Key: {verificationKey})"));

                        if (_configService!.Settings.AutoAcceptTrustedDevices && !string.IsNullOrEmpty(CertificateFingerprint))
                        {
                            await AcceptPairingAsync();
                        }
                        else
                        {
                            EventBus.Publish(new DevicePairingRequestedEvent(DeviceId, DeviceName, DeviceType, CertificateFingerprint, verificationKey));
                            NotificationService.ShowPairingPrompt(DeviceName, verificationKey);
                        }
                    }
                    else
                    {
                        HasPendingIncomingPairRequest = false;
                        PendingVerificationKey = null;
                        _pairRequestedByUs = false;
                        _pairingManager.Unpair(DeviceId);
                        EventBus.Publish(new DevicePairingChangedEvent(DeviceId, false));
                        EventBus.Publish(new LogMessageEvent("INFO", "PAIR", $"[*] Device {DeviceName} unpaired or rejected pairing."));
                    }
                }

                PacketReceived?.Invoke(this, type, body, id, payloadSize, payloadPort);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[DeviceSession] Error handling packet {type}: {ex.Message}");
            }
        }

        public async Task RequestPairingAsync()
        {
            if (_isProxy)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "pair_request", DeviceId = DeviceId });
                return;
            }

            _pairRequestedByUs = true;
            long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            EventBus.Publish(new LogMessageEvent("INFO", "PAIR", $"[*] Sending pairing request to {DeviceName} (timestamp: {nowSec})..."));
            await SendPacketAsync("kdeconnect.pair", new PairBody { Pair = true, Timestamp = nowSec });
        }

        public async Task AcceptPairingAsync()
        {
            HasPendingIncomingPairRequest = false;
            PendingVerificationKey = null;
            _pairRequestedByUs = false;
            if (_isProxy)
            {
                _pairingManager.SetPairingStatus(DeviceId, true, CertificateFingerprint, DeviceName);
                DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "pair_accept", DeviceId = DeviceId });
                return;
            }

            _pairingManager.SetPairingStatus(DeviceId, true, CertificateFingerprint, DeviceName);
            EventBus.Publish(new DevicePairingChangedEvent(DeviceId, true));
            EventBus.Publish(new LogMessageEvent("INFO", "PAIR", $"[✓] Pairing accepted with {DeviceName}!"));
            await SendPacketAsync("kdeconnect.pair", new PairBody { Pair = true });
            NotificationService.ShowToast("Device Paired", $"Successfully paired with {DeviceName}.", "Kerkenez Connect");
        }

        public async Task RejectPairingAsync()
        {
            HasPendingIncomingPairRequest = false;
            PendingVerificationKey = null;
            _pairRequestedByUs = false;
            if (_isProxy)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "pair_reject", DeviceId = DeviceId });
                return;
            }

            EventBus.Publish(new LogMessageEvent("INFO", "PAIR", $"[✕] Pairing rejected for {DeviceName}."));
            await SendPacketAsync("kdeconnect.pair", new PairBody { Pair = false });
        }

        public async Task UnpairAsync()
        {
            _pairingManager.Unpair(DeviceId);
            if (_isProxy)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "unpair", DeviceId = DeviceId });
                return;
            }

            EventBus.Publish(new DevicePairingChangedEvent(DeviceId, false));
            await SendPacketAsync("kdeconnect.pair", new PairBody { Pair = false });
            EventBus.Publish(new LogMessageEvent("INFO", "PAIR", $"[*] Unpaired {DeviceName}."));
        }


        public async Task SendPacketAsync<T>(string type, T body)
        {
            if (_disposed || _isProxy || _channel == null) return;
            EventBus.Publish(new LogMessageEvent("DEBUG", "PACKET", $"[{DeviceName}] => {type}"));
            await _channel.SendPacketAsync(type, body, _cts.Token);
        }

        public async Task SendPairResponseAsync(bool accept)
        {
            if (accept)
            {
                await AcceptPairingAsync();
            }
            else
            {
                await RejectPairingAsync();
            }
        }

        private void OnChannelFaulted(Exception? ex)
        {
            if (!_disposed && Volatile.Read(ref _superseded) == 0)
            {
                EventBus.Publish(new LogMessageEvent("INFO", "SESSION", $"Disconnected from {DeviceName} ({DeviceId})"));
                EventBus.Publish(new DeviceDisconnectedEvent(DeviceId, DeviceName));
                Disconnected?.Invoke(this);
                _ = DisposeAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;

            _cts.Cancel();

            try
            {
                if (_channel != null)
                {
                    _channel.PacketReceived -= OnPacketReceived;
                    _channel.ChannelFaulted -= OnChannelFaulted;
                    await _channel.DisposeAsync();
                }
            }
            catch { }

            try
            {
                _tcpClient?.Close();
                _tcpClient?.Dispose();
            }
            catch { }

            _cts.Dispose();
        }
    }
}
