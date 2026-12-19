using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace KerkenezConnect.Services.NearbyShare.QuickShare
{
    /// <summary>
    /// Clean-room implementation of Google's UKEY2 3-step authenticated ECDH P-256 handshake
    /// (Apache-2.0 google/ukey2 specification) using 100% .NET 10 BCL cryptography.
    /// </summary>
    internal sealed class Ukey2Session : IDisposable
    {
        private static readonly byte[] AuthSalt = Encoding.UTF8.GetBytes("UKEY2 v1 auth");
        private static readonly byte[] NextSalt = Encoding.UTF8.GetBytes("UKEY2 v1 next");
        private static readonly byte[] D2DSalt = SHA256.HashData(Encoding.UTF8.GetBytes("D2D"));
        private static readonly byte[] ClientInfoBytes = Encoding.UTF8.GetBytes("client");
        private static readonly byte[] ServerInfoBytes = Encoding.UTF8.GetBytes("server");

        private readonly bool _isInitiator;
        private ECDiffieHellman? _ecdh;
        private byte[]? _rawMessage1;
        private byte[]? _rawMessage2;
        private byte[]? _rawMessage3;
        private byte[]? _expectedCommitment;
        private byte[]? _derivedSecretKey;
        private bool _disposed;

        public byte[]? AuthString { get; private set; }
        public string? FourDigitPin { get; private set; }

        private Ukey2Session(bool isInitiator)
        {
            _isInitiator = isInitiator;
        }

        public static Ukey2Session CreateInitiator() => new(isInitiator: true);
        public static Ukey2Session CreateResponder() => new(isInitiator: false);

        /// <summary>
        /// Exact Google Nearby ByteUtils.ToFourDigitString(auth_string[0..5]) implementation
        /// matching google/nearby/internal/platform/byte_utils.cc.
        /// </summary>
        public static string ComputeFourDigitPin(ReadOnlySpan<byte> authBytes5)
        {
            const int hashBasePrime = 9973;
            const int hashBaseMultiplier = 31;

            int multiplier = 1;
            int hashCode = 0;

            int len = Math.Min(5, authBytes5.Length);
            for (int i = 0; i < len; i++)
            {
                int signedByte = (sbyte)authBytes5[i];
                hashCode = (hashCode + signedByte * multiplier) % hashBasePrime;
                multiplier = (multiplier * hashBaseMultiplier) % hashBasePrime;
            }

            return Math.Abs(hashCode).ToString("D4", CultureInfo.InvariantCulture);
        }

        // ==================== Initiator Flow ====================
        public byte[] CreateClientInit()
        {
            if (!_isInitiator) throw new InvalidOperationException("CreateClientInit is only valid for initiator.");

            _ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            byte[] ourGenericPub = ExportOurGenericPublicKey(_ecdh);

            byte[] clientFinishedInner = QuickShareFrames.EncodeUkey2ClientFinished(ourGenericPub);
            _rawMessage3 = QuickShareFrames.EncodeUkey2Message(QuickShareFrames.Ukey2TypeClientFinish, clientFinishedInner);

            byte[] commitment = SHA512.HashData(_rawMessage3);
            byte[] random32 = RandomNumberGenerator.GetBytes(32);

            byte[] clientInitInner = QuickShareFrames.EncodeUkey2ClientInit(
                version: 1,
                random32,
                QuickShareFrames.Ukey2CipherP256Sha512,
                commitment,
                QuickShareFrames.Ukey2NextProtocol);

            _rawMessage1 = QuickShareFrames.EncodeUkey2Message(QuickShareFrames.Ukey2TypeClientInit, clientInitInner);
            return _rawMessage1;
        }

        public void ProcessServerInit(byte[] rawMessage2)
        {
            if (!_isInitiator) throw new InvalidOperationException("ProcessServerInit is only valid for initiator.");
            if (_ecdh == null || _rawMessage1 == null) throw new InvalidOperationException("CreateClientInit must be called first.");

            var (msgType, msgData) = QuickShareFrames.DecodeUkey2Message(rawMessage2);
            if (msgType == QuickShareFrames.Ukey2TypeAlert)
            {
                var (alertType, err) = QuickShareFrames.DecodeUkey2Alert(msgData);
                throw new CryptographicException($"Peer sent UKEY2 alert {alertType}: {err}");
            }
            if (msgType != QuickShareFrames.Ukey2TypeServerInit)
            {
                throw new CryptographicException($"Expected UKEY2 SERVER_INIT (3), got {msgType}.");
            }

            var serverInit = QuickShareFrames.DecodeUkey2ServerInit(msgData);
            if (serverInit.Version != 1 ||
                serverInit.Random.Length != 32 ||
                serverInit.Cipher != QuickShareFrames.Ukey2CipherP256Sha512 ||
                serverInit.PublicKeyBytes.Length == 0)
            {
                throw new CryptographicException("Invalid UKEY2 ServerInit parameters.");
            }

            _rawMessage2 = rawMessage2;
            DeriveSharedSecretAndAuthString(serverInit.PublicKeyBytes);
        }

        public byte[] GetClientFinished()
        {
            if (!_isInitiator || _rawMessage3 == null) throw new InvalidOperationException("ClientFinished is not ready.");
            return _rawMessage3;
        }

        // ==================== Responder Flow ====================
        public void ProcessClientInit(byte[] rawMessage1)
        {
            if (_isInitiator) throw new InvalidOperationException("ProcessClientInit is only valid for responder.");

            var (msgType, msgData) = QuickShareFrames.DecodeUkey2Message(rawMessage1);
            if (msgType != QuickShareFrames.Ukey2TypeClientInit)
            {
                throw new CryptographicException($"Expected UKEY2 CLIENT_INIT (2), got {msgType}.");
            }

            var clientInit = QuickShareFrames.DecodeUkey2ClientInit(msgData);
            if (clientInit.Version < 1 ||
                clientInit.Random.Length != 32 ||
                !string.Equals(clientInit.NextProtocol, QuickShareFrames.Ukey2NextProtocol, StringComparison.Ordinal))
            {
                throw new CryptographicException("Unsupported or invalid UKEY2 ClientInit.");
            }

            if (!clientInit.Commitments.TryGetValue(QuickShareFrames.Ukey2CipherP256Sha512, out var commitment) ||
                commitment.Length != 64)
            {
                throw new CryptographicException("ClientInit missing valid P256_SHA512 commitment.");
            }

            _rawMessage1 = rawMessage1;
            _expectedCommitment = commitment;
        }

        public byte[] CreateServerInit()
        {
            if (_isInitiator || _rawMessage1 == null) throw new InvalidOperationException("ProcessClientInit must be called first.");

            _ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            byte[] ourGenericPub = ExportOurGenericPublicKey(_ecdh);
            byte[] random32 = RandomNumberGenerator.GetBytes(32);

            byte[] serverInitInner = QuickShareFrames.EncodeUkey2ServerInit(
                version: 1,
                random32,
                QuickShareFrames.Ukey2CipherP256Sha512,
                ourGenericPub);

            _rawMessage2 = QuickShareFrames.EncodeUkey2Message(QuickShareFrames.Ukey2TypeServerInit, serverInitInner);
            return _rawMessage2;
        }

        public void ProcessClientFinished(byte[] rawMessage3)
        {
            if (_isInitiator) throw new InvalidOperationException("ProcessClientFinished is only valid for responder.");
            if (_expectedCommitment == null || _rawMessage1 == null || _rawMessage2 == null || _ecdh == null)
            {
                throw new InvalidOperationException("UKEY2 responder state incomplete.");
            }

            // CRITICAL: Verify SHA-512 commitment in constant time BEFORE parsing ClientFinished or deriving keys.
            byte[] actualCommitment = SHA512.HashData(rawMessage3);
            if (!CryptographicOperations.FixedTimeEquals(_expectedCommitment, actualCommitment))
            {
                throw new CryptographicException("UKEY2 ClientFinished commitment verification failed.");
            }

            var (msgType, msgData) = QuickShareFrames.DecodeUkey2Message(rawMessage3);
            if (msgType != QuickShareFrames.Ukey2TypeClientFinish)
            {
                throw new CryptographicException($"Expected UKEY2 CLIENT_FINISH (4), got {msgType}.");
            }

            byte[] peerPublicKeyBytes = QuickShareFrames.DecodeUkey2ClientFinished(msgData);
            _rawMessage3 = rawMessage3;
            DeriveSharedSecretAndAuthString(peerPublicKeyBytes);
        }

        // ==================== Final Context Derivation ====================
        public D2DConnectionContext ToConnectionContext()
        {
            if (_derivedSecretKey == null || _rawMessage1 == null || _rawMessage2 == null)
            {
                throw new InvalidOperationException("UKEY2 handshake is not complete.");
            }

            byte[] info = Concat(_rawMessage1, _rawMessage2);
            byte[] nextProtocolKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, _derivedSecretKey, 32, NextSalt, info);
            byte[] clientKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, nextProtocolKey, 32, D2DSalt, ClientInfoBytes);
            byte[] serverKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, nextProtocolKey, 32, D2DSalt, ServerInfoBytes);

            return _isInitiator
                ? new D2DConnectionContext(encodeMasterKey: clientKey, decodeMasterKey: serverKey)
                : new D2DConnectionContext(encodeMasterKey: serverKey, decodeMasterKey: clientKey);
        }

        private void DeriveSharedSecretAndAuthString(byte[] peerGenericPublicKeyBytes)
        {
            if (_ecdh == null || _rawMessage1 == null || _rawMessage2 == null)
            {
                throw new InvalidOperationException("UKEY2 state missing keypair or transcript.");
            }

            var (x32, y32) = QuickShareFrames.DecodeEcP256GenericPublicKey(peerGenericPublicKeyBytes);
            using var peerEcdh = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = x32, Y = y32 }
            });

            // Matches Google's EnrollmentCryptoOps.doKeyAgreement: SHA-256(ECDH_shared_secret_X)
            _derivedSecretKey = _ecdh.DeriveKeyFromHash(peerEcdh.PublicKey, HashAlgorithmName.SHA256);

            byte[] info = Concat(_rawMessage1, _rawMessage2);
            byte[] fullAuth = HKDF.DeriveKey(HashAlgorithmName.SHA256, _derivedSecretKey, 32, AuthSalt, info);
            AuthString = fullAuth;
            FourDigitPin = ComputeFourDigitPin(fullAuth.AsSpan(0, 5));
        }

        private static byte[] ExportOurGenericPublicKey(ECDiffieHellman ecdh)
        {
            var parameters = ecdh.ExportParameters(includePrivateParameters: false);
            if (parameters.Q.X == null || parameters.Q.Y == null)
            {
                throw new CryptographicException("Failed to export P-256 public key coordinates.");
            }
            return QuickShareFrames.EncodeEcP256GenericPublicKey(parameters.Q.X, parameters.Q.Y);
        }

        private static byte[] Concat(byte[] a, byte[] b)
        {
            byte[] result = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, result, 0, a.Length);
            Buffer.BlockCopy(b, 0, result, a.Length, b.Length);
            return result;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _ecdh?.Dispose();
            _ecdh = null;
        }
    }
}
