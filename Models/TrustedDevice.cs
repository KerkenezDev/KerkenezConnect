using System;
using System.Text.Json.Serialization;

namespace KerkenezConnect.Models
{
    public class TrustedDevice
    {
        [JsonPropertyName("deviceId")]
        public string DeviceId { get; set; } = string.Empty;

        [JsonPropertyName("deviceName")]
        public string DeviceName { get; set; } = string.Empty;

        [JsonPropertyName("deviceType")]
        public string DeviceType { get; set; } = "phone";

        [JsonPropertyName("certificateSha256")]
        public string CertificateSha256 { get; set; } = string.Empty;

        [JsonPropertyName("isPaired")]
        public bool IsPaired { get; set; } = false;

        [JsonPropertyName("lastSeen")]
        public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.UtcNow;

        [JsonPropertyName("lastKnownIp")]
        public string LastKnownIp { get; set; } = string.Empty;

        [JsonPropertyName("lastKnownTcpPort")]
        public int LastKnownTcpPort { get; set; } = 1716;

        [JsonPropertyName("lastBatteryPercent")]
        public int LastBatteryPercent { get; set; } = -1;

        [JsonPropertyName("isCharging")]
        public bool IsCharging { get; set; } = false;

        // Per-Device Notification & Feature Settings
        [JsonPropertyName("enableNotifications")]
        public bool EnableNotifications { get; set; } = true;

        [JsonPropertyName("showDesktopNotifications")]
        public bool ShowDesktopNotifications { get; set; } = true;

        [JsonPropertyName("quietNotifications")]
        public bool QuietNotifications { get; set; } = false;

        [JsonPropertyName("persistentNotifications")]
        public bool PersistentNotifications { get; set; } = false;

        [JsonPropertyName("enableClipboardSync")]
        public bool EnableClipboardSync { get; set; } = true;

        [JsonPropertyName("enableBatteryAlerts")]
        public bool EnableBatteryAlerts { get; set; } = true;

        [JsonPropertyName("pauseMediaOnCalls")]
        public bool PauseMediaOnCalls { get; set; } = true;

        [JsonPropertyName("enableContactsSync")]
        public bool EnableContactsSync { get; set; } = true;
    }
}
