using System;
using System.Collections.Generic;
using System.Text.Json;

namespace KerkenezConnect.Models
{
    public enum DisplaySessionPhase
    {
        Idle = 0,
        Handshaking = 1,
        StartingDriver = 2,
        Active = 3,
        Stopping = 4,
        Error = 5
    }

    public static class DisplayErrorCodes
    {
        public const string PairRejected = "PAIR_REJECTED";
        public const string CertMismatch = "CERT_MISMATCH";
        public const string Unpaired = "UNPAIRED";
        public const string AppNotReady = "APP_NOT_READY";
        public const string Timeout = "TIMEOUT";
        public const string UnsupportedMode = "UNSUPPORTED_MODE";
        public const string DriverMissing = "DRIVER_MISSING";
        public const string DriverError = "DRIVER_ERROR";
        public const string EncoderError = "ENCODER_ERROR";
        public const string TransportLost = "TRANSPORT_LOST";
        public const string UserStopped = "USER_STOPPED";
        public const string InternalError = "INTERNAL_ERROR";
    }

    public static class DisplayMessageTypes
    {
        public const string ProtocolVersion = "kdisp/1";
        public const string PairRequest = "DisplayPairRequest";
        public const string PairResponse = "DisplayPairResponse";
        public const string Hello = "DisplayHello";
        public const string Capabilities = "DisplayCapabilities";
        public const string SessionOffer = "DisplaySessionOffer";
        public const string SessionReady = "DisplaySessionReady";
        public const string HeartbeatPing = "HeartbeatPing";
        public const string HeartbeatPong = "HeartbeatPong";
        public const string OrientationChanged = "DisplayOrientationChanged";
        public const string RequestKeyFrame = "DisplayRequestKeyFrame";
        public const string Stats = "DisplayStats";
        public const string Stop = "DisplayStop";
        public const string Error = "DisplayError";
    }

    // ==================== Daemon <-> UI DTOs ====================

    public class DisplayDriverStatusDto
    {
        public bool IsInstalled { get; set; }
        public string DriverVersion { get; set; } = string.Empty;
        public string Architecture { get; set; } = string.Empty;
        public bool IsBrokerInstalled { get; set; }
        public string BrokerVersion { get; set; } = string.Empty;
        public bool IsBrokerOutdated { get; set; }
        public bool IsAdapterEnabled { get; set; }
        public bool IsAdbAvailable { get; set; }
        public string InstallPath { get; set; } = string.Empty;
        public bool HasExternalVddConflict { get; set; }
        public bool LanListenerActive { get; set; }
        public string? LocalLanIp { get; set; }
        public string? LanBindError { get; set; }
        public string? LastError { get; set; }
    }

    public class DisplayDeviceDto
    {
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string DeviceModel { get; set; } = string.Empty;
        public string? AdbSerial { get; set; }
        public string? IpAddress { get; set; }
        public int ControlPort { get; set; } = 1760;
        public bool IsPaired { get; set; }
        public bool IsUsbReady { get; set; }
        public bool IsUsbConnected { get; set; }
        public bool IsCompanionAppInstalled { get; set; }
        public bool IsLanReady { get; set; }
        public string PreferredTransport { get; set; } = "auto"; // "auto", "usb", "lan"
        public bool AutoLaunchOnUsb { get; set; }
        public long LastSeenUnixMs { get; set; }
    }

    public class DisplaySessionStateDto
    {
        public DisplaySessionPhase State { get; set; } = DisplaySessionPhase.Idle;
        public string? DeviceId { get; set; }
        public string? DeviceName { get; set; }
        public string? Transport { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int RefreshHz { get; set; }
        public int DpiScalePercent { get; set; }
        public string? Codec { get; set; }
        public string VideoTransport { get; set; } = "tcp";
        public string? EncoderName { get; set; }
        public string Topology { get; set; } = "extend"; // "extend" or "mirror"
        public string Orientation { get; set; } = "landscape";
        public double Fps { get; set; }
        public int BitrateKbps { get; set; }
        public double RttMs { get; set; }
        public long DroppedFrames { get; set; }
        public string? WarningMessage { get; set; }
        public string? ErrorCode { get; set; }
    }

    public class DisplayPendingPairRequestDto
    {
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string DeviceModel { get; set; } = string.Empty;
        public string CertFingerprint { get; set; } = string.Empty;
        public string VerificationPin { get; set; } = string.Empty;
        public string Transport { get; set; } = "lan";
        public string? QrPayload { get; set; }
        public string? LocalIp { get; set; }
        public int ControlPort { get; set; } = 1760;
        public long ExpiresAtUnixMs { get; set; }
        public bool IsOutgoing { get; set; }
    }

