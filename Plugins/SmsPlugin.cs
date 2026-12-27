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
    public class SmsPlugin : IPlugin
    {
        private const int MaxMessagesPerThread = 200;
        private const int MaxConversations = 250;
        private static readonly string[] _supportedTypes =
        {
            "kdeconnect.sms.messages",
            "kdeconnect.sms.request",
            "kdeconnect.sms.request_conversations",
            "kdeconnect.sms.request_conversation"
        };

        public string PluginId => "kdeconnect.sms";
        public IEnumerable<string> SupportedPacketTypes => _supportedTypes;

        private readonly ConfigService _configService;
        private readonly Func<string, string, string?>? _contactNameResolver;
        private readonly ConcurrentDictionary<(string DeviceId, long ThreadId), SmsConversationItem> _conversations = new();

        public SmsPlugin(ConfigService configService, Func<string, string, string?>? contactNameResolver = null)
        {
            _configService = configService;
            _contactNameResolver = contactNameResolver;
        }

        private static (string DeviceId, long ThreadId) MakeKey(string? deviceId, long threadId)
        {
            return ((deviceId ?? string.Empty).Trim().ToUpperInvariant(), threadId);
        }

        private string ResolveContactDisplayName(string deviceId, string address)
        {
            if (string.IsNullOrWhiteSpace(address) || address.StartsWith("Thread #", StringComparison.OrdinalIgnoreCase))
                return address;

            if (_contactNameResolver != null && !string.IsNullOrWhiteSpace(deviceId))
            {
                try
                {
                    string? resolved = _contactNameResolver(deviceId, address);
                    if (!string.IsNullOrWhiteSpace(resolved))
                        return resolved;
                }
                catch { }
            }

            return address;
        }

        public int RefreshContactNames(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return 0;

            string normDev = deviceId.Trim().ToUpperInvariant();
            int changed = 0;

            foreach (var kvp in _conversations)
            {
                if (!string.Equals(kvp.Key.DeviceId, normDev, StringComparison.Ordinal))
                    continue;

                var conv = kvp.Value;
                string resolved = ResolveContactDisplayName(conv.DeviceId, conv.Address);
                if (!string.Equals(conv.ContactName, resolved, StringComparison.Ordinal))
                {
                    conv.ContactName = resolved;
                    changed++;
                }
            }

            if (changed > 0)
            {
                EventBus.Publish(new SmsMessagesReceivedEvent(deviceId, new List<SmsMessageItem>()));
            }

            return changed;
        }

        public IReadOnlyList<SmsConversationItem> GetConversations()
        {
            return _conversations.Values
                .OrderByDescending(c => c.LastTimestamp)
                .ToList();
        }

        public void ImportConversations(IEnumerable<SmsConversationItem>? items)
        {
            _conversations.Clear();
            if (items == null) return;
            foreach (var item in items)
            {
                if (item != null)
                {
                    _conversations[MakeKey(item.DeviceId, item.ThreadId)] = item;
                }
            }
        }

        public IReadOnlyList<SmsMessageItem> GetMessagesForThread(string deviceId, long threadId)
        {
            if (_conversations.TryGetValue(MakeKey(deviceId, threadId), out var conv))
            {
                lock (conv.Messages)
                {
                    return conv.Messages.OrderBy(m => m.Timestamp).ToList();
                }
            }

            // Backward fallback only if legacy record had blank DeviceId
            if (!string.IsNullOrEmpty(deviceId) && _conversations.TryGetValue(MakeKey(string.Empty, threadId), out var legacy))
            {
                lock (legacy.Messages)
                {
                    return legacy.Messages.OrderBy(m => m.Timestamp).ToList();
                }
            }

            return Array.Empty<SmsMessageItem>();
        }

        public IReadOnlyList<SmsMessageItem> GetMessagesForThread(long threadId)
        {
            var match = _conversations.FirstOrDefault(kvp => kvp.Key.ThreadId == threadId).Value;
            if (match == null) return Array.Empty<SmsMessageItem>();
            lock (match.Messages)
            {
                return match.Messages.OrderBy(m => m.Timestamp).ToList();
            }
        }

        public async Task RequestConversationsAsync(DeviceSession session)
        {
            if (DaemonIpcService.IsUiSubprocess)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand
                {
                    Command = "request_sms_conversations",
                    DeviceId = session.DeviceId
                });
                return;
            }

            try
            {
                var body = new SmsRequestConversationsBody();
                await session.SendPacketAsync("kdeconnect.sms.request_conversations", body);
                EventBus.Publish(new LogMessageEvent("INFO", "SMS", $"Requested SMS conversations from {session.DeviceName}"));
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("WARN", "SMS", $"Failed to request conversations from {session.DeviceName}: {ex.Message}"));
            }
        }

        public async Task RequestConversationHistoryAsync(DeviceSession session, long threadId)
        {
            if (DaemonIpcService.IsUiSubprocess)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand
                {
                    Command = "request_sms_thread",
                    DeviceId = session.DeviceId,
                    ThreadId = threadId
                });
                return;
            }

            try
            {
                var body = new SmsRequestConversationBody
                {
                    ThreadId = threadId,
                    RangeStartTimestamp = 0,
                    NumberToRequest = 50
                };
                await session.SendPacketAsync("kdeconnect.sms.request_conversation", body);
                EventBus.Publish(new LogMessageEvent("INFO", "SMS", $"Requested thread history {threadId} from {session.DeviceName}"));
            }
            catch (Exception ex)
            {
                EventBus.Publish(new LogMessageEvent("WARN", "SMS", $"Failed to request thread {threadId}: {ex.Message}"));
            }
        }

        public async Task<bool> SendSmsAsync(DeviceSession session, string address, string textMessage)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(textMessage))
                {
                    return false;
                }

                if (DaemonIpcService.IsUiSubprocess)
                {
                    DaemonIpcService.SendCommand(new DaemonIpcCommand
                    {
                        Command = "send_sms",
                        DeviceId = session.DeviceId,
                        ExtraId = address,
                        Text = textMessage
                    });

                    long proxyThreadId = GetOrCreateThreadIdForAddress(session.DeviceId, address);
                    var optimisticMsg = new SmsMessageItem
                    {
                        Id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        ThreadId = proxyThreadId,
                        Address = address,
                        Body = textMessage,
                        Timestamp = DateTime.Now,
                        Type = 2,
                        Read = true,
                        DeviceId = session.DeviceId,
                        DeviceName = session.DeviceName
                    };
                    AddOrUpdateMessage(optimisticMsg, session.DeviceId, session.DeviceName);
                    EventBus.Publish(new SmsSentResultEvent(session.DeviceId, true, address, textMessage));
                    return true;
                }

                var req = new SmsRequestBody
                {
                    Version = 2,
                    Addresses = new List<SmsAddress> { new() { Address = address } },
                    MessageBody = textMessage,
                    SubId = -1
                };

                await session.SendPacketAsync("kdeconnect.sms.request", req);

                // Add local optimistic message to conversation
                long threadId = GetOrCreateThreadIdForAddress(session.DeviceId, address);
                var sentMsg = new SmsMessageItem
                {
                    Id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ThreadId = threadId,
                    Address = address,
                    Body = textMessage,
                    Timestamp = DateTime.Now,
                    Type = 2, // Sent
                    Read = true,
                    DeviceId = session.DeviceId,
                    DeviceName = session.DeviceName
                };

                AddOrUpdateMessage(sentMsg, session.DeviceId, session.DeviceName);
                EventBus.Publish(new SmsSentResultEvent(session.DeviceId, true, address, textMessage));
                EventBus.Publish(new LogMessageEvent("INFO", "SMS", $"Sent SMS to {address}: {textMessage}"));
                return true;
            }
            catch (Exception ex)
            {
                EventBus.Publish(new SmsSentResultEvent(session.DeviceId, false, address, textMessage));
                EventBus.Publish(new LogMessageEvent("WARN", "SMS", $"Failed to send SMS to {address}: {ex.Message}"));
                return false;
            }
        }

        public async Task HandlePacketAsync(DeviceSession session, string packetType, JsonElement rawBody, long packetId)
        {
            if (packetType == "kdeconnect.sms.messages")
            {
                if (rawBody.TryGetProperty("messages", out var messagesArray) && messagesArray.ValueKind == JsonValueKind.Array)
                {
                    var parsedMessages = new List<SmsMessageItem>();

                    foreach (var msgElem in messagesArray.EnumerateArray())
                    {
                        try
                        {
                            long id = msgElem.TryGetProperty("_id", out var idProp) ? idProp.GetInt64() : 0;
                            long threadId = msgElem.TryGetProperty("thread_id", out var tProp) ? tProp.GetInt64() : 0;
                            string body = msgElem.TryGetProperty("body", out var bProp) ? bProp.GetString() ?? "" : "";
                            long dateMs = msgElem.TryGetProperty("date", out var dProp) ? dProp.GetInt64() : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            int type = msgElem.TryGetProperty("type", out var typeProp) ? typeProp.GetInt32() : 1;
                            int readVal = msgElem.TryGetProperty("read", out var rProp) ? rProp.GetInt32() : 1;
                            long subId = msgElem.TryGetProperty("sub_id", out var sProp) ? sProp.GetInt64() : -1;

                            string address = "";
                            if (msgElem.TryGetProperty("addresses", out var addrProp) && addrProp.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var a in addrProp.EnumerateArray())
                                {
                                    if (a.TryGetProperty("address", out var addrStr))
                                    {
                                        address = addrStr.GetString() ?? "";
                                        if (!string.IsNullOrEmpty(address)) break;
                                    }
                                }
                            }

                            if (string.IsNullOrEmpty(address))
                            {
                                address = $"Thread #{threadId}";
                            }

                            DateTime timestamp = DateTimeOffset.FromUnixTimeMilliseconds(dateMs).LocalDateTime;

                            var item = new SmsMessageItem
                            {
                                Id = id,
                                ThreadId = threadId,
                                Address = address,
                                Body = body,
                                Timestamp = timestamp,
                                Type = type,
                                Read = readVal == 1,
                                SubId = subId,
                                DeviceId = session.DeviceId,
                                DeviceName = session.DeviceName
                            };

                            AddOrUpdateMessage(item, session.DeviceId, session.DeviceName);
                            parsedMessages.Add(item);
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"[SmsPlugin] Error parsing message: {ex.Message}");
                        }
                    }

                    if (parsedMessages.Count > 0)
                    {
                        EventBus.Publish(new SmsMessagesReceivedEvent(session.DeviceId, parsedMessages));
                        EventBus.Publish(new LogMessageEvent("DEBUG", "SMS", $"Received {parsedMessages.Count} SMS messages from {session.DeviceName}"));
                    }
                }
            }

            await Task.CompletedTask;
        }

        private void AddOrUpdateMessage(SmsMessageItem msg, string deviceId = "", string deviceName = "")
        {
            string devId = !string.IsNullOrEmpty(msg.DeviceId) ? msg.DeviceId : deviceId;
            string devName = !string.IsNullOrEmpty(msg.DeviceName) ? msg.DeviceName : deviceName;
            var key = MakeKey(devId, msg.ThreadId);

            var conv = _conversations.GetOrAdd(key, k => new SmsConversationItem
            {
                ThreadId = k.ThreadId,
                Address = msg.Address,
                ContactName = ResolveContactDisplayName(devId, msg.Address),
                LastMessage = msg.Body,
                LastTimestamp = msg.Timestamp,
                DeviceId = devId,
                DeviceName = devName
            });

            if (string.IsNullOrEmpty(conv.DeviceId) && !string.IsNullOrEmpty(devId))
            {
                conv.DeviceId = devId;
            }
            if (string.IsNullOrEmpty(conv.DeviceName) && !string.IsNullOrEmpty(devName))
            {
                conv.DeviceName = devName;
            }

            lock (conv.Messages)
            {
                // Avoid duplicate messages with same ID
                var existingIndex = conv.Messages.FindIndex(m => m.Id == msg.Id && msg.Id != 0);
                if (existingIndex >= 0)
                {
                    conv.Messages[existingIndex] = msg;
                }
                else
                {
                    conv.Messages.Add(msg);
                    if (conv.Messages.Count > MaxMessagesPerThread)
                    {
                        conv.Messages.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
                        conv.Messages.RemoveRange(0, conv.Messages.Count - MaxMessagesPerThread);
                    }
                }

                if (msg.Timestamp >= conv.LastTimestamp)
                {
                    conv.LastMessage = msg.Body;
                    conv.LastTimestamp = msg.Timestamp;
                    if (!string.IsNullOrWhiteSpace(msg.Address) && !msg.Address.StartsWith("Thread #", StringComparison.OrdinalIgnoreCase))
                    {
                        conv.Address = msg.Address;
                        string resolved = ResolveContactDisplayName(devId, msg.Address);
                        // Never overwrite an already-resolved contact name back to the raw address
                        if (!string.Equals(resolved, msg.Address, StringComparison.Ordinal) ||
                            string.IsNullOrWhiteSpace(conv.ContactName) ||
                            string.Equals(conv.ContactName, conv.Address, StringComparison.Ordinal) ||
                            conv.ContactName.StartsWith("Thread #", StringComparison.OrdinalIgnoreCase))
                        {
                            conv.ContactName = resolved;
                        }
                    }
                }
            }

            if (_conversations.Count > MaxConversations)
            {
                try
                {
                    var oldest = _conversations.OrderBy(kvp => kvp.Value.LastTimestamp).FirstOrDefault();
                    if (oldest.Value != null && oldest.Key != key)
                    {
                        _conversations.TryRemove(oldest.Key, out _);
                    }
                }
                catch { }
            }
        }

        private long GetOrCreateThreadIdForAddress(string deviceId, string address)
        {
            string normDev = (deviceId ?? string.Empty).Trim().ToUpperInvariant();
            string normAddr = PhoneNumberNormalizer.Normalize(address);

            var existing = _conversations.FirstOrDefault(kvp =>
            {
                if (!string.Equals(kvp.Key.DeviceId, normDev, StringComparison.Ordinal))
                    return false;
                if (string.Equals(kvp.Value.Address, address, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!string.IsNullOrEmpty(normAddr))
                {
                    string existingNorm = PhoneNumberNormalizer.Normalize(kvp.Value.Address);
                    return string.Equals(existingNorm, normAddr, StringComparison.Ordinal);
                }
                return false;
            }).Value;

            if (existing != null) return existing.ThreadId;

            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        public void Dispose()
        {
            _conversations.Clear();
        }
    }
}
