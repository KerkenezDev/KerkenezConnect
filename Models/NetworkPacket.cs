using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KerkenezConnect.Models
{
    /// <summary>
    /// Root JSON envelope format used by KDE Connect protocol v7.
    /// </summary>
    public class NetworkPacket<T>
    {
        [JsonPropertyName("id")]
        public long Id { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        [JsonPropertyName("type")]
        public string Type { get; set; } = string.Empty;

        [JsonPropertyName("body")]
        public T Body { get; set; } = default!;

        [JsonPropertyName("payloadSize")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? PayloadSize { get; set; }

        [JsonPropertyName("payloadTransferInfo")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PayloadTransferInfo? PayloadTransferInfo { get; set; }
    }

    public class PayloadTransferInfo
    {
        [JsonPropertyName("port")]
        public int Port { get; set; }
    }

    /// <summary>
    /// kdeconnect.identity
    /// </summary>
    public class IdentityBody
    {
        public static readonly List<string> DefaultIncomingCapabilities = new()
        {
            "kdeconnect.battery",
            "kdeconnect.battery.request",
            "kdeconnect.clipboard",
            "kdeconnect.clipboard.connect",
            "kdeconnect.notification",
            "kdeconnect.notification.request",
            "kdeconnect.notification.reply",
            "kdeconnect.sms",
            "kdeconnect.sms.messages",
            "kdeconnect.sms.attachment_file",
            "kdeconnect.contacts.response_uids_timestamps",
            "kdeconnect.contacts.response_vcards",
            "kdeconnect.ping",
            "kdeconnect.findmyphone.request",
            "kdeconnect.telephony",
            "kdeconnect.share",
            "kdeconnect.share.request"
        };

        public static readonly List<string> DefaultOutgoingCapabilities = new()
        {
            "kdeconnect.battery",
            "kdeconnect.battery.request",
            "kdeconnect.clipboard",
            "kdeconnect.clipboard.connect",
            "kdeconnect.notification",
            "kdeconnect.notification.request",
            "kdeconnect.notification.reply",
            "kdeconnect.sms",
            "kdeconnect.sms.request",
            "kdeconnect.sms.request_conversations",
            "kdeconnect.sms.request_conversation",
            "kdeconnect.contacts.request_all_uids_timestamps",
            "kdeconnect.contacts.request_vcards_by_uid",
            "kdeconnect.ping",
            "kdeconnect.findmyphone.request",
            "kdeconnect.telephony.request",
            "kdeconnect.share",
            "kdeconnect.share.request"
        };

        [JsonPropertyName("deviceId")]
        public string DeviceId { get; set; } = string.Empty;

        [JsonPropertyName("deviceName")]
        public string DeviceName { get; set; } = string.Empty;

        [JsonPropertyName("deviceType")]
        public string DeviceType { get; set; } = "desktop";

        [JsonPropertyName("protocolVersion")]
        public int ProtocolVersion { get; set; } = 8;

        [JsonPropertyName("tcpPort")]
        public int TcpPort { get; set; } = 1716;

        [JsonPropertyName("incomingCapabilities")]
        public List<string> IncomingCapabilities { get; set; } = DefaultIncomingCapabilities;

        [JsonPropertyName("outgoingCapabilities")]
        public List<string> OutgoingCapabilities { get; set; } = DefaultOutgoingCapabilities;
    }

    /// <summary>
    /// kdeconnect.pair
    /// </summary>
    public class PairBody
    {
        [JsonPropertyName("pair")]
        public bool Pair { get; set; }

        [JsonPropertyName("timestamp")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? Timestamp { get; set; }
    }

    /// <summary>
    /// kdeconnect.battery
    /// </summary>
    public class BatteryBody
    {
        [JsonPropertyName("currentCharge")]
        public int CurrentCharge { get; set; }

        [JsonPropertyName("isCharging")]
        public bool IsCharging { get; set; }

        [JsonPropertyName("thresholdEvent")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? ThresholdEvent { get; set; }

        [JsonPropertyName("request")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Request { get; set; }
    }

    /// <summary>
    /// kdeconnect.clipboard and kdeconnect.clipboard.connect
    /// </summary>
    public class ClipboardBody
    {
        [JsonPropertyName("content")]
        public string Content { get; set; } = string.Empty;

        [JsonPropertyName("timestamp")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? Timestamp { get; set; }
    }

    /// <summary>
    /// kdeconnect.ping
    /// </summary>
    public class PingBody
    {
        [JsonPropertyName("message")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Message { get; set; }
    }

    /// <summary>
    /// kdeconnect.notification
    /// </summary>
    public class NotificationBody
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("appName")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AppName { get; set; }

        [JsonPropertyName("title")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Title { get; set; }

        [JsonPropertyName("text")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Text { get; set; }

        [JsonPropertyName("ticker")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Ticker { get; set; }

        [JsonPropertyName("isCancel")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? IsCancel { get; set; }

        [JsonPropertyName("silent")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Silent { get; set; }

        [JsonPropertyName("requestReplyId")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? RequestReplyId { get; set; }
    }

    /// <summary>
    /// kdeconnect.notification.request
    /// </summary>
    public class NotificationRequestBody
    {
        [JsonPropertyName("request")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Request { get; set; }

        [JsonPropertyName("cancel")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Cancel { get; set; }
    }

    /// <summary>
    /// kdeconnect.notification.reply
    /// </summary>
    public class NotificationReplyBody
    {
        [JsonPropertyName("requestReplyId")]
        public string RequestReplyId { get; set; } = string.Empty;

        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>
    /// kdeconnect.sms.request
    /// </summary>
    public class SmsAddress
    {
        [JsonPropertyName("address")]
        public string Address { get; set; } = string.Empty;
    }

    public class SmsRequestBody
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = 2;

        [JsonPropertyName("addresses")]
        public List<SmsAddress> Addresses { get; set; } = new();

        [JsonPropertyName("messageBody")]
        public string MessageBody { get; set; } = string.Empty;

        [JsonPropertyName("subID")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? SubId { get; set; } = -1;
    }

    /// <summary>
    /// kdeconnect.sms.request_conversations
    /// </summary>
    public class SmsRequestConversationsBody
    {
    }

    /// <summary>
    /// kdeconnect.sms.request_conversation
    /// </summary>
    public class SmsRequestConversationBody
    {
        [JsonPropertyName("threadID")]
        public long ThreadId { get; set; }

        [JsonPropertyName("rangeStartTimestamp")]
        public long RangeStartTimestamp { get; set; }

        [JsonPropertyName("numberToRequest")]
        public long NumberToRequest { get; set; } = 50;
    }

    /// <summary>
    /// kdeconnect.share.request
    /// </summary>
    public class ShareRequestBody
    {
        [JsonPropertyName("filename")]
        public string Filename { get; set; } = string.Empty;

        [JsonPropertyName("open")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Open { get; set; } = false;

        [JsonPropertyName("lastModified")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? LastModified { get; set; }

        [JsonPropertyName("url")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Url { get; set; }

        [JsonPropertyName("text")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Text { get; set; }
    }
}