    /// <summary>
    /// Persisted separately from KDE Connect devices.dat in DPAPI-encrypted display_devices.dat.
    /// </summary>
    public class DisplayTrustedDevice
    {
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string DeviceModel { get; set; } = string.Empty;
        public string CertFingerprintSha256 { get; set; } = string.Empty;
        public string? LastKnownIp { get; set; }
        public string? LastAdbSerial { get; set; }
        public int ControlPort { get; set; } = 1760;
        public string PreferredTransport { get; set; } = "auto";
        public bool AutoLaunchOnUsb { get; set; }
        public int? SavedDpiScalePercent { get; set; }
        public Dictionary<string, int>? SavedDpiScaleByMode { get; set; }
        public long PairedAtUnixMs { get; set; }
        public long LastSeenUnixMs { get; set; }
    }

    // ==================== kdisp/1 Wire Messages ====================

    public class DisplayControlEnvelope
    {
        public string ProtocolVersion { get; set; } = DisplayMessageTypes.ProtocolVersion;
        public string Type { get; set; } = string.Empty;
        public string? SessionId { get; set; }
        public JsonElement Payload { get; set; }
    }

    public class DisplayPairRequestPayload
    {
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string DeviceModel { get; set; } = string.Empty;
        public string CertFingerprint { get; set; } = string.Empty;
        public string Pin { get; set; } = string.Empty;
        public string Transport { get; set; } = "lan";
        public string? LocalIp { get; set; }
        public int ControlPort { get; set; }
    }

    public class DisplayPairResponsePayload
    {
        public bool Accepted { get; set; }
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string DeviceModel { get; set; } = string.Empty;
        public string CertFingerprint { get; set; } = string.Empty;
        public string? ErrorCode { get; set; }
        public string? Message { get; set; }
    }

    public class DisplayHelloPayload
    {
        public string ProtocolVersion { get; set; } = DisplayMessageTypes.ProtocolVersion;
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string DeviceModel { get; set; } = string.Empty;
        public string Transport { get; set; } = "usb";
        public string Role { get; set; } = "pc"; // "pc" or "android"
        public string? LocalIp { get; set; }
        public int ControlPort { get; set; }
    }

    public class DisplayDigitizerCapabilities
    {
        public bool HasStylus { get; set; }
        public int MaxPressure { get; set; } = 1024;
        public bool SupportsTilt { get; set; }
        public bool SupportsHover { get; set; }
        public bool SupportsEraser { get; set; }
        public int MaxTouchContacts { get; set; } = 10;
    }

    public class DisplayCapabilitiesPayload
    {
        public int RequestedWidth { get; set; }
        public int RequestedHeight { get; set; }
        public int RequestedRefreshHz { get; set; }
        public List<int> SupportedRefreshRatesHz { get; set; } = new();
        public int PanelWidth { get; set; }
        public int PanelHeight { get; set; }
        public int PanelDensityDpi { get; set; }
        public int RecommendedScalePercent { get; set; } = 100;
        public bool DpiScaleExplicit { get; set; }
        public string Orientation { get; set; } = "landscape";
        public List<string> SupportedCodecs { get; set; } = new();
        public List<string>? SupportedVideoTransports { get; set; }
        public bool SupportsLowLatencyDecode { get; set; }
        public int MaxBitrateKbps { get; set; } = 40000;
        public int VideoListenPort { get; set; }
        public int InputListenPort { get; set; }
        public DisplayDigitizerCapabilities Digitizer { get; set; } = new();
    }

    public class DisplaySessionOfferPayload
    {
        public string SessionToken { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
        public int RefreshHz { get; set; }
        public string Codec { get; set; } = "h264";
        public int BitrateKbps { get; set; } = 20000;
        public int VideoPort { get; set; }
        public int InputPort { get; set; }
        public bool CursorChannelEnabled { get; set; } = true;
        public int DpiScalePercent { get; set; } = 100;
        public string Orientation { get; set; } = "landscape";
        public string MediaMode { get; set; } = "android_listen"; // "android_listen" or "pc_listen"
        public string VideoTransport { get; set; } = "tcp"; // "tcp" or "udp"
    }

    public class DisplaySessionReadyPayload
    {
        public string SessionToken { get; set; } = string.Empty;
        public bool Accepted { get; set; }
        public int VideoPort { get; set; }
        public int InputPort { get; set; }
        public string? VideoTransport { get; set; }
        public string? Message { get; set; }
    }

