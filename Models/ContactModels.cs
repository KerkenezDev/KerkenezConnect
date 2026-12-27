using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace KerkenezConnect.Models
{
    public class ContactPhone
    {
        [JsonPropertyName("rawNumber")]
        public string RawNumber { get; set; } = string.Empty;

        [JsonPropertyName("normalizedDigits")]
        public string NormalizedDigits { get; set; } = string.Empty;

        [JsonPropertyName("typeLabel")]
        public string TypeLabel { get; set; } = "Other";
    }

    public class ContactEmail
    {
        [JsonPropertyName("address")]
        public string Address { get; set; } = string.Empty;

        [JsonPropertyName("typeLabel")]
        public string TypeLabel { get; set; } = "Other";
    }

    public class ContactEntry
    {
        [JsonPropertyName("uid")]
        public string Uid { get; set; } = string.Empty;

        [JsonPropertyName("lastModifiedMs")]
        public long LastModifiedMs { get; set; }

        [JsonPropertyName("displayName")]
        public string DisplayName { get; set; } = string.Empty;

        [JsonPropertyName("organization")]
        public string Organization { get; set; } = string.Empty;

        [JsonPropertyName("phones")]
        public List<ContactPhone> Phones { get; set; } = new();

        [JsonPropertyName("emails")]
        public List<ContactEmail> Emails { get; set; } = new();
    }

    public class DeviceContactsCache
    {
        [JsonPropertyName("deviceId")]
        public string DeviceId { get; set; } = string.Empty;

        [JsonPropertyName("lastSyncedUnixMs")]
        public long LastSyncedUnixMs { get; set; }

        [JsonPropertyName("syncRevision")]
        public int SyncRevision { get; set; }

        [JsonPropertyName("contacts")]
        public List<ContactEntry> Contacts { get; set; } = new();
    }

    public class DeviceContactsStatusDto
    {
        [JsonPropertyName("deviceId")]
        public string DeviceId { get; set; } = string.Empty;

        [JsonPropertyName("contactCount")]
        public int ContactCount { get; set; }

        [JsonPropertyName("lastSyncedUnixMs")]
        public long LastSyncedUnixMs { get; set; }

        [JsonPropertyName("isSyncing")]
        public bool IsSyncing { get; set; }

        [JsonPropertyName("syncRevision")]
        public int SyncRevision { get; set; }

        [JsonPropertyName("lastError")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LastError { get; set; }
    }

    /// <summary>
    /// kdeconnect.contacts.request_all_uids_timestamps
    /// </summary>
    public class ContactsRequestAllUidsTimestampsBody
    {
    }

    /// <summary>
    /// kdeconnect.contacts.request_vcards_by_uid
    /// </summary>
    public class ContactsRequestVCardsByUidBody
    {
        [JsonPropertyName("uids")]
        public List<string> Uids { get; set; } = new();
    }

    /// <summary>
    /// Minimal contact entry emitted for kerkenez.connect.mental-contacts.v1.
    /// Intentionally contains zero phone numbers, emails, addresses, organizations, notes, or photos.
    /// </summary>
    public class MentalExportContactItem
    {
        [JsonPropertyName("uid")]
        public string Uid { get; set; } = string.Empty;

        [JsonPropertyName("displayName")]
        public string DisplayName { get; set; } = string.Empty;
    }

    /// <summary>
    /// Minimal approval-gated payload schema: kerkenez.connect.mental-contacts.v1.
    /// </summary>
    public class MentalExportPayload
    {
        public const string SchemaId = "kerkenez.connect.mental-contacts.v1";

        [JsonPropertyName("schema")]
        public string Schema { get; set; } = SchemaId;

        [JsonPropertyName("exportedAtUtc")]
        public string ExportedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

        [JsonPropertyName("sourceDeviceId")]
        public string SourceDeviceId { get; set; } = string.Empty;

        [JsonPropertyName("sourceDeviceName")]
        public string SourceDeviceName { get; set; } = string.Empty;

        [JsonPropertyName("contacts")]
        public List<MentalExportContactItem> Contacts { get; set; } = new();
    }

    /// <summary>
    /// Control &amp; result envelope exchanged over the one-time user-ACL Named Pipe
    /// between --export-for-mental and an already-open MainForm.
    /// </summary>
    public class MentalExportRelayMessage
    {
        [JsonPropertyName("kind")]
        public string Kind { get; set; } = string.Empty; // "ack" | "busy" | "approved" | "cancelled" | "error"

        [JsonPropertyName("payload")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public MentalExportPayload? Payload { get; set; }

        [JsonPropertyName("error")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Error { get; set; }
    }
}
