using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services
{
    /// <summary>
    /// DPAPI-encrypted per-device contacts cache stored under %APPDATA%\Kerkenez\connect\contacts\.
    /// Never stored in runtime_state.json so frequent daemon ticks stay tiny and zero plaintext sits on disk.
    /// </summary>
    public class ContactsStoreService
    {
        private static readonly byte[] ContactsEntropy = Encoding.UTF8.GetBytes("Kerkenez.Connect.Contacts.v1");
        private readonly string _contactsFolder;
        private readonly object _fileLock = new();

        public string ContactsFolder => _contactsFolder;

        public ContactsStoreService(string? contactsFolderOverride = null)
        {
            _contactsFolder = string.IsNullOrWhiteSpace(contactsFolderOverride)
                ? Path.Combine(ConfigService.AppDataFolder, "contacts")
                : contactsFolderOverride;
        }

        public string GetCacheFilePath(string deviceId)
        {
            string normalized = (deviceId ?? string.Empty).Trim().ToLowerInvariant();
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
            string hex16 = Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
            return Path.Combine(_contactsFolder, $"contacts_{hex16}.dat");
        }

        public bool SaveContacts(DeviceContactsCache cache)
        {
            if (cache == null || string.IsNullOrWhiteSpace(cache.DeviceId))
                return false;

            try
            {
                string path = GetCacheFilePath(cache.DeviceId);
                string json = JsonSerializer.Serialize(cache, ConnectJsonContext.Default.DeviceContactsCache);
                byte[] plainBytes = Encoding.UTF8.GetBytes(json);
                byte[] cipherBytes = ProtectedData.Protect(plainBytes, ContactsEntropy, DataProtectionScope.CurrentUser);

                lock (_fileLock)
                {
                    if (!Directory.Exists(_contactsFolder))
                    {
                        Directory.CreateDirectory(_contactsFolder);
                    }

                    string tmpPath = path + ".tmp";
                    File.WriteAllBytes(tmpPath, cipherBytes);
                    File.Move(tmpPath, path, overwrite: true);
                }

                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ContactsStoreService] SaveContacts error: {ex.Message}");
                return false;
            }
        }

        public DeviceContactsCache? LoadContacts(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId))
                return null;

            try
            {
                string path = GetCacheFilePath(deviceId);
                if (!File.Exists(path))
                    return null;

                byte[]? cipherBytes = null;
                lock (_fileLock)
                {
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        try
                        {
                            cipherBytes = File.ReadAllBytes(path);
                            break;
                        }
                        catch (IOException) when (attempt < 2)
                        {
                            Thread.Sleep(20);
                        }
                    }
                }

                if (cipherBytes == null || cipherBytes.Length == 0)
                    return null;

                byte[] plainBytes = ProtectedData.Unprotect(cipherBytes, ContactsEntropy, DataProtectionScope.CurrentUser);
                if (plainBytes.Length == 0)
                    return null;

                string json = Encoding.UTF8.GetString(plainBytes);
                return JsonSerializer.Deserialize(json, ConnectJsonContext.Default.DeviceContactsCache);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ContactsStoreService] LoadContacts error: {ex.Message}");
                return null;
            }
        }

        public bool DeleteContacts(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId))
                return false;

            try
            {
                string path = GetCacheFilePath(deviceId);
                lock (_fileLock)
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ContactsStoreService] DeleteContacts error: {ex.Message}");
            }

            return false;
        }
    }
}