    public class DisplayHeartbeatPayload
    {
        public long Seq { get; set; }
        public long TimestampUs { get; set; }
    }

    public class DisplayOrientationChangedPayload
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public string Orientation { get; set; } = "landscape";
        public int RotationDegrees { get; set; }
        public int RefreshHz { get; set; }
    }

    public class DisplayRequestKeyFramePayload
    {
        public string? Reason { get; set; }
    }

    public class DisplayStatsPayload
    {
        public double Fps { get; set; }
        public int BitrateKbps { get; set; }
        public double RttMs { get; set; }
        public long DroppedFrames { get; set; }
        public string? EncoderName { get; set; }
        public long DecodedFrames { get; set; }
    }

    public class DisplayStopPayload
    {
        public string Reason { get; set; } = DisplayErrorCodes.UserStopped;
    }

    public class DisplayErrorPayload
    {
        public string Code { get; set; } = DisplayErrorCodes.InternalError;
        public string Message { get; set; } = string.Empty;
    }

    public class DisplayLanBeacon
    {
        public string Protocol { get; set; } = DisplayMessageTypes.ProtocolVersion;
        public string Role { get; set; } = "pc"; // "pc" or "android"
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string DeviceModel { get; set; } = string.Empty;
        public int ControlPort { get; set; } = 1760;
        public string CertFingerprint { get; set; } = string.Empty;
        public bool Ready { get; set; } = true;
    }

    // ==================== Internal Subprocess & Broker IPC ====================

    public class DisplaySessionLaunchConfig
    {
        public string SessionId { get; set; } = string.Empty;
        public string SessionToken { get; set; } = string.Empty;
        public int DaemonPid { get; set; }
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string Transport { get; set; } = "usb";
        public string GdiDeviceName { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
        public int RefreshHz { get; set; }
        public int InitialDpiScalePercent { get; set; }
        public string Codec { get; set; } = "hevc";
        public int BitrateKbps { get; set; } = 20000;
        public string QualityPreset { get; set; } = "balanced";
        public bool CursorChannelEnabled { get; set; } = true;
        public string VideoHost { get; set; } = "127.0.0.1";
        public int VideoPort { get; set; }
        public string InputHost { get; set; } = "127.0.0.1";
        public int InputPort { get; set; }
        public bool ListenForMedia { get; set; }
        public string VideoTransport { get; set; } = "tcp";
        public bool SupportsStylus { get; set; } = true;
        public int MaxTouchContacts { get; set; } = 10;
    }

    public class DisplaySessionWorkerMessage
    {
        public string Type { get; set; } = string.Empty; // "stats", "ready", "error", "stopped", "orientation", "log", "keyframe"
        public double Fps { get; set; }
        public int BitrateKbps { get; set; }
        public double RttMs { get; set; }
        public long DroppedFrames { get; set; }
        public string? EncoderName { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int RefreshHz { get; set; }
        public int DpiScalePercent { get; set; }
        public string? Orientation { get; set; }
        public int RotationDegrees { get; set; }
        public string? Code { get; set; }
        public string? Message { get; set; }
        public string? Level { get; set; }
    }

    public class DisplayBrokerRequest
    {
        public string Command { get; set; } = string.Empty; // "EnableDisplay", "DisableDisplay", "GetStatus"
        public int Width { get; set; }
        public int Height { get; set; }
        public int RefreshHz { get; set; }
        public List<int>? FallbackRefreshHz { get; set; }
        public bool EnableHdr { get; set; }
        public bool HardwareCursor { get; set; } = false;
        public int WorkerPid { get; set; }
        public int DaemonPid { get; set; }
    }

    public class DisplayBrokerResponse
    {
        public bool Ok { get; set; }
        public bool Installed { get; set; }
        public bool Enabled { get; set; }
        public int ProblemCode { get; set; }
        public string? ErrorCode { get; set; }
        public string? Message { get; set; }
    }

    public class DisplayInstallMetadata
    {
        public string DriverVersion { get; set; } = string.Empty;
        public string Architecture { get; set; } = string.Empty;
        public string InstallPath { get; set; } = string.Empty;
        public bool HasExternalVdd { get; set; }
        public string? OriginalVddPath { get; set; }
        public string? OriginalSettingsXmlBackupPath { get; set; }
        public string? OemInfName { get; set; }
        public string? InstallingUserSid { get; set; }
        public long InstalledAtUnixMs { get; set; }
    }
}
