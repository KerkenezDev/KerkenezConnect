using System;
using System.Collections.Generic;

namespace KerkenezConnect.Models
{
    public class SmsMessageItem
    {
        public long Id { get; set; }
        public long ThreadId { get; set; }
        public string Address { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.Now;
        public int Type { get; set; } = 1; // 1 = Inbox (received), 2 = Sent (outbox)
        public bool IsIncoming => Type == 1;
        public bool Read { get; set; } = true;
        public long SubId { get; set; } = -1;
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
    }

    public class SmsConversationItem
    {
        public long ThreadId { get; set; }
        public string Address { get; set; } = string.Empty;
        public string ContactName { get; set; } = string.Empty;
        public string LastMessage { get; set; } = string.Empty;
        public DateTime LastTimestamp { get; set; } = DateTime.Now;
        public int UnreadCount { get; set; } = 0;
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public List<SmsMessageItem> Messages { get; set; } = new();
    }
}
