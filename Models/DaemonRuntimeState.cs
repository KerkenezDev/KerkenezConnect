using System;
using System.Collections.Generic;

namespace KerkenezConnect.Models
{
    public class ConnectedSessionInfo
    {
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string DeviceType { get; set; } = "phone";
        public string CertificateFingerprint { get; set; } = string.Empty;
        public string RemoteIp { get; set; } = "127.0.0.1";
        public int RemotePort { get; set; } = 1716;
        public int RemoteTcpPort { get; set; } = 1716;
        public bool IsPaired { get; set; }
        public bool HasPendingIncomingPairRequest { get; set; }
        public string? PendingVerificationKey { get; set; }
    }

    public class LogEntryDto
    {
        public string Level { get; set; } = "INFO";
        public string Source { get; set; } = "DAEMON";
        public string Message { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.Now;
    }

    /// <summary>
    /// Shared single-source-of-truth snapshot persisted to %APPDATA%\Kerkenez\connect\runtime_state.json
    /// by the lightweight background daemon and consumed by the on-demand UI subprocess.
    /// </summary>
    public class DaemonRuntimeState
    {
        public long UpdatedAtUnixMs { get; set; }
        public int DaemonPid { get; set; }
        public List<ConnectedSessionInfo> ActiveSessions { get; set; } = new();
        public List<NotificationItem> ActiveNotifications { get; set; } = new();
        public List<SmsConversationItem> SmsConversations { get; set; } = new();
        public Dictionary<long, List<SmsMessageItem>> SmsThreads { get; set; } = new();
        public List<DeviceContactsStatusDto>? ContactsStatuses { get; set; }
        public List<LogEntryDto> RecentLogs { get; set; } = new();
        public List<NearbyProviderStatusDto>? NearbyProviders { get; set; }
        public List<NearbyPeerDto>? NearbyPeers { get; set; }
        public List<NearbyTransferDto>? NearbyTransfers { get; set; }
        public DisplayDriverStatusDto? DisplayDriverStatus { get; set; }
        public List<DisplayDeviceDto>? DisplayDevices { get; set; }
        public DisplaySessionStateDto? DisplaySession { get; set; }
        public DisplayPendingPairRequestDto? PendingDisplayPairRequest { get; set; }
        public RcloneRuntimeSummaryDto? RcloneSummary { get; set; }
    }

    public class DaemonIpcCommand
    {
        public string Command { get; set; } = string.Empty;
        public string? DeviceId { get; set; }
        public string? TargetIp { get; set; }
        public int TargetPort { get; set; } = 1716;
        public string? Text { get; set; }
        public string? ExtraId { get; set; }
        public long ThreadId { get; set; }
        public List<string>? FilePaths { get; set; }
        public string? ProtocolId { get; set; }
        public string? Mode { get; set; }
        public string? Pin { get; set; }
        public bool? Accepted { get; set; }
        public bool? Flag { get; set; }
        public string? Transport { get; set; }
        public string? DeviceName { get; set; }
        public string? ShareId { get; set; }
        public string? Name { get; set; }
        public int? Minutes { get; set; }
        public int? LimitMBs { get; set; }
        public bool? DisableZip { get; set; }
        public List<string>? AllowedPeerIds { get; set; }
        public bool? AllowOnPublicNetwork { get; set; }
        public string? RemotePath { get; set; }
        public string? Direction { get; set; }
        public string? PresetId { get; set; }
        public bool? VerifyChecksum { get; set; }
        public bool? UseBackupDir { get; set; }
        public bool? ConfirmedPreview { get; set; }
        public List<string>? ExcludeRules { get; set; }
    }
}

