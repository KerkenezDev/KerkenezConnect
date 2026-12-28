using System;
using System.Collections.Generic;
using System.IO;

namespace KerkenezConnect.Models
{
    public class AppSettings
    {
        // Identity
        public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
        public string DeviceName { get; set; } = Environment.MachineName;
        public string DeviceType { get; set; } = "desktop"; // "desktop", "laptop", "tablet"

        // Networking
        public int UdpPort { get; set; } = 1716;
        public int TcpPort { get; set; } = 1716;
        public int DiscoveryIntervalSeconds { get; set; } = 20;
        public List<string> CustomDevices { get; set; } = new(); // KDE Connect customDevices static IP list

        // Security & Pairing (KDE Connect parity)
        public bool RequirePairingConfirmation { get; set; } = true;
        public bool AutoAcceptTrustedDevices { get; set; } = false; // Safe default: require user confirmation!

        // Clipboard Settings (KDE Connect parity)
        public bool EnableClipboardSync { get; set; } = true;
        public bool SharePasswords { get; set; } = false; // KDE Connect sendPassword
        public int MaxClipboardFileSizeMB { get; set; } = 50; // KDE Connect maxClipboardFileSizeMB

        // Notification Mirroring (KDE Connect parity)
        public bool EnableNotificationMirroring { get; set; } = true;
        public bool SendDesktopNotifications { get; set; } = true;
        public bool QuietNotifications { get; set; } = false; // Global quiet mode: zero noise / silent notifications on PC

        // Telephony & Media (KDE Connect pausemusic parity)
        public bool PauseMediaDuringCalls { get; set; } = true;

        // Battery Monitoring (KDE Connect parity)
        public bool EnableBatteryMonitoring { get; set; } = true;
        public bool EnableBatteryAlert { get; set; } = true;
        public int LowBatteryAlertThreshold { get; set; } = 15;

        // File Sharing & Downloads (KDE Connect parity)
        public string IncomingFilesPath { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        // Nearby Share (Quick Share & LocalSend v2) — all providers default Off
        public string DefaultNearbyProtocol { get; set; } = "quickshare"; // "quickshare", "localsend", or "all"
        public bool QuickShareStartEnabled { get; set; } = false;
        public string QuickShareDefaultVisibility { get; set; } = "Everyone10Min"; // "Everyone10Min" or "AlwaysEveryone"
        public int QuickSharePort { get; set; } = 53318;
        public bool LocalSendStartEnabled { get; set; } = false;
        public int LocalSendPort { get; set; } = 53317;
        public bool LocalSendRequirePin { get; set; } = false;
        public string LocalSendPin { get; set; } = "";
        public string LocalSendAlias { get; set; } = "";
        public string NearbyIncomingFilesPath { get; set; } = "";

        public string GetEffectiveNearbyIncomingPath()
        {
            if (!string.IsNullOrWhiteSpace(NearbyIncomingFilesPath))
            {
                return NearbyIncomingFilesPath;
            }
            return IncomingFilesPath;
        }

        // Second Display (Android) — watchers default Off for sub-8 MB idle daemon
        public bool EnableSecondDisplayWatchers { get; set; } = false;
        public int DisplayControlPort { get; set; } = 1760;
        public bool DisplayAutoLaunchUsb { get; set; } = false;
        public string DisplayPreferredCodec { get; set; } = "auto"; // "auto", "hevc", "h264"
        public string DisplayQualityPreset { get; set; } = "balanced"; // "sharp", "balanced", "low_latency"

        // LAN Share (Rclone) — strictly dormant by default for sub-8 MB idle daemon
        public int RcloneControlPort { get; set; } = 1770;
        public bool RcloneAutoDiscoverWhenInstalled { get; set; } = false;
        public int RcloneDefaultBandwidthLimitMBs { get; set; } = 0;
        public string RcloneDefaultDownloadsPath { get; set; } = "";

        public string GetEffectiveRcloneDownloadsPath()
        {
            if (!string.IsNullOrWhiteSpace(RcloneDefaultDownloadsPath))
            {
                return RcloneDefaultDownloadsPath;
            }
            return IncomingFilesPath;
        }

        // UI & Layout
        public bool CollapseSidebarByDefault { get; set; } = false;
        public double WindowWidthScale { get; set; } = 0.60;
        public double WindowHeightScale { get; set; } = 0.56;
        public int WindowWidth { get; set; } = 0;
        public int WindowHeight { get; set; } = 0;
        public int SharedRightPaneWidth { get; set; } = 520;

        // Daemon & Tray
        public bool AlwaysKeepOn { get; set; } = true;
        public bool StartWithWindows { get; set; } = false;
        public bool EnableTrayNotifications { get; set; } = true;
        public string TrayFlyoutTheme { get; set; } = "System"; // "System", "Dark", or "Light"

        public static AppSettings CreateDefault()
        {
            return new AppSettings();
        }
    }
}

