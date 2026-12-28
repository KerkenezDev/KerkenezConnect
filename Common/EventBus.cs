using System;
using System.Collections.Generic;

namespace KerkenezConnect.Common
{
    /// <summary>
    /// Ultra-lightweight, lock-free, zero-allocation in-process publish/subscribe event bus.
    /// Uses per-type static volatile arrays (copy-on-write on subscribe/unsubscribe)
    /// so Publish&lt;T&gt; performs zero dictionary lookups, zero locks, and zero heap allocations.
    /// </summary>
    public static class EventBus
    {
        private static readonly object _lock = new();

        private static class HandlerCache<T>
        {
            public static volatile Action<T>[] Handlers = Array.Empty<Action<T>>();
        }

        public static bool HasSubscribers<T>() => HandlerCache<T>.Handlers.Length > 0;

        public static void Subscribe<T>(Action<T> handler)
        {
            if (handler == null) return;
            lock (_lock)
            {
                var current = HandlerCache<T>.Handlers;
                // Prevent duplicate registration of the exact same delegate instance
                for (int i = 0; i < current.Length; i++)
                {
                    if (current[i] == handler) return;
                }

                var next = new Action<T>[current.Length + 1];
                Array.Copy(current, next, current.Length);
                next[current.Length] = handler;
                HandlerCache<T>.Handlers = next;
            }
        }

        public static void Unsubscribe<T>(Action<T> handler)
        {
            if (handler == null) return;
            lock (_lock)
            {
                var current = HandlerCache<T>.Handlers;
                int idx = -1;
                for (int i = 0; i < current.Length; i++)
                {
                    if (current[i] == handler)
                    {
                        idx = i;
                        break;
                    }
                }

                if (idx < 0) return;

                if (current.Length == 1)
                {
                    HandlerCache<T>.Handlers = Array.Empty<Action<T>>();
                    return;
                }

                var next = new Action<T>[current.Length - 1];
                if (idx > 0) Array.Copy(current, 0, next, 0, idx);
                if (idx < current.Length - 1) Array.Copy(current, idx + 1, next, idx, current.Length - idx - 1);
                HandlerCache<T>.Handlers = next;
            }
        }

        public static void Publish<T>(T message)
        {
            var handlers = HandlerCache<T>.Handlers;
            for (int i = 0; i < handlers.Length; i++)
            {
                try
                {
                    handlers[i](message);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[EventBus] Exception handling {typeof(T).Name}: {ex.Message}");
                }
            }
        }
    }

    // Event definitions
    public record DeviceDiscoveredEvent(string DeviceId, string DeviceName, string DeviceType, string RemoteIp, int TcpPort);
    public record DeviceConnectedEvent(string DeviceId, string DeviceName, string DeviceType, bool IsPaired);
    public record DeviceDisconnectedEvent(string DeviceId, string DeviceName);
    public record DevicePairingRequestedEvent(string DeviceId, string DeviceName, string DeviceType, string CertSha256, string VerificationKey);
    public record DevicePairingChangedEvent(string DeviceId, bool IsPaired);
    public record BatteryStatusChangedEvent(string DeviceId, int Percentage, bool IsCharging, int ThresholdEvent);
    public record ClipboardReceivedEvent(string DeviceId, string Content);
    public record NotificationReceivedEvent(string DeviceId, string NotificationId, string AppName, string Title, string Text, bool IsCancel, string? RequestReplyId = null, DateTime? Timestamp = null, string DeviceName = "");
    public record SmsMessagesReceivedEvent(string DeviceId, List<KerkenezConnect.Models.SmsMessageItem> Messages);
    public record SmsSentResultEvent(string DeviceId, bool Success, string Address, string Message);
    public record ContactsUpdatedEvent(string DeviceId, int ContactCount, bool IsSyncing, long LastSyncedUnixMs, string? Error = null);
    public record PingReceivedEvent(string DeviceId, string Message);
    public record NearbyShareUpdatedEvent();
    public record DisplayStateUpdatedEvent();
    public record DisplayPairRequestedEvent(string DeviceId, string DeviceName, string DeviceModel, string CertFingerprint, string VerificationPin, string Transport);
    public record RcloneStateUpdatedEvent();
    public record LogMessageEvent(string Level, string Source, string Message);
}


