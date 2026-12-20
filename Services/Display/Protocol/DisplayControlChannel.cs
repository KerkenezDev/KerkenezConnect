using System;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Cryptography;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Display.Protocol
{
    /// <summary>
    /// Mutual-TLS 1.2/1.3 control channel wrapper for kdisp/1.
    /// Rejects unpaired client certificates unless explicitly opened in pairing mode.
    /// </summary>
    public sealed class DisplayControlChannel : IDisposable
    {
        private readonly TcpClient _tcp;
        private readonly SslStream _ssl;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private bool _disposed;

        public string RemoteCertificateFingerprint { get; }
        public DisplayTrustedDevice? MatchedTrustedDevice { get; }
        public bool IsTrusted => MatchedTrustedDevice != null;

        private DisplayControlChannel(TcpClient tcp, SslStream ssl, string remoteFingerprint, DisplayTrustedDevice? matchedDevice)
        {
            _tcp = tcp;
            _ssl = ssl;
            RemoteCertificateFingerprint = remoteFingerprint;
            MatchedTrustedDevice = matchedDevice;
        }

        public static async Task<DisplayControlChannel> AuthenticateAsClientAsync(
            TcpClient tcp,
            X509Certificate2 localCert,
            DisplayTrustStore trustStore,
            bool allowUnpairedForPairing,
            string? expectedFingerprint = null,
            CancellationToken ct = default)
        {
            tcp.NoDelay = true;
            string capturedFp = string.Empty;
            DisplayTrustedDevice? matched = null;
            bool certOk = false;

            var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (sender, cert, chain, errors) =>
            {
                if (cert == null) return false;
                using var cert2 = cert is X509Certificate2 c2 ? new X509Certificate2(c2) : new X509Certificate2(cert);
                capturedFp = DisplayTrustStore.NormalizeFingerprint(FingerprintHelper.ComputeSha256Fingerprint(cert2));

                if (!string.IsNullOrWhiteSpace(expectedFingerprint))
                {
                    certOk = string.Equals(capturedFp, DisplayTrustStore.NormalizeFingerprint(expectedFingerprint), StringComparison.OrdinalIgnoreCase);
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
                TargetHost = "kdisp",
                ClientCertificates = new X509CertificateCollection { localCert },
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            };

            try
            {
                await ssl.AuthenticateAsClientAsync(options, ct).ConfigureAwait(false);
                if (!certOk)
                {
                    throw new AuthenticationException("Peer display certificate is not trusted.");
                }
                return new DisplayControlChannel(tcp, ssl, capturedFp, matched);
            }
            catch
            {
                ssl.Dispose();
                tcp.Dispose();
                throw;
            }
        }

        public static async Task<DisplayControlChannel> AuthenticateAsServerAsync(
            TcpClient tcp,
            X509Certificate2 localCert,
            DisplayTrustStore trustStore,
            bool allowUnpairedForPairing,
            CancellationToken ct = default)
        {
            tcp.NoDelay = true;
            string capturedFp = string.Empty;
            DisplayTrustedDevice? matched = null;
            bool certOk = false;

            var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (sender, cert, chain, errors) =>
            {
                if (cert == null) return false;
                using var cert2 = cert is X509Certificate2 c2 ? new X509Certificate2(c2) : new X509Certificate2(cert);
                capturedFp = DisplayTrustStore.NormalizeFingerprint(FingerprintHelper.ComputeSha256Fingerprint(cert2));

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
                    throw new AuthenticationException("Client display certificate is not paired.");
                }
                return new DisplayControlChannel(tcp, ssl, capturedFp, matched);
            }
            catch
            {
                ssl.Dispose();
                tcp.Dispose();
                throw;
            }
        }

        public async Task SendAsync<T>(string type, T payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, string? sessionId = null, CancellationToken ct = default)
        {
            var env = DisplayProtocolCodec.PackEnvelope(type, payload, typeInfo, sessionId);
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await DisplayProtocolCodec.WriteEnvelopeAsync(_ssl, env, ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public Task<DisplayControlEnvelope?> ReceiveAsync(CancellationToken ct = default)
        {
            return DisplayProtocolCodec.ReadEnvelopeAsync(_ssl, ct);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _ssl.Dispose(); } catch { }
            try { _tcp.Dispose(); } catch { }
            try { _writeLock.Dispose(); } catch { }
        }
    }
}
