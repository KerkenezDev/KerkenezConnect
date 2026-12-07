using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace KerkenezConnect.Cryptography
{
    public class CertificateService
    {
        private readonly string _storageDir;
        private readonly string _pfxFilePath;
        private readonly string _keyFilePath;
        private X509Certificate2? _certificate;

        public X509Certificate2 Certificate => _certificate ?? throw new InvalidOperationException("Certificate is not initialized.");
        public string CertificateSha256Fingerprint => FingerprintHelper.ComputeSha256Fingerprint(Certificate);

        public CertificateService(string storageDir)
        {
            _storageDir = storageDir;
            _pfxFilePath = Path.Combine(_storageDir, "device.pfx");
            _keyFilePath = Path.Combine(_storageDir, "device.key.dpapi");
        }

        public X509Certificate2 InitializeOrLoad(string deviceId)
        {
            try
            {
                if (Directory.Exists(_storageDir) && File.Exists(_pfxFilePath) && File.Exists(_keyFilePath))
                {
                    byte[] encryptedKey = File.ReadAllBytes(_keyFilePath);
                    byte[] pfxBytes = File.ReadAllBytes(_pfxFilePath);
                    byte[] plainKeyBytes = ProtectedData.Unprotect(encryptedKey, null, DataProtectionScope.CurrentUser);
                    string password = Encoding.UTF8.GetString(plainKeyBytes);

                    _certificate = X509CertificateLoader.LoadPkcs12(pfxBytes, password, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet);
                    return _certificate;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[CertificateService] Failed loading existing certificate: {ex.Message}. Recreating...");
            }

            // Generate new certificate matching KDE Connect specifications
            _certificate = GenerateCertificate(deviceId);
            SaveCertificate(_certificate);
            return _certificate;
        }

        private X509Certificate2 GenerateCertificate(string deviceId)
        {
            using var rsa = RSA.Create(2048);
            var subject = new X500DistinguishedName($"CN={deviceId}, OU=KerkenezConnect, O=Kerkenez");
            var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            // Key usage: DigitalSignature, KeyEncipherment
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));

            // Enhanced key usage: Server Auth, Client Auth
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection
                {
                    new Oid("1.3.6.1.5.5.7.3.1"), // Server Authentication
                    new Oid("1.3.6.1.5.5.7.3.2")  // Client Authentication
                }, false));

            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

            var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
            var notAfter = notBefore.AddYears(25);

            using var certWithPrivateKey = request.CreateSelfSigned(notBefore, notAfter);

            // Export as PKCS12 / PFX
            string randomPassword = Guid.NewGuid().ToString("N");
            byte[] pfxBytes = certWithPrivateKey.Export(X509ContentType.Pfx, randomPassword);

            return X509CertificateLoader.LoadPkcs12(pfxBytes, randomPassword, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet);
        }

        private void SaveCertificate(X509Certificate2 certificate)
        {
            try
            {
                if (!Directory.Exists(_storageDir))
                {
                    Directory.CreateDirectory(_storageDir);
                }

                string randomPassword = Guid.NewGuid().ToString("N");
                byte[] pfxBytes = certificate.Export(X509ContentType.Pfx, randomPassword);
                byte[] encryptedPassword = ProtectedData.Protect(Encoding.UTF8.GetBytes(randomPassword), null, DataProtectionScope.CurrentUser);

                File.WriteAllBytes(_pfxFilePath, pfxBytes);
                File.WriteAllBytes(_keyFilePath, encryptedPassword);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[CertificateService] Failed to save certificate: {ex.Message}");
            }
        }
    }
}
