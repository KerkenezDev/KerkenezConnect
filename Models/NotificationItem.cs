using System;

namespace KerkenezConnect.Models
{
    public class NotificationItem
    {
        public string Id { get; set; } = string.Empty;
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string AppName { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.Now;
        public string? RequestReplyId { get; set; }
        public bool IsDismissed { get; set; }
    }
}
