using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace KerkenezConnect.Services.NearbyShare.QuickShare
{
    /// <summary>
    /// Clean-room implementation of Google's UKEY2 D2DConnectionContextV1 (Encrypt-then-MAC
    /// SecureMessage using AES-256-CBC + PKCS7 and HMAC-SHA256 with monotonic sequence checks).
    /// Always verifies HMAC-SHA256 in constant time BEFORE attempting AES decryption.
    /// </summary>
    internal sealed class D2DConnectionContext
    {
        private static readonly byte[] SecureMessageSalt = SHA256.HashData(Encoding.UTF8.GetBytes("SecureMessage"));
        private static readonly byte[] EncPurposeBytes = Encoding.UTF8.GetBytes($"ENC:{QuickShareFrames.EncSchemeAes256Cbc}");
        private static readonly byte[] SigPurposeBytes = Encoding.UTF8.GetBytes($"SIG:{QuickShareFrames.SigSchemeHmacSha256}");
        private static readonly byte[] D2DGcmMetadataBytes = QuickShareFrames.EncodeGcmMetadata(QuickShareFrames.GcmMetadataTypeD2DMessage, 1);

        private readonly byte[] _encodeEncKey;
        private readonly byte[] _encodeSigKey;
        private readonly byte[] _decodeEncKey;
        private readonly byte[] _decodeSigKey;
        private readonly object _encodeLock = new();
        private readonly object _decodeLock = new();
        private int _encodeSeq;
        private int _decodeSeq;

        public D2DConnectionContext(byte[] encodeMasterKey, byte[] decodeMasterKey)
        {
            _encodeEncKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, encodeMasterKey, 32, SecureMessageSalt, EncPurposeBytes);
            _encodeSigKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, encodeMasterKey, 32, SecureMessageSalt, SigPurposeBytes);
            _decodeEncKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, decodeMasterKey, 32, SecureMessageSalt, EncPurposeBytes);
            _decodeSigKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, decodeMasterKey, 32, SecureMessageSalt, SigPurposeBytes);
        }

        public byte[] EncodeMessage(ReadOnlySpan<byte> payload)
        {
            int seq;
            lock (_encodeLock)
            {
                seq = ++_encodeSeq;
            }

            byte[] d2dBytes = QuickShareFrames.EncodeDeviceToDeviceMessage(payload, seq);
            byte[] iv = RandomNumberGenerator.GetBytes(16);

            byte[] ciphertext;
            using (var aes = Aes.Create())
            {
                aes.KeySize = 256;
                aes.Key = _encodeEncKey;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                ciphertext = aes.EncryptCbc(d2dBytes, iv, PaddingMode.PKCS7);
            }

            byte[] headerBytes = QuickShareFrames.EncodeHeader(
                QuickShareFrames.SigSchemeHmacSha256,
                QuickShareFrames.EncSchemeAes256Cbc,
                iv,
                D2DGcmMetadataBytes);

            byte[] headerAndBody = QuickShareFrames.EncodeHeaderAndBody(headerBytes, ciphertext);
            byte[] signature = HMACSHA256.HashData(_encodeSigKey, headerAndBody);
            return QuickShareFrames.EncodeSecureMessage(headerAndBody, signature);
        }

        public byte[] DecodeMessage(ReadOnlyMemory<byte> secureMessageBytes)
        {
            var (headerAndBody, signature) = QuickShareFrames.DecodeSecureMessage(secureMessageBytes);
            if (headerAndBody.IsEmpty || signature.IsEmpty)
            {
                throw new CryptographicException("Invalid SecureMessage framing.");
            }

            // CRITICAL: Verify HMAC-SHA256 in constant time BEFORE parsing HeaderAndBody or decrypting.
            byte[] expectedMac = HMACSHA256.HashData(_decodeSigKey, headerAndBody.Span);
            if (signature.Length != expectedMac.Length ||
                !CryptographicOperations.FixedTimeEquals(expectedMac, signature.Span))
            {
                throw new CryptographicException("SecureMessage HMAC verification failed.");
            }

            var (headerBytes, ciphertextBytes) = QuickShareFrames.DecodeHeaderAndBody(headerAndBody);
            var header = QuickShareFrames.DecodeHeader(headerBytes);
            if (header.SigScheme != QuickShareFrames.SigSchemeHmacSha256 ||
                header.EncScheme != QuickShareFrames.EncSchemeAes256Cbc ||
                header.Iv.Length != 16)
            {
                throw new CryptographicException("Unsupported SecureMessage header schemes or invalid IV.");
            }

            var (metaType, metaVersion) = QuickShareFrames.DecodeGcmMetadata(header.PublicMetadata);
            if (metaType != QuickShareFrames.GcmMetadataTypeD2DMessage || metaVersion > 1)
            {
                throw new CryptographicException($"Unexpected GcmMetadata (type={metaType}, version={metaVersion}).");
            }

            byte[] plaintext;
            using (var aes = Aes.Create())
            {
                aes.KeySize = 256;
                aes.Key = _decodeEncKey;
                aes.IV = header.Iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                plaintext = aes.DecryptCbc(ciphertextBytes.Span, header.Iv, PaddingMode.PKCS7);
            }

            var (messageBytes, seqNumber) = QuickShareFrames.DecodeDeviceToDeviceMessage(plaintext);

            lock (_decodeLock)
            {
                int expectedSeq = _decodeSeq + 1;
                if (seqNumber != expectedSeq)
                {
                    throw new CryptographicException($"Replayed or out-of-order D2D sequence number (got {seqNumber}, expected {expectedSeq}).");
                }
                _decodeSeq = expectedSeq;
            }

            return messageBytes;
        }
    }
}
