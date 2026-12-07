using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Network;
using KerkenezConnect.Services;

namespace KerkenezConnect.Plugins
{
    public class NotificationPlugin : IPlugin
    {
        private const int MaxActiveNotifications = 200;
        private static readonly string[] _supportedTypes =
        {
            "kdeconnect.notification",
            "kdeconnect.notification.request",
            "kdeconnect.notification.reply"
        };

        public string PluginId => "kdeconnect.notification";
        public IEnumerable<string> SupportedPacketTypes => _supportedTypes;

        private readonly ConfigService _configService;
        private readonly Pairing.PairingManager? _pairingManager;
        private readonly ConcurrentDictionary<string, NotificationItem> _notifications = new();
        private readonly ConcurrentDictionary<string, byte> _shownToastIds = new();
        private DateTimeOffset _lastToastTime = DateTimeOffset.MinValue;
        private DateTimeOffset _suppressToastsUntil = DateTimeOffset.UtcNow.AddSeconds(4); // Suppress startup flood

        public NotificationPlugin(ConfigService configService, Pairing.PairingManager? pairingManager = null)
        {
            _configService = configService;
            _pairingManager = pairingManager;
        }

        public IReadOnlyList<NotificationItem> GetActiveNotifications()
        {
            return _notifications.Values
                .Where(n => !n.IsDismissed)
                .OrderByDescending(n => n.Timestamp)
                .ToList();
        }

        public void ImportNotifications(IEnumerable<NotificationItem>? items)
        {
            _notifications.Clear();
            if (items == null) return;
            foreach (var item in items)
            {
                if (item != null && !string.IsNullOrEmpty(item.Id) && !item.IsDismissed)
                {
                    _notifications[item.Id] = item;
                }
            }
        }

        public async Task RequestNotificationsAsync(DeviceSession session)
        {
            if (DaemonIpcService.IsUiSubprocess)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand
                {
                    Command = "request_notifs",
                    DeviceId = session.DeviceId
                });
                return;
            }

