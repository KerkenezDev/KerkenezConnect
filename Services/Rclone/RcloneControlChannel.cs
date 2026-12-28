using System;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Cryptography;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Rclone
{
    /// <summary>
    /// Mutual-TLS 1.2/1.3 channel wrapper for krcl/1 control and data tunnel connections.
    /// Rejects unpaired client/server certificates unless explicitly opened in pairing mode.
    /// Supports DetachRawStream() to upgrade an authenticated tunnel into a raw byte-copy bridge.
    /// </summary>
    public sealed class RcloneControlChannel : IDisposable
    {
        private TcpClient? _tcp;
        private SslStream? _ssl;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private bool _detached;
        private bool _disposed;

        public string RemoteCertificateFingerprint { get; }
        public RcloneTrustedPeer? MatchedTrustedPeer { get; }
        public bool IsTrusted => MatchedTrustedPeer != null;

        private RcloneControlChannel(TcpClient tcp, SslStream ssl, string remoteFingerprint, RcloneTrustedPeer? matchedPeer)
        {
            _tcp = tcp;
            _ssl = ssl;
            RemoteCertificateFingerprint = remoteFingerprint;
            MatchedTrustedPeer = matchedPeer;
        }

        public static async Task<RcloneControlChannel> AuthenticateAsClientAsync(
            TcpClient tcp,
            X509Certificate2 localCert,
            RclonePeerTrustStore trustStore,
            bool allowUnpairedForPairing,
            string? expectedFingerprint = null,
            CancellationToken ct = default)
        {
            tcp.NoDelay = true;
            string capturedFp = string.Empty;
            RcloneTrustedPeer? matched = null;
            bool certOk = false;

            var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (sender, cert, chain, errors) =>
            {
                if (cert == null) return false;
                using var cert2 = cert is X509Certificate2 c2 ? new X509Certificate2(c2) : new X509Certificate2(cert);
                capturedFp = RclonePeerTrustStore.NormalizeFingerprint(FingerprintHelper.ComputeSha256Fingerprint(cert2));

                if (!string.IsNullOrWhiteSpace(expectedFingerprint))
                {
                    certOk = string.Equals(capturedFp, RclonePeerTrustStore.NormalizeFingerprint(expectedFingerprint), StringComparison.OrdinalIgnoreCase);
                    trustStore.IsFingerprintTrusted(capturedFp, out matched);
                    return certOk;
                }

                if (trustStore.IsFingerprintTrusted(capturedFp, out matched))
                {
                    certOk = true;
                    return true;
                }

                if (allowUnpairedForPairing)
                {
                    certOk = true;
                    return true;
                }

                return false;
            });

            var options = new SslClientAuthenticationOptions
            {
                TargetHost = "krcl",
                ClientCertificates = new X509CertificateCollection { localCert },
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            };

            try
            {
                await ssl.AuthenticateAsClientAsync(options, ct).ConfigureAwait(false);
                if (!certOk)
                {
                    throw new AuthenticationException("Peer rclone certificate is not trusted.");
                }
                return new RcloneControlChannel(tcp, ssl, capturedFp, matched);
            }
            catch
            {
                ssl.Dispose();
                tcp.Dispose();
                throw;
            }
        }

        public static async Task<RcloneControlChannel> AuthenticateAsServerAsync(
            TcpClient tcp,
            X509Certificate2 localCert,
            RclonePeerTrustStore trustStore,
            bool allowUnpairedForPairing,
            CancellationToken ct = default)
        {
            tcp.NoDelay = true;
            string capturedFp = string.Empty;
            RcloneTrustedPeer? matched = null;
            bool certOk = false;

            var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (sender, cert, chain, errors) =>
            {
                if (cert == null) return false;
                using var cert2 = cert is X509Certificate2 c2 ? new X509Certificate2(c2) : new X509Certificate2(cert);
                capturedFp = RclonePeerTrustStore.NormalizeFingerprint(FingerprintHelper.ComputeSha256Fingerprint(cert2));

                if (trustStore.IsFingerprintTrusted(capturedFp, out matched))
                {
                    certOk = true;
                    return true;
                }

                if (allowUnpairedForPairing)
                {
                    certOk = true;
                    return true;
                }

                return false;
            });

            var options = new SslServerAuthenticationOptions
            {
                ServerCertificate = localCert,
                ClientCertificateRequired = true,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            };

            try
            {
                await ssl.AuthenticateAsServerAsync(options, ct).ConfigureAwait(false);
                if (!certOk)
                {
                    throw new AuthenticationException("Client rclone certificate is not trusted.");
                }
                return new RcloneControlChannel(tcp, ssl, capturedFp, matched);
            }
            catch
            {
                ssl.Dispose();
                tcp.Dispose();
                throw;
            }
        }

        public async Task SendAsync(RcloneControlEnvelope envelope, CancellationToken ct = default)
        {
            if (_detached || _ssl == null) throw new InvalidOperationException("Rclone channel has been detached.");
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await RcloneProtocolCodec.WriteEnvelopeAsync(_ssl, envelope, ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public Task SendAsync<T>(string type, T payload, JsonTypeInfo<T> typeInfo, string? sessionId = null, CancellationToken ct = default)
        {
            return SendAsync(RcloneProtocolCodec.PackEnvelope(type, payload, typeInfo, sessionId), ct);
        }

        public Task<RcloneControlEnvelope?> ReceiveAsync(CancellationToken ct = default)
        {
            if (_detached || _ssl == null) throw new InvalidOperationException("Rclone channel has been detached.");
            return RcloneProtocolCodec.ReadEnvelopeAsync(_ssl, ct);
        }

        /// <summary>
        /// Sends a TLS close_notify alert when still attached to the mTLS stream.
        /// </summary>
        public async Task ShutdownAsync(CancellationToken ct = default)
        {
            if (_disposed || _detached || _ssl == null) return;
            try
            {
                await _ssl.ShutdownAsync().ConfigureAwait(false);
            }
            catch { }
        }

        /// <summary>
        /// Completes a one-way client control send (e.g., ProgressHeartbeat) without triggering a TCP RST.
        /// Sends TLS close_notify and briefly drains any unread TLS 1.3 NewSessionTicket / peer close_notify
        /// bytes before the caller disposes the underlying TcpClient.
        /// </summary>
        public async Task CompleteOneWaySendAsync(CancellationToken ct = default)
        {
            if (_disposed || _detached || _ssl == null) return;
            await ShutdownAsync(ct).ConfigureAwait(false);

            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            drainCts.CancelAfter(TimeSpan.FromSeconds(2));
            byte[] buf = new byte[256];
            try
            {
                while (await _ssl.ReadAsync(buf.AsMemory(), drainCts.Token).ConfigureAwait(false) > 0)
                {
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        /// <summary>
        /// Transfers ownership of the underlying authenticated mTLS stream and TcpClient so the caller
        /// can perform raw bidirectional byte-copy bridging without disposing them when this wrapper disposes.
        /// </summary>
        public (Stream Stream, TcpClient Client) DetachRawStream()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RcloneControlChannel));
            if (_detached || _ssl == null || _tcp == null) throw new InvalidOperationException("Rclone channel already detached.");
            _detached = true;
            var stream = _ssl;
            var client = _tcp;
            _ssl = null;
            _tcp = null;
            return (stream, client);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _ssl?.Dispose(); } catch { }
            try { _tcp?.Dispose(); } catch { }
            _writeLock.Dispose();
        }
    }
}
