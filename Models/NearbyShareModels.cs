using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace KerkenezConnect.Models
{
    [JsonConverter(typeof(JsonStringEnumConverter<NearbyVisibilityMode>))]
    public enum NearbyVisibilityMode
    {
        Off = 0,
        Everyone10Min = 1,
        AlwaysEveryone = 2
    }

    [JsonConverter(typeof(JsonStringEnumConverter<NearbyTransferDirection>))]
    public enum NearbyTransferDirection
    {
        Send = 0,
        Receive = 1
    }

    [JsonConverter(typeof(JsonStringEnumConverter<NearbyTransferStatus>))]
    public enum NearbyTransferStatus
    {
        PendingApproval = 0,
        Transferring = 1,
        Completed = 2,
        Declined = 3,
        Cancelled = 4,
        Failed = 5
    }

    public class NearbyProviderStatusDto
    {
        public string ProtocolId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public bool IsRunning { get; set; }
        public NearbyVisibilityMode VisibilityMode { get; set; } = NearbyVisibilityMode.Off;
        public long? ExpiresAtUnixMs { get; set; }
        public int ActivePort { get; set; }
        public bool SupportsFolders { get; set; }
        public bool SupportsText { get; set; }
        public bool SupportsVisibilityTimer { get; set; }
        public string? LastError { get; set; }
    }

    public class NearbyPeerDto
    {
        public string PeerId { get; set; } = string.Empty;
        public string ProtocolId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string DeviceType { get; set; } = "phone";
        public string IpAddress { get; set; } = string.Empty;
        public int Port { get; set; }
        public string? Model { get; set; }
        public string? Fingerprint { get; set; }
        public long LastSeenUnixMs { get; set; }
        public bool SupportsFolders { get; set; }
    }

    public class NearbyTransferDto
    {
        public string TransferId { get; set; } = string.Empty;
        public string ProtocolId { get; set; } = string.Empty;
        public string PeerId { get; set; } = string.Empty;
        public string PeerName { get; set; } = string.Empty;
        public NearbyTransferDirection Direction { get; set; }
        public NearbyTransferStatus Status { get; set; }
        public List<string> FileNames { get; set; } = new();
        public string? TextPreview { get; set; }
        public long TotalBytes { get; set; }
        public long TransferredBytes { get; set; }
        public double SpeedBytesPerSec { get; set; }
        public string? VerificationPin { get; set; }
        public bool RequiresPinInput { get; set; }
        public string? SavedFolderPath { get; set; }
        public string? ErrorMessage { get; set; }
        public long UpdatedAtUnixMs { get; set; }

        public NearbyTransferDto Clone()
        {
            return new NearbyTransferDto
            {
                TransferId = TransferId,
                ProtocolId = ProtocolId,
                PeerId = PeerId,
                PeerName = PeerName,
                Direction = Direction,
                Status = Status,
                FileNames = new List<string>(FileNames),
                TextPreview = TextPreview,
                TotalBytes = TotalBytes,
                TransferredBytes = TransferredBytes,
                SpeedBytesPerSec = SpeedBytesPerSec,
                VerificationPin = VerificationPin,
                RequiresPinInput = RequiresPinInput,
                SavedFolderPath = SavedFolderPath,
                ErrorMessage = ErrorMessage,
                UpdatedAtUnixMs = UpdatedAtUnixMs
            };
        }
    }
}