            try
            {
                // Suppress toast notifications during bulk sync so existing notifications don't ding
                _suppressToastsUntil = DateTimeOffset.UtcNow.AddSeconds(4);
                var body = new NotificationRequestBody { Request = true };
                await session.SendPacketAsync("kdeconnect.notification.request", body);
                EventBus.Publish(new LogMessageEvent("INFO", "NOTIF", $"Requested active notifications from {session.DeviceName} (sync toast suppression active)"));
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("WARN", "NOTIF", $"Failed to request notifications from {session.DeviceName}: {ex.Message}"));
            }
        }

        public async Task DismissNotificationAsync(DeviceSession session, string notificationId)
        {
            if (DaemonIpcService.IsUiSubprocess)
            {
                _notifications.TryRemove(notificationId, out _);
                DaemonIpcService.SendCommand(new DaemonIpcCommand
                {
                    Command = "dismiss_notif",
                    DeviceId = session.DeviceId,
                    ExtraId = notificationId
                });
                EventBus.Publish(new NotificationReceivedEvent(session.DeviceId, notificationId, "", "", "", true));
                return;
            }

            try
            {
                var body = new NotificationRequestBody { Cancel = notificationId };
                await session.SendPacketAsync("kdeconnect.notification.request", body);

                _notifications.TryRemove(notificationId, out _);
                _shownToastIds.TryRemove(notificationId, out _);
                EventBus.Publish(new NotificationReceivedEvent(session.DeviceId, notificationId, "", "", "", true));
                EventBus.Publish(new LogMessageEvent("INFO", "NOTIF", $"Dismissed notification {notificationId} on {session.DeviceName}"));
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("WARN", "NOTIF", $"Failed to dismiss notification {notificationId}: {ex.Message}"));
            }
        }

        public async Task ReplyNotificationAsync(DeviceSession session, string requestReplyId, string message)
        {
            if (DaemonIpcService.IsUiSubprocess)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand
                {
                    Command = "reply_notif",
                    DeviceId = session.DeviceId,
                    ExtraId = requestReplyId,
                    Text = message
                });
                return;
            }

            try
            {
                var body = new NotificationReplyBody
                {
                    RequestReplyId = requestReplyId,
                    Message = message
                };
                await session.SendPacketAsync("kdeconnect.notification.reply", body);
                EventBus.Publish(new LogMessageEvent("INFO", "NOTIF", $"Sent reply to {session.DeviceName}: {message}"));
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("WARN", "NOTIF", $"Failed to send reply to {session.DeviceName}: {ex.Message}"));
            }
        }

        public void ClearAll()
        {
            _notifications.Clear();
            _shownToastIds.Clear();
            if (DaemonIpcService.IsUiSubprocess)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "clear_notifs" });
            }
        }

        public void OnNotificationSettingsChanged()
        {
            _shownToastIds.Clear();
            _suppressToastsUntil = DateTimeOffset.MinValue;
            _lastToastTime = DateTimeOffset.MinValue;
        }

        public Task HandlePacketAsync(DeviceSession session, string packetType, JsonElement rawBody, long packetId)
        {
            if (packetType == "kdeconnect.notification")
            {
                string id = rawBody.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? "" : "";
                string appName = rawBody.TryGetProperty("appName", out var appProp) ? appProp.GetString() ?? "App" : "App";
                string title = rawBody.TryGetProperty("title", out var titleProp) ? titleProp.GetString() ?? "" : "";
                string text = rawBody.TryGetProperty("text", out var textProp) ? textProp.GetString() ?? "" : "";
                bool isCancel = rawBody.TryGetProperty("isCancel", out var cancelProp) && cancelProp.GetBoolean();
                bool silent = rawBody.TryGetProperty("silent", out var silentProp) && silentProp.GetBoolean();
                string? requestReplyId = rawBody.TryGetProperty("requestReplyId", out var replyProp) ? replyProp.GetString() : null;

                if (string.IsNullOrEmpty(id))
                {
                    id = Guid.NewGuid().ToString("N");
                }

                // Always process cancellations so dismissed phone notifications never linger in cache
                if (isCancel)
                {
                    _notifications.TryRemove(id, out _);
                    _shownToastIds.TryRemove(id, out _);
                    EventBus.Publish(new NotificationReceivedEvent(session.DeviceId, id, appName, title, text, true, requestReplyId, DateTime.Now));
                    return Task.CompletedTask;
                }

                if (!_configService.Settings.EnableNotificationMirroring) return Task.CompletedTask;

                // Retrieve per-device notification settings
                TrustedDevice? dev = null;
                if (_pairingManager != null && _pairingManager.TryGetDevice(session.DeviceId, out var d))
                {
                    dev = d;
                }

                bool deviceNotifsEnabled = dev?.EnableNotifications ?? true;
                if (!deviceNotifsEnabled)
                {
                    return Task.CompletedTask;
                }

                bool deviceToastsEnabled = dev?.ShowDesktopNotifications ?? true;
                bool isQuiet = _configService.Settings.QuietNotifications || (dev?.QuietNotifications ?? false);
                bool isPersistent = dev?.PersistentNotifications ?? false;

                string resolvedTitle = string.IsNullOrWhiteSpace(title) ? appName : title;
                bool hasExisting = _notifications.TryGetValue(id, out var existingItem);
                bool contentChanged = !hasExisting ||
                    !string.Equals(existingItem!.Title, resolvedTitle, StringComparison.Ordinal) ||
                    !string.Equals(existingItem.Text, text, StringComparison.Ordinal);
                bool isWithinSyncSuppression = DateTimeOffset.UtcNow < _suppressToastsUntil;

                string resolvedDeviceName = session.DeviceName;
                if ((string.IsNullOrWhiteSpace(resolvedDeviceName) || string.Equals(resolvedDeviceName, "Android Device", StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrWhiteSpace(dev?.DeviceName))
                {
                    resolvedDeviceName = dev.DeviceName;
                }
                if (string.IsNullOrWhiteSpace(resolvedDeviceName))
                {
                    resolvedDeviceName = "Device";
                }

                var item = new NotificationItem
                {
                    Id = id,
                    DeviceId = session.DeviceId,
                    DeviceName = resolvedDeviceName,
                    AppName = appName,
                    Title = resolvedTitle,
                    Text = text,
                    Timestamp = DateTime.Now,
                    RequestReplyId = requestReplyId,
                    IsDismissed = false
                };

                _notifications[id] = item;

                if (_notifications.Count > MaxActiveNotifications)
                {
                    TrimOldestNotifications();
                }

                EventBus.Publish(new NotificationReceivedEvent(session.DeviceId, id, appName, item.Title, text, false, requestReplyId, item.Timestamp, resolvedDeviceName));

                // Ongoing call notifications (call duration timer updates "00:01", "00:02", etc.) must NEVER spam toasts
                bool isPhoneCallNotification = IsPhoneCallNotification(appName, item.Title);

                // Check all notification gates before displaying toast or making noise:
                bool isFreshOrUpdated = !hasExisting || contentChanged || !_shownToastIds.ContainsKey(id);
                bool allowToast = _configService.Settings.EnableNotificationMirroring &&
                                  _configService.Settings.SendDesktopNotifications &&
                                  _configService.Settings.EnableTrayNotifications &&
                                  deviceNotifsEnabled &&
                                  deviceToastsEnabled &&
                                  !silent &&
                                  !isPhoneCallNotification &&
                                  !isWithinSyncSuppression &&
                                  isFreshOrUpdated &&
                                  (DateTimeOffset.UtcNow - _lastToastTime).TotalMilliseconds > 300;

                if (isWithinSyncSuppression)
                {
                    // Mark initial sync notifications as already seen so they don't pop up unchanged later
                    _shownToastIds.TryAdd(id, 0);
                }

                if (allowToast)
                {
                    _shownToastIds.TryAdd(id, 0);
                    _lastToastTime = DateTimeOffset.UtcNow;
                    NotificationService.ShowToast(
                        item.Title,
                        text,
                        appName,
                        ToastIcon.Info,
                        isQuiet: isQuiet,
                        isPersistent: isPersistent,
                        deviceId: session.DeviceId,
                        deviceName: resolvedDeviceName);

                    EventBus.Publish(new LogMessageEvent("INFO", "NOTIF", $"[{appName}] {item.Title}: {text} (quiet={isQuiet}, persistent={isPersistent})"));
                }
            }

            return Task.CompletedTask;
        }

        private void TrimOldestNotifications()
        {
            try
            {
                var toRemove = _notifications.Values
                    .OrderBy(n => n.Timestamp)
                    .Take(Math.Max(1, _notifications.Count - MaxActiveNotifications))
                    .Select(n => n.Id)
                    .ToList();

                foreach (var oldId in toRemove)
                {
                    _notifications.TryRemove(oldId, out _);
                    _shownToastIds.TryRemove(oldId, out _);
                }
            }
            catch { }
        }

        private static bool IsPhoneCallNotification(string appName, string title)
        {
            string appLower = appName.ToLowerInvariant();
            string titleLower = title.ToLowerInvariant();

            if (appLower.Contains("incallui") || appLower.Contains("dialer") || appLower.Contains("telecom"))
            {
                return true;
            }

            if (appLower.Contains("phone") && (titleLower.Contains("call") || titleLower.Contains("ongoing") || titleLower.Contains("dialing")))
            {
                return true;
            }

            return false;
        }

        public void Dispose()
        {
            _notifications.Clear();
            _shownToastIds.Clear();
        }
    }
}

