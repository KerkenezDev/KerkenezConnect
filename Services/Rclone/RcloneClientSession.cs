using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Rclone
{
    /// <summary>
    /// Client-side loopback tunnel session for a paired peer's KC-to-KC share.
    /// Pools multiple concurrent mTLS TCP 1770 data sockets under a single SessionId,
    /// obtains an obscured password via local rcd POST /core/obscure, and never writes credentials to disk.
    /// </summary>
    public sealed class RcloneClientSession : IDisposable
    {
        private readonly string _peerIp;
        private readonly int _peerPort;
        private readonly string _shareId;
        private readonly X509Certificate2 _localCert;
        private readonly RclonePeerTrustStore _trustStore;
        private readonly TcpListener _localListener;
        private readonly CancellationTokenSource _cts = new();

        private (Stream Stream, TcpClient Client)? _pendingFirstTunnel;
        private readonly object _firstTunnelLock = new();
        private bool _disposed;

        public string SessionId { get; }
        public string ShareId => _shareId;
        public string AccessMode { get; }
        public int LocalBridgePort { get; }
        public string EphemeralSftpFsString { get; }

        private RcloneClientSession(
            string sessionId,
            string peerIp,
            int peerPort,
            string shareId,
            X509Certificate2 localCert,
            RclonePeerTrustStore trustStore,
            string accessMode,
            TcpListener localListener,
            (Stream Stream, TcpClient Client) firstTunnel,
            string ephemeralFsString)
        {
            SessionId = sessionId;
            _peerIp = peerIp;
            _peerPort = peerPort;
            _shareId = shareId;
            _localCert = localCert;
            _trustStore = trustStore;
            AccessMode = accessMode;
            _localListener = localListener;
            _pendingFirstTunnel = firstTunnel;
            LocalBridgePort = ((IPEndPoint)localListener.LocalEndpoint).Port;
            EphemeralSftpFsString = ephemeralFsString;

            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public static async Task<(bool Ok, RcloneClientSession? Session, string? ErrorCode, string? ErrorMessage)> OpenAsync(
            string peerIp,
            int peerPort,
            string shareId,
            X509Certificate2 localCert,
            RclonePeerTrustStore trustStore,
            RcloneRcClient localRcClient,
            string? remoteSubPath = null,
            CancellationToken ct = default)
        {
            string sessionId = Guid.NewGuid().ToString("N");
            var openResult = await OpenMtlsTunnelAsync(peerIp, peerPort, shareId, sessionId, localCert, trustStore, ct)
                .ConfigureAwait(false);
            if (!openResult.Ok || openResult.Stream == null || openResult.Client == null)
            {
                return (false, null, openResult.ErrorCode, openResult.ErrorMessage);
            }

            string obscuredPass;
            try
            {
                obscuredPass = await localRcClient.ObscureAsync(openResult.Password ?? string.Empty, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                try { openResult.Stream.Dispose(); } catch { }
                try { openResult.Client.Dispose(); } catch { }
                return (false, null, RcloneErrorCodes.EngineUnavailable, $"core/obscure failed: {ex.Message}");
            }

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int localPort = ((IPEndPoint)listener.LocalEndpoint).Port;

            string fsString = BuildEphemeralSftpFsString(localPort, openResult.Username ?? string.Empty, obscuredPass, remoteSubPath);
            var session = new RcloneClientSession(
                sessionId,
                peerIp,
                peerPort,
                shareId,
                localCert,
                trustStore,
                openResult.AccessMode ?? "ReadOnly",
                listener,
                (openResult.Stream, openResult.Client),
                fsString);

            return (true, session, null, null);
        }

        /// <summary>
        /// Builds a strictly allowlisted in-memory :sftp connection string (v0.1.0 engine contract).
        /// Never emits ssh, key_file, known_hosts_file, links, or global.* keys.
        /// </summary>
        public static string BuildEphemeralSftpFsString(
            int localPort,
            string username,
            string obscuredPassword,
            string? remoteSubPath = null)
        {
            string cleanSub = (remoteSubPath ?? string.Empty).Trim().Replace('\\', '/').TrimStart('/');
            if (cleanSub.Split('/', StringSplitOptions.RemoveEmptyEntries) is var segments)
            {
                foreach (string seg in segments)
                {
                    if (string.Equals(seg, "..", StringComparison.Ordinal))
                    {
                        throw new ArgumentException("Remote subpath cannot contain parent directory traversal ('..').", nameof(remoteSubPath));
                    }
                }
            }
            string u = QuoteRcloneValue(username);
            string p = QuoteRcloneValue(obscuredPassword);
            return $":sftp,host=127.0.0.1,port={localPort},user={u},pass={p},skip_links=true:{cleanSub}";
        }

        public async Task SendProgressHeartbeatAsync(RcloneProgressHeartbeatPayload heartbeat, CancellationToken ct = default)
        {
            if (_disposed) return;
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(_peerIp, _peerPort, ct).ConfigureAwait(false);
                using var ch = await RcloneControlChannel.AuthenticateAsClientAsync(tcp, _localCert, _trustStore, allowUnpairedForPairing: false, ct: ct)
                    .ConfigureAwait(false);
                await ch.SendAsync(
                    RcloneMessageTypes.ProgressHeartbeat,
                    heartbeat,
                    ConnectJsonContext.Default.RcloneProgressHeartbeatPayload,
                    sessionId: SessionId,
                    ct: ct).ConfigureAwait(false);
                await ch.CompleteOneWaySendAsync(ct).ConfigureAwait(false);
            }
            catch { }
        }

        public static async Task<(bool Ok, RclonePairResponsePayload? Response, string? ErrorMessage)> PairWithPeerAsync(
            string peerIp,
            int peerPort,
            X509Certificate2 localCert,
            RclonePeerTrustStore trustStore,
            string localDeviceId,
            string localDeviceName,
            string pin,
            CancellationToken ct = default)
        {
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(peerIp, peerPort, ct).ConfigureAwait(false);
                using var ch = await RcloneControlChannel.AuthenticateAsClientAsync(
                    tcp,
                    localCert,
                    trustStore,
                    allowUnpairedForPairing: true,
                    ct: ct).ConfigureAwait(false);

                string localFp = RclonePeerTrustStore.NormalizeFingerprint(
                    Cryptography.FingerprintHelper.ComputeSha256Fingerprint(localCert));

                await ch.SendAsync(
                    RcloneMessageTypes.PairRequest,
                    new RclonePairRequestPayload
                    {
                        DeviceId = localDeviceId,
                        DeviceName = localDeviceName,
                        CertFingerprint = localFp,
                        Pin = pin.Trim()
                    },
                    ConnectJsonContext.Default.RclonePairRequestPayload,
                    ct: ct).ConfigureAwait(false);

                var env = await ch.ReceiveAsync(ct).ConfigureAwait(false);
                if (env == null || !string.Equals(env.Type, RcloneMessageTypes.PairResponse, StringComparison.Ordinal))
                {
                    return (false, null, "Unexpected response during pairing.");
                }

                var resp = RcloneProtocolCodec.UnpackPayload(env, ConnectJsonContext.Default.RclonePairResponsePayload);
                if (resp == null)
                {
                    return (false, null, "Empty pairing response.");
                }

                if (resp.Accepted)
                {
                    trustStore.AddOrUpdatePeer(new RcloneTrustedPeer
                    {
                        DeviceId = resp.DeviceId,
                        DeviceName = resp.DeviceName,
                        CertFingerprintSha256 = ch.RemoteCertificateFingerprint,
                        LastKnownIp = peerIp,
                        ControlPort = peerPort
                    });
                }

                return (resp.Accepted, resp, resp.Reason);
            }
            catch (Exception ex)
            {
                return (false, null, ex.Message);
            }
        }

        public static async Task<(bool Ok, List<RcloneShareSummaryDto> Shares, string? ErrorCode, string? ErrorMessage)> ListPeerSharesAsync(
            string peerIp,
            int peerPort,
            X509Certificate2 localCert,
            RclonePeerTrustStore trustStore,
            string localDeviceId,
            CancellationToken ct = default)
        {
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(peerIp, peerPort, ct).ConfigureAwait(false);
                using var ch = await RcloneControlChannel.AuthenticateAsClientAsync(
                    tcp,
                    localCert,
                    trustStore,
                    allowUnpairedForPairing: false,
                    ct: ct).ConfigureAwait(false);

                await ch.SendAsync(
                    RcloneMessageTypes.ListSharesRequest,
                    new RcloneListSharesRequestPayload { DeviceId = localDeviceId },
                    ConnectJsonContext.Default.RcloneListSharesRequestPayload,
                    ct: ct).ConfigureAwait(false);

                var env = await ch.ReceiveAsync(ct).ConfigureAwait(false);
                if (env == null) return (false, new(), RcloneErrorCodes.InternalError, "Connection closed.");
                if (string.Equals(env.Type, RcloneMessageTypes.Error, StringComparison.Ordinal))
                {
                    var err = RcloneProtocolCodec.UnpackPayload(env, ConnectJsonContext.Default.RcloneErrorPayload);
                    return (false, new(), err?.Code ?? RcloneErrorCodes.InternalError, err?.Message);
                }

                var resp = RcloneProtocolCodec.UnpackPayload(env, ConnectJsonContext.Default.RcloneListSharesResponsePayload);
                return (true, resp?.Shares ?? new(), null, null);
            }
            catch (Exception ex)
            {
                return (false, new(), RcloneErrorCodes.InternalError, ex.Message);
            }
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var localTcp = await _localListener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    _ = Task.Run(() => HandleLocalSocketAsync(localTcp, ct));
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch { }
            }
        }

        private async Task HandleLocalSocketAsync(TcpClient localTcp, CancellationToken ct)
        {
            (Stream Stream, TcpClient Client)? tunnel = null;
            lock (_firstTunnelLock)
            {
                if (_pendingFirstTunnel.HasValue)
                {
                    tunnel = _pendingFirstTunnel;
                    _pendingFirstTunnel = null;
                }
            }

            if (!tunnel.HasValue)
            {
                var opened = await OpenMtlsTunnelAsync(_peerIp, _peerPort, _shareId, SessionId, _localCert, _trustStore, ct)
                    .ConfigureAwait(false);
                if (!opened.Ok || opened.Stream == null || opened.Client == null)
                {
                    localTcp.Dispose();
                    return;
                }
                tunnel = (opened.Stream, opened.Client);
            }

            try
            {
                using (localTcp)
                using (tunnel.Value.Client)
                using (tunnel.Value.Stream)
                using (var localStream = localTcp.GetStream())
                {
                    await RcloneTunnelBridge.BridgeStreamsAsync(
                        tunnel.Value.Stream,
                        localStream,
                        onBytesToRemote: null,
                        onBytesFromRemote: null,
                        ct).ConfigureAwait(false);
                }
            }
            catch { }
        }

        private static async Task<(bool Ok, Stream? Stream, TcpClient? Client, string? Username, string? Password, string? AccessMode, string? ErrorCode, string? ErrorMessage)>
            OpenMtlsTunnelAsync(
                string peerIp,
                int peerPort,
                string shareId,
                string sessionId,
                X509Certificate2 localCert,
                RclonePeerTrustStore trustStore,
                CancellationToken ct)
        {
            TcpClient? tcp = null;
            RcloneControlChannel? ch = null;
            try
            {
                tcp = new TcpClient();
                await tcp.ConnectAsync(peerIp, peerPort, ct).ConfigureAwait(false);
                ch = await RcloneControlChannel.AuthenticateAsClientAsync(tcp, localCert, trustStore, allowUnpairedForPairing: false, ct: ct)
                    .ConfigureAwait(false);
                tcp = null; // Owned by channel

                await ch.SendAsync(
                    RcloneMessageTypes.OpenTunnelRequest,
                    new RcloneOpenTunnelRequestPayload { ShareId = shareId, SessionId = sessionId },
                    ConnectJsonContext.Default.RcloneOpenTunnelRequestPayload,
                    sessionId: sessionId,
                    ct: ct).ConfigureAwait(false);

                var env = await ch.ReceiveAsync(ct).ConfigureAwait(false);
                if (env == null)
                {
                    ch.Dispose();
                    return (false, null, null, null, null, null, RcloneErrorCodes.InternalError, "Peer closed connection.");
                }

                if (string.Equals(env.Type, RcloneMessageTypes.Error, StringComparison.Ordinal))
                {
                    var err = RcloneProtocolCodec.UnpackPayload(env, ConnectJsonContext.Default.RcloneErrorPayload);
                    ch.Dispose();
                    return (false, null, null, null, null, null, err?.Code ?? RcloneErrorCodes.InternalError, err?.Message);
                }

                var resp = RcloneProtocolCodec.UnpackPayload(env, ConnectJsonContext.Default.RcloneOpenTunnelResponsePayload);
                if (resp == null || !resp.Accepted)
                {
                    ch.Dispose();
                    return (false, null, null, null, null, null, resp?.ErrorCode ?? RcloneErrorCodes.AccessDenied, resp?.ErrorMessage ?? "Tunnel denied.");
                }

                var (stream, rawTcp) = ch.DetachRawStream();
                ch.Dispose();
                return (true, stream, rawTcp, resp.Username, resp.Password, resp.AccessMode, null, null);
            }
            catch (Exception ex)
            {
                try { ch?.Dispose(); } catch { }
                try { tcp?.Dispose(); } catch { }
                return (false, null, null, null, null, null, RcloneErrorCodes.InternalError, ex.Message);
            }
        }

        private static string QuoteRcloneValue(string value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            if (value.Contains(',') || value.Contains(':') || value.Contains(' ') || value.Contains('"'))
            {
                return "\"" + value.Replace("\"", "\"\"") + "\"";
            }
            return value;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch { }
            try { _localListener.Stop(); } catch { }

            (Stream Stream, TcpClient Client)? leftover = null;
            lock (_firstTunnelLock)
            {
                leftover = _pendingFirstTunnel;
                _pendingFirstTunnel = null;
            }
            if (leftover.HasValue)
            {
                try { leftover.Value.Stream.Dispose(); } catch { }
                try { leftover.Value.Client.Dispose(); } catch { }
            }
            _cts.Dispose();
        }
    }
}
