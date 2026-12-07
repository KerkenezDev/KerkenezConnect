using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace KerkenezConnect.Cryptography
{
    public static class FingerprintHelper
    {
        public static string ComputeSha256Fingerprint(X509Certificate cert)
        {
            byte[] hash = cert.GetCertHash(HashAlgorithmName.SHA256);
            return BitConverter.ToString(hash).Replace("-", ":").ToLowerInvariant();
        }

        public static string NormalizeFingerprint(string fingerprint)
        {
            return fingerprint.Replace("-", "").Replace(":", "").Trim().ToLowerInvariant();
        }

        public static bool FingerprintsMatch(string fp1, string fp2)
        {
            return string.Equals(NormalizeFingerprint(fp1), NormalizeFingerprint(fp2), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Computes the 8-character verification key matching KDE Connect protocol v8 specification.
        /// SHA-256(max(ourPubKey, theirPubKey) + min(ourPubKey, theirPubKey) + ASCII(timestamp))[0..8].
        /// </summary>
        public static string ComputeVerificationKey(X509Certificate2 localCert, X509Certificate2 remoteCert, long? timestamp = null)
        {
            try
            {
                byte[] a = localCert.PublicKey.ExportSubjectPublicKeyInfo();
                byte[] b = remoteCert.PublicKey.ExportSubjectPublicKeyInfo();

                // Swap if a < b (lexicographical comparison)
                if (CompareByteArrays(a, b) < 0)
                {
                    (a, b) = (b, a);
                }

                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                sha256.AppendData(a);
                sha256.AppendData(b);

                if (timestamp.HasValue && timestamp.Value > 0)
                {
                    byte[] tsBytes = System.Text.Encoding.ASCII.GetBytes(timestamp.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    sha256.AppendData(tsBytes);
                }

                byte[] hash = sha256.GetHashAndReset();
                string hex = Convert.ToHexString(hash);
                string key = hex.Substring(0, 8).ToUpperInvariant();
                return $"{key.Substring(0, 4)}-{key.Substring(4, 4)}";
            }
            catch
            {
                string fp = ComputeSha256Fingerprint(remoteCert).Replace(":", "").ToUpperInvariant();
                return fp.Length >= 8 ? $"{fp.Substring(0, 4)}-{fp.Substring(4, 4)}" : "PAIR-AUTH";
            }
        }

        private static int CompareByteArrays(byte[] a, byte[] b)
        {
            int len = Math.Min(a.Length, b.Length);
            for (int i = 0; i < len; i++)
            {
                int cmp = a[i].CompareTo(b[i]);
                if (cmp != 0) return cmp;
            }
            return a.Length.CompareTo(b.Length);
        }
    }
}
