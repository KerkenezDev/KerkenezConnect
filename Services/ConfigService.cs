using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services
{
    public class ConfigService
    {
        public static readonly string SuiteFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Kerkenez");

        public static readonly string AppDataFolder = Path.Combine(SuiteFolder, "connect");

        public static readonly string ConfigFilePath = Path.Combine(AppDataFolder, "config.json");
        public static readonly string DevicesDatFilePath = Path.Combine(AppDataFolder, "devices.dat");
        public static readonly string LegacyDevicesJsonFilePath = Path.Combine(AppDataFolder, "devices.json");
        public static string DevicesFilePath => DevicesDatFilePath;
        public static readonly string CertificateFolder = Path.Combine(AppDataFolder, "certificate");

        private static readonly byte[] DevicesEntropy = Encoding.UTF8.GetBytes("Kerkenez.Connect.Devices.v1");
        private static readonly object _configFileLock = new();
        private static readonly object _devicesFileLock = new();

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            TypeInfoResolver = ConnectJsonContext.Default
        };

        public AppSettings Settings { get; private set; }
        public event Action? SettingsChanged;
        public bool IsFirstRun { get; private set; }

        public ConfigService()
        {
            IsFirstRun = !File.Exists(ConfigFilePath);
            EnsureDirectories();
            Settings = LoadConfig();
        }

        private static void EnsureDirectories()
        {
            try
            {
                if (!Directory.Exists(SuiteFolder)) Directory.CreateDirectory(SuiteFolder);
                if (!Directory.Exists(AppDataFolder)) Directory.CreateDirectory(AppDataFolder);
                if (!Directory.Exists(CertificateFolder)) Directory.CreateDirectory(CertificateFolder);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ConfigService] EnsureDirectories error: {ex.Message}");
            }
        }

        public AppSettings LoadConfig()
        {
            bool fileExists = false;
            try
            {
                EnsureDirectories();
                lock (_configFileLock)
                {
                    fileExists = File.Exists(ConfigFilePath);
                    if (fileExists)
                    {
                        for (int attempt = 0; attempt < 3; attempt++)
                        {
                            try
                            {
                                string json = File.ReadAllText(ConfigFilePath);
                                var loaded = JsonSerializer.Deserialize(json, ConnectJsonContext.Default.AppSettings);
                                if (loaded != null)
                                {
                                    Settings = HealSettings(loaded);
                                    return Settings;
                                }
                                break;
                            }
                            catch (IOException) when (attempt < 2)
                            {
                                Thread.Sleep(20);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ConfigService] LoadConfig error: {ex.Message}");
            }

            // Never overwrite an existing config.json on a transient read/IO failure
            if (fileExists && Settings != null)
            {
                return Settings;
            }

            var defaults = AppSettings.CreateDefault();
            if (!fileExists)
            {
                SaveConfig(defaults);
            }
            Settings = defaults;
            return defaults;
        }

        public bool ReloadFromDisk()
        {
            try
            {
                EnsureDirectories();
                lock (_configFileLock)
                {
                    if (!File.Exists(ConfigFilePath))
                    {
                        return false;
                    }

                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        try
                        {
                            string json = File.ReadAllText(ConfigFilePath);
                            var loaded = JsonSerializer.Deserialize(json, ConnectJsonContext.Default.AppSettings);
                            if (loaded != null)
                            {
                                Settings = HealSettings(loaded);
                                SettingsChanged?.Invoke();
                                return true;
                            }
                            return false;
                        }
                        catch (IOException) when (attempt < 2)
                        {
                            Thread.Sleep(20);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ConfigService] ReloadFromDisk error: {ex.Message}");
            }

            return false;
        }

        private static AppSettings HealSettings(AppSettings s)
        {
            if (string.IsNullOrWhiteSpace(s.DeviceId)) s.DeviceId = Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(s.DeviceName)) s.DeviceName = Environment.MachineName;
            if (string.IsNullOrWhiteSpace(s.DeviceType)) s.DeviceType = "desktop";
            if (s.UdpPort <= 0) s.UdpPort = 1716;
            if (s.TcpPort <= 0) s.TcpPort = 1716;
            if (s.DiscoveryIntervalSeconds <= 0) s.DiscoveryIntervalSeconds = 20;
            if (s.LowBatteryAlertThreshold <= 0 || s.LowBatteryAlertThreshold > 90) s.LowBatteryAlertThreshold = 15;
            if (s.WindowWidthScale <= 0.1 || s.WindowWidthScale > 1.0) s.WindowWidthScale = 0.60;
            if (s.WindowHeightScale <= 0.1 || s.WindowHeightScale > 1.0) s.WindowHeightScale = 0.56;
            if (s.SharedRightPaneWidth < 200 || s.SharedRightPaneWidth > 2000) s.SharedRightPaneWidth = 520;
            if (s.DisplayControlPort < 1024 || s.DisplayControlPort > 65535) s.DisplayControlPort = 1760;
            if (string.IsNullOrWhiteSpace(s.DisplayPreferredCodec)) s.DisplayPreferredCodec = "auto";
            if (string.IsNullOrWhiteSpace(s.DisplayQualityPreset)) s.DisplayQualityPreset = "balanced";

            if (s.CustomDevices == null)
            {
                s.CustomDevices = new();
            }
            else
            {
                var normalized = new List<string>(s.CustomDevices.Count);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in s.CustomDevices)
                {
                    if (TryNormalizeCustomEndpoint(entry, s.TcpPort, out string cleanEntry) && seen.Add(cleanEntry))
                    {
                        normalized.Add(cleanEntry);
                    }
                }
                s.CustomDevices = normalized;
            }

            if (string.IsNullOrWhiteSpace(s.IncomingFilesPath)) s.IncomingFilesPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            return s;
        }

        public static bool TryParseCustomEndpoint(string? input, int defaultPort, out IPAddress ipAddress, out int port)
        {
            ipAddress = IPAddress.None;
            port = defaultPort > 0 ? defaultPort : 1716;

            if (string.IsNullOrWhiteSpace(input)) return false;

            string raw = input.Trim();
            int colonIdx = raw.LastIndexOf(':');
            if (colonIdx > 0 && raw.IndexOf(':') == colonIdx) // IPv4:Port
            {
                string ipPart = raw.Substring(0, colonIdx).Trim();
                string portPart = raw.Substring(colonIdx + 1).Trim();
                if (IPAddress.TryParse(ipPart, out var parsedIp) &&
                    parsedIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                    int.TryParse(portPart, out int parsedPort) &&
                    parsedPort >= 1 && parsedPort <= 65535)
                {
                    ipAddress = parsedIp;
                    port = parsedPort;
                    return true;
                }
                return false;
            }

            if (IPAddress.TryParse(raw, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                ipAddress = ip;
                return true;
            }

            return false;
        }

        public static bool TryNormalizeCustomEndpoint(string? input, int defaultPort, out string normalized)
        {
            normalized = string.Empty;
            if (!TryParseCustomEndpoint(input, defaultPort, out var ip, out int port))
                return false;

            int effectivePort = port > 0 ? port : (defaultPort > 0 ? defaultPort : 1716);
            normalized = $"{ip}:{effectivePort}";
            return true;
        }

        /// <summary>
        /// Adds and persists a custom static IP (or IP:Port) into Settings.CustomDevices if not already present.
        /// Supports multiple ports on the same IP (e.g. 192.168.3.1:1716 and 192.168.3.1:1717).
        /// </summary>
        public bool AddCustomDeviceIp(string? rawInput, out IPAddress ipAddress, out int port, out string normalizedEntry)
        {
            normalizedEntry = string.Empty;
            int defaultPort = Settings.TcpPort > 0 ? Settings.TcpPort : 1716;
            if (!TryParseCustomEndpoint(rawInput, defaultPort, out ipAddress, out port))
                return false;

            normalizedEntry = $"{ipAddress}:{port}";

            Settings.CustomDevices ??= new List<string>();
            bool exists = false;
            for (int i = 0; i < Settings.CustomDevices.Count; i++)
            {
                if (TryParseCustomEndpoint(Settings.CustomDevices[i], defaultPort, out var existingIp, out int existingPort) &&
                    existingIp.Equals(ipAddress) &&
                    existingPort == port)
                {
                    exists = true;
                    if (!string.Equals(Settings.CustomDevices[i], normalizedEntry, StringComparison.Ordinal))
                    {
                        Settings.CustomDevices[i] = normalizedEntry;
                        SaveConfig();
                    }
                    break;
                }
            }

            if (!exists)
            {
                Settings.CustomDevices.Add(normalizedEntry);
                SaveConfig();
            }

            return true;
        }

        /// <summary>
        /// Removes and persists removal of a custom static endpoint (IP or IP:Port) from Settings.CustomDevices.
        /// </summary>
        public bool RemoveCustomDeviceIp(string? rawInput)
        {
            if (string.IsNullOrWhiteSpace(rawInput) || Settings.CustomDevices == null || Settings.CustomDevices.Count == 0)
                return false;

            int defaultPort = Settings.TcpPort > 0 ? Settings.TcpPort : 1716;
            string trimmed = rawInput.Trim();
            bool hasEndpoint = TryParseCustomEndpoint(trimmed, defaultPort, out var targetIp, out int targetPort);

            int removed = Settings.CustomDevices.RemoveAll(entry =>
            {
                if (string.Equals(entry?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (hasEndpoint &&
                    TryParseCustomEndpoint(entry, defaultPort, out var entryIp, out int entryPort) &&
                    entryIp.Equals(targetIp) &&
                    entryPort == targetPort)
                    return true;
                return false;
            });

            if (removed > 0)
            {
                SaveConfig();
                return true;
            }

            return false;
        }

        public void UpdateSharedRightPaneWidth(int width)
        {
            if (width < 150) return;
            if (Settings.SharedRightPaneWidth != width)
            {
                Settings.SharedRightPaneWidth = width;
                SaveConfig();
            }
        }

        public bool SaveConfig(AppSettings? settings = null)
        {
            try
            {
                EnsureDirectories();
                if (settings != null) Settings = settings;

                string json = JsonSerializer.Serialize(Settings, ConnectJsonContext.Default.AppSettings);
                lock (_configFileLock)
                {
                    string tmpPath = ConfigFilePath + ".tmp";
                    File.WriteAllText(tmpPath, json);
                    File.Move(tmpPath, ConfigFilePath, overwrite: true);
                }
                SettingsChanged?.Invoke();

                if (DaemonIpcService.IsUiSubprocess)
                {
                    var cmd = new DaemonIpcCommand { Command = "reload_config" };
                    if (!DaemonIpcService.SendCommandSync(cmd, 600))
                    {
                        DaemonIpcService.SendCommand(cmd);
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ConfigService] SaveConfig error: {ex.Message}");
                return false;
            }
        }

        public List<TrustedDevice> LoadTrustedDevices()
        {
            try
            {
                EnsureDirectories();

                // 1. Primary: Load DPAPI-encrypted devices.dat
                if (File.Exists(DevicesDatFilePath))
                {
                    try
                    {
                        byte[]? encryptedBytes = null;
                        lock (_devicesFileLock)
                        {
                            for (int attempt = 0; attempt < 3; attempt++)
                            {
                                try
                                {
                                    encryptedBytes = File.ReadAllBytes(DevicesDatFilePath);
                                    break;
                                }
                                catch (IOException) when (attempt < 2)
                                {
                                    Thread.Sleep(20);
                                }
                            }
                        }

                        if (encryptedBytes != null && encryptedBytes.Length > 0)
                        {
                            byte[]? plainBytes = null;

                            // Try with primary entropy
                            try
                            {
                                plainBytes = ProtectedData.Unprotect(encryptedBytes, DevicesEntropy, DataProtectionScope.CurrentUser);
                            }
                            catch
                            {
                                // Fallback without entropy in case written without entropy
                                plainBytes = ProtectedData.Unprotect(encryptedBytes, null, DataProtectionScope.CurrentUser);
                            }

                            if (plainBytes != null && plainBytes.Length > 0)
                            {
                                string json = Encoding.UTF8.GetString(plainBytes);
                                var list = JsonSerializer.Deserialize(json, ConnectJsonContext.Default.ListTrustedDevice);
                                if (list != null)
                                {
                                    // Clean up legacy plaintext file if still around
                                    if (File.Exists(LegacyDevicesJsonFilePath))
                                    {
                                        try { File.Delete(LegacyDevicesJsonFilePath); } catch { }
                                    }
                                    return list;
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[ConfigService] Error decrypting devices.dat: {ex.Message}");
                    }
                }

                // 2. Migration: Load legacy plaintext devices.json, encrypt into devices.dat, and delete plaintext file
                if (File.Exists(LegacyDevicesJsonFilePath))
                {
                    try
                    {
                        string json = File.ReadAllText(LegacyDevicesJsonFilePath);
                        var list = JsonSerializer.Deserialize(json, ConnectJsonContext.Default.ListTrustedDevice);
                        if (list != null)
                        {
                            // Encrypt and persist as devices.dat immediately
                            SaveTrustedDevices(list);
                            // Delete legacy plaintext file
                            try { File.Delete(LegacyDevicesJsonFilePath); } catch { }
                            return list;
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[ConfigService] Error migrating devices.json: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ConfigService] LoadTrustedDevices error: {ex.Message}");
            }

            return new List<TrustedDevice>();
        }

        public bool SaveTrustedDevices(List<TrustedDevice> devices)
        {
            try
            {
                EnsureDirectories();
                string json = JsonSerializer.Serialize(devices, ConnectJsonContext.Default.ListTrustedDevice);
                byte[] plainBytes = Encoding.UTF8.GetBytes(json);

                // Windows DPAPI encryption tied strictly to current user account
                byte[] cipherBytes = ProtectedData.Protect(plainBytes, DevicesEntropy, DataProtectionScope.CurrentUser);
                lock (_devicesFileLock)
                {
                    string tmpPath = DevicesDatFilePath + ".tmp";
                    File.WriteAllBytes(tmpPath, cipherBytes);
                    File.Move(tmpPath, DevicesDatFilePath, overwrite: true);
                }

                // Ensure plaintext devices.json is removed if present
                if (File.Exists(LegacyDevicesJsonFilePath))
                {
                    try { File.Delete(LegacyDevicesJsonFilePath); } catch { }
                }

                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ConfigService] SaveTrustedDevices error: {ex.Message}");
                return false;
            }
        }
    }
}
