using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace KerkenezConnect.Services.NearbyShare.LocalSend
{
    /// <summary>
    /// Clean-room MIT-compatible DTOs matching the official LocalSend v2.1 protocol specification
    /// (https://github.com/localsend/protocol).
    /// </summary>
    public class LocalSendInfoDto
    {
        [JsonPropertyName("alias")]
        public string Alias { get; set; } = string.Empty;

        [JsonPropertyName("version")]
        public string Version { get; set; } = "2.1";

        [JsonPropertyName("deviceModel")]
        public string? DeviceModel { get; set; } = "Windows";

        [JsonPropertyName("deviceType")]
        public string? DeviceType { get; set; } = "desktop";

        [JsonPropertyName("fingerprint")]
        public string Fingerprint { get; set; } = string.Empty;

        [JsonPropertyName("download")]
        public bool Download { get; set; } = false;
    }

    public class LocalSendAnnouncementDto : LocalSendInfoDto
    {
        [JsonPropertyName("port")]
        public int Port { get; set; } = 53317;

        [JsonPropertyName("protocol")]
        public string Protocol { get; set; } = "https";

        [JsonPropertyName("announce")]
        public bool Announce { get; set; } = false;
    }

    public class LocalSendFileDto
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("fileName")]
        public string FileName { get; set; } = string.Empty;

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("fileType")]
        public string FileType { get; set; } = "application/octet-stream";

        [JsonPropertyName("sha256")]
        public string? Sha256 { get; set; }

        [JsonPropertyName("preview")]
        public string? Preview { get; set; }
    }

    public class LocalSendPrepareUploadRequest
    {
        [JsonPropertyName("info")]
        public LocalSendInfoDto Info { get; set; } = new();

        [JsonPropertyName("files")]
        public Dictionary<string, LocalSendFileDto> Files { get; set; } = new();
    }

    public class LocalSendPrepareUploadResponse
    {
        [JsonPropertyName("sessionId")]
        public string SessionId { get; set; } = string.Empty;

        [JsonPropertyName("files")]
        public Dictionary<string, string> Files { get; set; } = new();
    }
}
