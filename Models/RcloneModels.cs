using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KerkenezConnect.Models
{
    public static class RcloneProtocolConstants
    {
        public const string ProtocolVersion = "krcl/1";
        public const int DefaultControlPort = 1770;
        public const int DefaultWebServePort = 1771;
        public const int DefaultScanLeaseSeconds = 120;
    }

    public static class RcloneMessageTypes
    {
        public const string Hello = "hello";
        public const string PairRequest = "pair_request";
        public const string PairResponse = "pair_response";
        public const string ListSharesRequest = "list_shares_request";
        public const string ListSharesResponse = "list_shares_response";
        public const string OpenTunnelRequest = "open_tunnel_request";
        public const string OpenTunnelResponse = "open_tunnel_response";
        public const string ProgressHeartbeat = "progress_heartbeat";
        public const string Error = "error";
    }

    public static class RcloneErrorCodes
    {
        public const string Unpaired = "unpaired";
        public const string InvalidPin = "invalid_pin";
        public const string PairRejected = "pair_rejected";
        public const string ShareNotFound = "share_not_found";
        public const string AccessDenied = "access_denied";
        public const string SessionOwnerMismatch = "session_owner_mismatch";
        public const string EngineUnavailable = "engine_unavailable";
        public const string InvalidFrame = "invalid_frame";
        public const string InternalError = "internal_error";
    }

    public sealed class RcloneControlEnvelope
    {
        public string ProtocolVersion { get; set; } = RcloneProtocolConstants.ProtocolVersion;
        public string Type { get; set; } = string.Empty;
        public string? SessionId { get; set; }
        public JsonElement Payload { get; set; }
    }

    /// <summary>
    /// Minimal public-only UDP 1770 presence beacon. Never contains folder names, paths, or share lists.
    /// </summary>
    public sealed class RcloneLanBeacon
    {
        public string Protocol { get; set; } = RcloneProtocolConstants.ProtocolVersion;
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string Os { get; set; } = "windows";
        public int TcpPort { get; set; } = RcloneProtocolConstants.DefaultControlPort;
        public string CertFingerprintShort { get; set; } = string.Empty;
        public bool HasActiveShares { get; set; }
    }

    public sealed class RcloneHelloPayload
    {
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string Os { get; set; } = "windows";
        public string ProtocolVersion { get; set; } = RcloneProtocolConstants.ProtocolVersion;
        public bool HasActiveShares { get; set; }
        public bool SupportsEngine { get; set; }
    }

    public sealed class RclonePairRequestPayload
    {
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string CertFingerprint { get; set; } = string.Empty;
        public string Pin { get; set; } = string.Empty;
    }

    public sealed class RclonePairResponsePayload
    {
        public bool Accepted { get; set; }
        public bool PinMatched { get; set; }
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string CertFingerprint { get; set; } = string.Empty;
        public string? Reason { get; set; }
    }

    public sealed class RcloneShareSummaryDto
    {
        public string ShareId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string AccessMode { get; set; } = "ReadOnly";
        public bool IsActive { get; set; }
    }

    public sealed class RcloneListSharesRequestPayload
    {
        public string DeviceId { get; set; } = string.Empty;
    }

    public sealed class RcloneListSharesResponsePayload
    {
        public List<RcloneShareSummaryDto> Shares { get; set; } = new();
    }

    public sealed class RcloneOpenTunnelRequestPayload
    {
        public string ShareId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
    }

    public sealed class RcloneOpenTunnelResponsePayload
    {
        public bool Accepted { get; set; }
        public string? Username { get; set; }
        public string? Password { get; set; }
        public string AccessMode { get; set; } = "ReadOnly";
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
    }

    public sealed class RcloneProgressHeartbeatPayload
    {
        public string SessionId { get; set; } = string.Empty;
        public string ShareId { get; set; } = string.Empty;
        public string? CurrentFile { get; set; }
        public double Percent { get; set; }
        public long BytesTransferred { get; set; }
        public long TotalBytes { get; set; }
        public long BytesPerSec { get; set; }
    }

    public sealed class RcloneErrorPayload
    {
        public string Code { get; set; } = RcloneErrorCodes.InternalError;
        public string Message { get; set; } = string.Empty;
    }

    // ==================== Trust Store & Installer Models ====================

    public sealed class RcloneTrustedPeer
    {
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string CertFingerprintSha256 { get; set; } = string.Empty;
        public string LastKnownIp { get; set; } = string.Empty;
        public int ControlPort { get; set; } = RcloneProtocolConstants.DefaultControlPort;
        public bool IsManual { get; set; }
        public long PairedAtUnixMs { get; set; }
        public long LastSeenUnixMs { get; set; }
    }

    public sealed class RcloneEngineManifest
    {
        public string Version { get; set; } = string.Empty;
        public string? UpstreamVersion { get; set; }
        public string ZipUrl { get; set; } = string.Empty;
        public string ZipSha256 { get; set; } = string.Empty;
        public long ZipSizeBytes { get; set; }
        public string ExeSha256 { get; set; } = string.Empty;
        public long ExeSizeBytes { get; set; }
        public string? ReleaseUrl { get; set; }
    }

    public sealed class RcloneInstalledMetadata
    {
        public string Version { get; set; } = string.Empty;
        public string? UpstreamVersion { get; set; }
        public string ZipSha256 { get; set; } = string.Empty;
        public string ExeSha256 { get; set; } = string.Empty;
        public long ExeSizeBytes { get; set; }
        public long InstalledAtUnixMs { get; set; }
    }

    public sealed class RcloneEngineStatusDto
    {
        public bool IsInstalled { get; set; }
        public bool IsRunning { get; set; }
        public bool IsInstalling { get; set; }
        public int InstallProgressPercent { get; set; }
        public string? InstallStage { get; set; }
        public string? InstalledVersion { get; set; }
        public string? UpstreamVersion { get; set; }
        public string? LatestAvailableVersion { get; set; }
        public bool UpdateAvailable { get; set; }
        public string? LastError { get; set; }
    }

    // ==================== Compact Daemon Runtime Summary DTOs ====================

    public sealed class RclonePeerDto
    {
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string IpAddress { get; set; } = string.Empty;
        public int ControlPort { get; set; } = RcloneProtocolConstants.DefaultControlPort;
        public string CertFingerprintShort { get; set; } = string.Empty;
        public bool IsPaired { get; set; }
        public bool IsOnline { get; set; }
        public bool HasActiveShares { get; set; }
        public bool IsManual { get; set; }
        public long LastSeenUnixMs { get; set; }
    }

    public sealed class RclonePendingPairRequestDto
    {
        public string RequestId { get; set; } = string.Empty;
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string RemoteIp { get; set; } = string.Empty;
        public string CertFingerprintSha256 { get; set; } = string.Empty;
        public string VerificationCode { get; set; } = string.Empty;
        public bool PinMatched { get; set; }
        public long ExpiresAtUnixMs { get; set; }
    }

    public sealed class RcloneShareConfigDto
    {
        public string ShareId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string LocalPath { get; set; } = string.Empty;
        public string AccessMode { get; set; } = "ReadOnly";
        public List<string> AllowedPeerIds { get; set; } = new();
        public int? AutoStopMinutes { get; set; }
        public int? BandwidthLimitMBs { get; set; }
        public bool IsActive { get; set; }
        public int ActivePeerCount { get; set; }
    }

    public sealed class RcloneActivePeerSessionDto
    {
        public string SessionId { get; set; } = string.Empty;
        public string PeerDeviceId { get; set; } = string.Empty;
        public string PeerName { get; set; } = string.Empty;
        public string ShareId { get; set; } = string.Empty;
        public string ShareName { get; set; } = string.Empty;
        public long BytesSent { get; set; }
        public long BytesReceived { get; set; }
        public long CurrentBytesPerSec { get; set; }
        public string? ReportedCurrentFile { get; set; }
        public double? ReportedPercent { get; set; }
        public long ConnectedAtUnixMs { get; set; }
    }

    public sealed class RcloneWebServeStatusDto
    {
        public string ShareId { get; set; } = string.Empty;
        public string ShareName { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public string Url { get; set; } = string.Empty;
        public int Port { get; set; } = RcloneProtocolConstants.DefaultWebServePort;
        public bool RequiresPin { get; set; }
        public bool DisableZip { get; set; }
        public long ExpiresAtUnixMs { get; set; }
        public long BytesSent { get; set; }
        public int ActiveClientCount { get; set; }
        public long CurrentBytesPerSec { get; set; }
    }

    public sealed class RcloneTransferStateDto
    {
        public string JobId { get; set; } = string.Empty;
        public string PeerDeviceId { get; set; } = string.Empty;
        public string PeerName { get; set; } = string.Empty;
        public string ShareId { get; set; } = string.Empty;
        public string Direction { get; set; } = "Pull";
        public string Mode { get; set; } = "Copy";
        public string Status { get; set; } = "Running";
        public double Percent { get; set; }
        public long BytesTransferred { get; set; }
        public long TotalBytes { get; set; }
        public long BytesPerSec { get; set; }
        public int? EtaSeconds { get; set; }
        public string? CurrentFile { get; set; }
        public string? ErrorMessage { get; set; }
    }

    /// <summary>
    /// Compact Rclone summary stored in runtime_state.json (left null when uninstalled and completely idle).
    /// Large directory listings and sync dry-run file lists travel exclusively over the bidirectional RPC pipe.
    /// </summary>
    public sealed class RcloneRuntimeSummaryDto
    {
        public RcloneEngineStatusDto Engine { get; set; } = new();
        public bool ListenerActive { get; set; }
        public long ScanLeaseExpiresAtUnixMs { get; set; }
        public string? ActivePairingPin { get; set; }
        public long ActivePairingPinExpiresAtUnixMs { get; set; }
        public List<RclonePeerDto> Peers { get; set; } = new();
        public RclonePendingPairRequestDto? PendingPairRequest { get; set; }
        public List<RcloneShareConfigDto> Shares { get; set; } = new();
        public List<RcloneActivePeerSessionDto> ActivePeerSessions { get; set; } = new();
        public List<RcloneWebServeStatusDto> WebServes { get; set; } = new();
        public List<RcloneTransferStateDto> Transfers { get; set; } = new();
        public List<RclonePresetDto> Presets { get; set; } = new();
        public int ActiveBandwidthLimitMBs { get; set; }
    }

    public sealed class RclonePresetDto
    {
        public string PresetId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string PeerDeviceId { get; set; } = string.Empty;
        public string ShareId { get; set; } = string.Empty;
        public string RemoteSubPath { get; set; } = string.Empty;
        public string Direction { get; set; } = "Pull"; // "Pull" or "Push"
        public string Mode { get; set; } = "Copy"; // "Copy" or "Sync"
        public string LocalPath { get; set; } = string.Empty;
        public List<string> ExcludeRules { get; set; } = new();
        public bool VerifyChecksum { get; set; }
        public bool UseBackupDir { get; set; } = true;
    }

    public static class RcloneExcludeTemplates
    {
        public static readonly string[] Dev =
        {
            "node_modules/**",
            ".git/**",
            "bin/**",
            "obj/**"
        };

        public static readonly string[] WindowsClutter =
        {
            "Thumbs.db",
            "desktop.ini",
            "*.tmp",
            "~$*"
        };
    }

    // ==================== Bidirectional IPC RPC Models ====================

    public sealed class RcloneRpcRequest
    {
        public string RequestId { get; set; } = Guid.NewGuid().ToString("N");
        public string Method { get; set; } = string.Empty;
        public string? PeerDeviceId { get; set; }
        public string? ShareId { get; set; }
        public string? RemotePath { get; set; }
        public string? LocalPath { get; set; }
        public string? Direction { get; set; }
        public List<string>? ExcludeRules { get; set; }
        public bool VerifyChecksum { get; set; }
    }

    public sealed class RcloneRpcResponse
    {
        public string RequestId { get; set; } = string.Empty;
        public bool Ok { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public List<RcloneShareSummaryDto>? PeerShares { get; set; }
        public List<RcloneRemoteEntryDto>? Entries { get; set; }
        public RcloneSyncPreviewDto? SyncPreview { get; set; }
        public RcloneVerifyResultDto? VerifyResult { get; set; }
    }

    public sealed class RcloneRemoteEntryDto
    {
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public long Size { get; set; }
        public string? ModTime { get; set; }
        public bool IsDir { get; set; }
    }

    public sealed class RcloneSyncPreviewItemDto
    {
        public string Path { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty; // "add", "update", "delete"
        public long Size { get; set; }
    }

    public sealed class RcloneSyncPreviewDto
    {
        public int AddCount { get; set; }
        public int UpdateCount { get; set; }
        public int DeleteCount { get; set; }
        public bool SafeTrashSupported { get; set; }
        public string? SafeTrashWarning { get; set; }
        public string? PlannedBackupDir { get; set; }
        public List<RcloneSyncPreviewItemDto> Items { get; set; } = new();
    }

    public sealed class RcloneVerifyResultDto
    {
        public int MatchedCount { get; set; }
        public int DifferCount { get; set; }
        public int MissingOnSrcCount { get; set; }
        public int MissingOnDstCount { get; set; }
        public List<string> DifferingFiles { get; set; } = new();
        public List<string> MissingOnSrcFiles { get; set; } = new();
        public List<string> MissingOnDstFiles { get; set; } = new();
    }

    // ==================== Loopback RC API DTOs ====================

    public sealed class RcloneRcObscureRequest
    {
        public string Clear { get; set; } = string.Empty;
    }

    public sealed class RcloneRcObscureResponse
    {
        public string Obscured { get; set; } = string.Empty;
    }

    public sealed class RcloneRcKcInfoResponse
    {
        public string KcVersion { get; set; } = string.Empty;
        public string UpstreamRcloneVersion { get; set; } = string.Empty;
        public string GoVersion { get; set; } = string.Empty;
    }

    public sealed class RcloneRcServeStartResponse
    {
        public string Id { get; set; } = string.Empty;
        public string Addr { get; set; } = string.Empty;
    }

    public sealed class RcloneRcVfsOpt
    {
        [JsonPropertyName("ReadOnly")]
        public bool ReadOnly { get; set; } = true;
    }

    public sealed class RcloneRcServeSftpRequest
    {
        public string Type { get; set; } = "sftp";
        public string Addr { get; set; } = "127.0.0.1:0";
        public string Fs { get; set; } = string.Empty;
        public string User { get; set; } = string.Empty;
        public string Pass { get; set; } = string.Empty;
        public RcloneRcVfsOpt VfsOpt { get; set; } = new();
    }

    public sealed class RcloneRcServeHttpRequest
    {
        public string Type { get; set; } = "http";
        public string Addr { get; set; } = "127.0.0.1:0";
        public string Fs { get; set; } = string.Empty;
        public string Baseurl { get; set; } = string.Empty;
        public string? User { get; set; }
        public string? Pass { get; set; }
        [JsonPropertyName("disable_zip")]
        public bool? DisableZip { get; set; }
        public RcloneRcVfsOpt VfsOpt { get; set; } = new() { ReadOnly = true };
    }

    public sealed class RcloneRcServeStopRequest
    {
        public string Id { get; set; } = string.Empty;
    }

    public sealed class RcloneRcBwLimitRequest
    {
        public string Rate { get; set; } = "off";
    }

    public sealed class RcloneRcJobStopRequest
    {
        public long Jobid { get; set; }
    }

    public sealed class RcloneRcJobStatusResponse
    {
        public long Id { get; set; }
        public bool Finished { get; set; }
        public bool Success { get; set; }
        public string? Error { get; set; }
        public double Duration { get; set; }
        public JsonElement Output { get; set; }
    }

    public sealed class RcloneRcTransferItem
    {
        public string Name { get; set; } = string.Empty;
        public long Bytes { get; set; }
        public long Size { get; set; }
        public double Percentage { get; set; }
        public double Speed { get; set; }
        public double? Eta { get; set; }
    }

    public sealed class RcloneRcStatsResponse
    {
        public long Bytes { get; set; }
        public long TotalBytes { get; set; }
        public double Speed { get; set; }
        public double? Eta { get; set; }
        public int Transfers { get; set; }
        public int TotalTransfers { get; set; }
        public int Errors { get; set; }
        public List<RcloneRcTransferItem>? Transferring { get; set; }
    }

    public sealed class RcloneRcListEntry
    {
        [JsonPropertyName("Name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("Path")]
        public string Path { get; set; } = string.Empty;

        [JsonPropertyName("Size")]
        public long Size { get; set; }

        [JsonPropertyName("ModTime")]
        public string? ModTime { get; set; }

        [JsonPropertyName("IsDir")]
        public bool IsDir { get; set; }
    }

    public sealed class RcloneRcListResponse
    {
        public List<RcloneRcListEntry> List { get; set; } = new();
    }

    public sealed class RcloneRcListOpt
    {
        public bool Recurse { get; set; }
        public bool NoMimeType { get; set; } = true;
    }

    public sealed class RcloneRcListRequest
    {
        public string Fs { get; set; } = string.Empty;
        public string Remote { get; set; } = string.Empty;
        public RcloneRcListOpt Opt { get; set; } = new();
    }

    /// <summary>
    /// Canonical rclone _config object. Intentionally omits Links/CopyLinks because v0.1.0 rejects them.
    /// </summary>
    public sealed class RcloneRcConfig
    {
        [JsonPropertyName("DryRun")]
        public bool? DryRun { get; set; }

        [JsonPropertyName("BackupDir")]
        public string? BackupDir { get; set; }

        [JsonPropertyName("CheckSum")]
        public bool? CheckSum { get; set; }

        [JsonPropertyName("Transfers")]
        public int? Transfers { get; set; }

        [JsonPropertyName("MultiThreadStreams")]
        public int? MultiThreadStreams { get; set; }
    }

    public sealed class RcloneRcFilter
    {
        [JsonPropertyName("ExcludeRule")]
        public List<string>? ExcludeRule { get; set; }
    }

    public sealed class RcloneRcTransferRequest
    {
        public string SrcFs { get; set; } = string.Empty;
        public string DstFs { get; set; } = string.Empty;

        [JsonPropertyName("_async")]
        public bool? Async { get; set; }

        [JsonPropertyName("_group")]
        public string? Group { get; set; }

        [JsonPropertyName("_config")]
        public RcloneRcConfig? Config { get; set; }

        [JsonPropertyName("_filter")]
        public RcloneRcFilter? Filter { get; set; }

        public bool? Combined { get; set; }
        public bool? MissingOnSrc { get; set; }
        public bool? MissingOnDst { get; set; }
        public bool? Differ { get; set; }
        public bool? Match { get; set; }
    }

    public sealed class RcloneRcAsyncJobResponse
    {
        public long Jobid { get; set; }
    }
}
