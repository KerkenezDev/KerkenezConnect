using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Network;
using KerkenezConnect.Services;

namespace KerkenezConnect.Plugins
{
    /// <summary>
    /// KDE Connect Contacts protocol plugin (kdeconnect.contacts).
    /// Performs incremental UID-timestamp diffing and sequential 12-UID chunked vCard fetching.
    /// Keeps ONLY a compact PhoneLookupIndex, UID->timestamp map, and lightweight status DTO in daemon RAM;
    /// full contact entries are persisted immediately to DPAPI-encrypted per-device .dat files and dropped.
    /// </summary>
    public class ContactsPlugin : IPlugin
    {
        public const int VCardRequestBatchSize = 12;
        public const string RequestUidsPacketType = "kdeconnect.contacts.request_all_uids_timestamps";
        public const string RequestVCardsPacketType = "kdeconnect.contacts.request_vcards_by_uid";
        public const string ResponseUidsPacketType = "kdeconnect.contacts.response_uids_timestamps";
        public const string ResponseVCardsPacketType = "kdeconnect.contacts.response_vcards";

        private static readonly string[] _supportedTypes =
        {
            ResponseUidsPacketType,
            ResponseVCardsPacketType
        };

        public string PluginId => "kdeconnect.contacts";
        public IEnumerable<string> SupportedPacketTypes => _supportedTypes;

        public ContactsStoreService StoreService { get; }
        public Action<string>? OnContactsSynced { get; set; }

        internal TimeSpan BatchTimeout { get; set; } = TimeSpan.FromSeconds(15);
        internal Action? PostSyncTrimAction { get; set; } = () =>
        {
            NativeMethods.TrimWorkingSet(compactHeap: true);
            NativeMethods.EmptyWorkingSetOnly();
        };
        internal Func<DeviceSession, string, object, Task>? SendPacketOverride { get; set; }

        private sealed class DeviceIndexState
        {
            public readonly object SyncLock = new();
            public PhoneLookupIndex PhoneIndex = PhoneLookupIndex.Empty;
            public Dictionary<string, long> UidTimestamps = new(StringComparer.Ordinal);
            public DeviceContactsStatusDto Status = new();
            public CancellationTokenSource? ActiveSyncCts;
            public TaskCompletionSource<Dictionary<string, long>>? PendingUidsTcs;
            public TaskCompletionSource<List<(string Uid, string RawVCard)>>? PendingVCardsTcs;
        }

        private readonly ConcurrentDictionary<string, DeviceIndexState> _devices = new(StringComparer.OrdinalIgnoreCase);

        public ContactsPlugin(ContactsStoreService storeService)
        {
            StoreService = storeService ?? throw new ArgumentNullException(nameof(storeService));
        }

        public void WarmupIndexesFromDisk(IEnumerable<string> deviceIds)
        {
            if (deviceIds == null) return;

            foreach (var rawId in deviceIds)
            {
                if (string.IsNullOrWhiteSpace(rawId)) continue;
                var cache = StoreService.LoadContacts(rawId);
                if (cache == null) continue;

                var state = GetOrCreateState(rawId);
                var phoneIndex = PhoneLookupIndex.Build(cache.Contacts);
                var tsMap = BuildTimestampMap(cache.Contacts);
                int count = cache.Contacts?.Count ?? 0;

                lock (state.SyncLock)
                {
                    state.PhoneIndex = phoneIndex;
                    state.UidTimestamps = tsMap;
                    state.Status = new DeviceContactsStatusDto
                    {
                        DeviceId = rawId,
                        ContactCount = count,
                        LastSyncedUnixMs = cache.LastSyncedUnixMs,
                        IsSyncing = false,
                        SyncRevision = cache.SyncRevision,
                        LastError = null
                    };
                }
            }
        }

        public string? ResolveDisplayName(string deviceId, string? phoneNumber)
        {
            if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(phoneNumber))
                return null;

            if (!_devices.TryGetValue(deviceId, out var state))
                return null;

            PhoneLookupIndex idx;
            lock (state.SyncLock)
            {
                idx = state.PhoneIndex;
            }
            return idx.Resolve(phoneNumber);
        }

        public DeviceContactsStatusDto? GetStatus(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return null;
            if (!_devices.TryGetValue(deviceId, out var state)) return null;
            lock (state.SyncLock)
            {
                return CloneStatus(state.Status);
            }
        }

        public List<DeviceContactsStatusDto> GetAllStatuses()
        {
            var list = new List<DeviceContactsStatusDto>();
            foreach (var kvp in _devices)
            {
                lock (kvp.Value.SyncLock)
                {
                    list.Add(CloneStatus(kvp.Value.Status));
                }
            }
            return list;
        }

        public List<DeviceContactsStatusDto> ImportStatuses(IEnumerable<DeviceContactsStatusDto>? statuses)
        {
            var changed = new List<DeviceContactsStatusDto>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (statuses != null)
            {
                foreach (var incoming in statuses)
                {
                    if (incoming == null || string.IsNullOrWhiteSpace(incoming.DeviceId)) continue;
                    seen.Add(incoming.DeviceId);

                    var state = GetOrCreateState(incoming.DeviceId);
                    bool isDifferent;
                    lock (state.SyncLock)
                    {
                        var cur = state.Status;
                        isDifferent = cur.ContactCount != incoming.ContactCount ||
                                      cur.LastSyncedUnixMs != incoming.LastSyncedUnixMs ||
                                      cur.IsSyncing != incoming.IsSyncing ||
                                      cur.SyncRevision != incoming.SyncRevision ||
                                      !string.Equals(cur.LastError, incoming.LastError, StringComparison.Ordinal);

                        if (isDifferent)
                        {
                            state.Status = CloneStatus(incoming);
                        }
                    }

                    if (isDifferent)
                    {
                        changed.Add(CloneStatus(incoming));
                    }
                }
            }

            return changed;
        }

        public void ClearDeviceContacts(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return;

            if (_devices.TryGetValue(deviceId, out var state))
            {
                lock (state.SyncLock)
                {
                    try { state.ActiveSyncCts?.Cancel(); } catch { }
                    state.ActiveSyncCts?.Dispose();
                    state.ActiveSyncCts = null;
                    state.PendingUidsTcs?.TrySetCanceled();
                    state.PendingVCardsTcs?.TrySetCanceled();
                    state.PendingUidsTcs = null;
                    state.PendingVCardsTcs = null;
                    state.PhoneIndex = PhoneLookupIndex.Empty;
                    state.UidTimestamps.Clear();
                    state.Status = new DeviceContactsStatusDto
                    {
                        DeviceId = deviceId,
                        ContactCount = 0,
                        LastSyncedUnixMs = 0,
                        IsSyncing = false,
                        SyncRevision = state.Status.SyncRevision + 1,
                        LastError = null
                    };
                }
            }

            StoreService.DeleteContacts(deviceId);
            PublishStatus(deviceId);
        }

        public async Task SyncContactsAsync(DeviceSession session, bool forceFullSync = false, CancellationToken ct = default)
        {
            if (session == null || string.IsNullOrWhiteSpace(session.DeviceId))
                return;

            if (DaemonIpcService.IsUiSubprocess)
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand
                {
                    Command = "request_contacts",
                    DeviceId = session.DeviceId,
                    Flag = forceFullSync
                });
                return;
            }

            string deviceId = session.DeviceId;
            var state = GetOrCreateState(deviceId);

            // Fast capability check: distinguish "plugin disabled on phone" from "0 contacts / permission denied"
            if (session.HasReceivedRemoteCapabilities &&
                !session.SupportsIncomingCapability(RequestUidsPacketType))
            {
                lock (state.SyncLock)
                {
                    state.Status.DeviceId = deviceId;
                    state.Status.IsSyncing = false;
                    state.Status.LastError = "Contacts sync is disabled in KDE Connect on this phone.";
                }
                PublishStatus(deviceId);
                EventBus.Publish(new LogMessageEvent("INFO", "CONTACTS", $"[{session.DeviceName}] Contacts plugin is not enabled on the remote device."));
                return;
            }

            CancellationTokenSource linkedCts;
            lock (state.SyncLock)
            {
                // Cancel any prior in-flight sync for this device
                if (state.ActiveSyncCts != null)
                {
                    try { state.ActiveSyncCts.Cancel(); } catch { }
                    state.ActiveSyncCts.Dispose();
                }

                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                state.ActiveSyncCts = linkedCts;
                state.Status.DeviceId = deviceId;
                state.Status.IsSyncing = true;
                state.Status.LastError = null;
            }

            PublishStatus(deviceId);

            try
            {
                // Ensure index timestamps are warmed if cache exists on disk
                Dictionary<string, long> cachedTimestamps;
                lock (state.SyncLock)
                {
                    cachedTimestamps = forceFullSync
                        ? new Dictionary<string, long>(StringComparer.Ordinal)
                        : new Dictionary<string, long>(state.UidTimestamps, StringComparer.Ordinal);
                }

                // Step 1: Request all UIDs and timestamps
                var uidsTcs = new TaskCompletionSource<Dictionary<string, long>>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (state.SyncLock)
                {
                    state.PendingUidsTcs = uidsTcs;
                }

                await SendPacketAsync(session, RequestUidsPacketType, new ContactsRequestAllUidsTimestampsBody()).ConfigureAwait(false);

                Dictionary<string, long> remoteMap;
                try
                {
                    remoteMap = await WaitWithTimeoutAsync(uidsTcs.Task, BatchTimeout, linkedCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    lock (state.SyncLock)
                    {
                        if (ReferenceEquals(state.PendingUidsTcs, uidsTcs))
                            state.PendingUidsTcs = null;
                    }
                }

                // Step 2: Diff remote UIDs against cached timestamps
                var deletedUids = new List<string>();
                if (!forceFullSync)
                {
                    foreach (var localUid in cachedTimestamps.Keys)
                    {
                        if (!remoteMap.ContainsKey(localUid))
                        {
                            deletedUids.Add(localUid);
                        }
                    }
                }

                var fetchUids = new List<string>();
                foreach (var kvp in remoteMap)
                {
                    if (forceFullSync ||
                        !cachedTimestamps.TryGetValue(kvp.Key, out long localTs) ||
                        kvp.Value == 0 ||
                        localTs != kvp.Value)
                    {
                        fetchUids.Add(kvp.Key);
                    }
                }

                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                // Fast no-op path when nothing changed
                if (!forceFullSync && fetchUids.Count == 0 && deletedUids.Count == 0)
                {
                    lock (state.SyncLock)
                    {
                        state.Status.LastSyncedUnixMs = nowMs;
                        state.Status.IsSyncing = false;
                        state.Status.LastError = null;
                        state.Status.ContactCount = remoteMap.Count;
                    }
                    PublishStatus(deviceId);
                    EventBus.Publish(new LogMessageEvent("DEBUG", "CONTACTS", $"[{session.DeviceName}] Contacts up to date ({remoteMap.Count})."));
                    return;
                }

                // Step 3: Load existing cache into a temporary working dictionary (dropped before returning!)
                var workingContacts = new Dictionary<string, ContactEntry>(StringComparer.Ordinal);
                int prevRevision = 0;
                if (!forceFullSync)
                {
                    var existingCache = StoreService.LoadContacts(deviceId);
                    if (existingCache != null)
                    {
                        prevRevision = existingCache.SyncRevision;
                        if (existingCache.Contacts != null)
                        {
                            foreach (var entry in existingCache.Contacts)
                            {
                                if (entry != null && !string.IsNullOrWhiteSpace(entry.Uid))
                                {
                                    workingContacts[entry.Uid] = entry;
                                }
                            }
                        }
                    }
                }
                else
                {
                    lock (state.SyncLock)
                    {
                        prevRevision = state.Status.SyncRevision;
                    }
                }

                // Fetch changed/missing UIDs in sequential chunks of VCardRequestBatchSize (12)
                for (int offset = 0; offset < fetchUids.Count; offset += VCardRequestBatchSize)
                {
                    linkedCts.Token.ThrowIfCancellationRequested();

                    int count = Math.Min(VCardRequestBatchSize, fetchUids.Count - offset);
                    var chunk = fetchUids.GetRange(offset, count);

                    var vcardsTcs = new TaskCompletionSource<List<(string Uid, string RawVCard)>>(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (state.SyncLock)
                    {
                        state.PendingVCardsTcs = vcardsTcs;
                    }

                    await SendPacketAsync(session, RequestVCardsPacketType, new ContactsRequestVCardsByUidBody { Uids = chunk }).ConfigureAwait(false);

                    List<(string Uid, string RawVCard)> batchEntries;
                    try
                    {
                        // Resolve on receiving the SINGLE response_vcards packet (Android omits UIDs deleted mid-sync)
                        batchEntries = await WaitWithTimeoutAsync(vcardsTcs.Task, BatchTimeout, linkedCts.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (state.SyncLock)
                        {
                            if (ReferenceEquals(state.PendingVCardsTcs, vcardsTcs))
                                state.PendingVCardsTcs = null;
                        }
                    }

                    foreach (var (uid, rawVCard) in batchEntries)
                    {
                        long ts = remoteMap.TryGetValue(uid, out long remoteTs) ? remoteTs : 0;
                        var parsed = VCardCodec.ParseSingleVCard(rawVCard, uid, ts);
                        if (parsed != null)
                        {
                            workingContacts[uid] = parsed;
                        }
                    }
                }

                // Step 4: Only commit deletions after ALL requested batches succeeded
                foreach (var delUid in deletedUids)
                {
                    workingContacts.Remove(delUid);
                }

                var sortedContacts = workingContacts.Values
                    .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(c => c.Uid, StringComparer.Ordinal)
                    .ToList();

                int newRevision = prevRevision + 1;
                var updatedCache = new DeviceContactsCache
                {
                    DeviceId = deviceId,
                    LastSyncedUnixMs = nowMs,
                    SyncRevision = newRevision,
                    Contacts = sortedContacts
                };

                bool saved = StoreService.SaveContacts(updatedCache);
                var newPhoneIndex = PhoneLookupIndex.Build(sortedContacts);
                var newTsMap = BuildTimestampMap(sortedContacts);
                int finalCount = sortedContacts.Count;

                // Release full contact objects immediately before trimming
                workingContacts.Clear();
                sortedContacts.Clear();
                updatedCache.Contacts.Clear();

                lock (state.SyncLock)
                {
                    state.PhoneIndex = newPhoneIndex;
                    state.UidTimestamps = newTsMap;
                    state.Status = new DeviceContactsStatusDto
                    {
                        DeviceId = deviceId,
                        ContactCount = finalCount,
                        LastSyncedUnixMs = nowMs,
                        IsSyncing = false,
                        SyncRevision = newRevision,
                        LastError = saved ? null : "Failed to persist encrypted contacts cache."
                    };
                }

                PublishStatus(deviceId);
                OnContactsSynced?.Invoke(deviceId);

                EventBus.Publish(new LogMessageEvent(
                    "INFO",
                    "CONTACTS",
                    $"[{session.DeviceName}] Synced {finalCount} contacts (fetched {fetchUids.Count}, removed {deletedUids.Count})."));

                try { PostSyncTrimAction?.Invoke(); } catch { }
            }
            catch (OperationCanceledException)
            {
                bool superseded;
                lock (state.SyncLock)
                {
                    superseded = !ReferenceEquals(state.ActiveSyncCts, linkedCts);
                    if (!superseded)
                    {
                        state.Status.IsSyncing = false;
                        state.Status.LastError = "Contacts sync cancelled or superseded.";
                    }
                }
                if (!superseded)
                {
                    PublishStatus(deviceId);
                }
            }
            catch (TimeoutException)
            {
                lock (state.SyncLock)
                {
                    if (ReferenceEquals(state.ActiveSyncCts, linkedCts))
                    {
                        state.Status.IsSyncing = false;
                        state.Status.LastError = "Contacts sync timed out. Open KDE Connect on your phone, select this PC, and approve the Contacts plugin permission prompt.";
                    }
                }
                PublishStatus(deviceId);
                EventBus.Publish(new LogMessageEvent("WARN", "CONTACTS", $"[{session.DeviceName}] Contacts sync timed out; existing cache left unchanged."));
                try { PostSyncTrimAction?.Invoke(); } catch { }
            }
            catch (Exception ex)
            {
                lock (state.SyncLock)
                {
                    if (ReferenceEquals(state.ActiveSyncCts, linkedCts))
                    {
                        state.Status.IsSyncing = false;
                        state.Status.LastError = $"Contacts sync failed: {ex.Message}";
                    }
                }
                PublishStatus(deviceId);
                EventBus.Publish(new LogMessageEvent("WARN", "CONTACTS", $"[{session.DeviceName}] Contacts sync error: {ex.Message}"));
                try { PostSyncTrimAction?.Invoke(); } catch { }
            }
            finally
            {
                lock (state.SyncLock)
                {
                    if (ReferenceEquals(state.ActiveSyncCts, linkedCts))
                    {
                        state.ActiveSyncCts = null;
                    }
                }
                linkedCts.Dispose();
            }
        }

        public Task HandlePacketAsync(DeviceSession session, string packetType, JsonElement rawBody, long packetId)
        {
            if (session == null || string.IsNullOrWhiteSpace(session.DeviceId))
                return Task.CompletedTask;

            if (!_devices.TryGetValue(session.DeviceId, out var state))
                return Task.CompletedTask;

            if (string.Equals(packetType, ResponseUidsPacketType, StringComparison.OrdinalIgnoreCase))
            {
                var uidTimestamps = ParseUidsTimestampsPacket(rawBody);
                TaskCompletionSource<Dictionary<string, long>>? tcs;
                lock (state.SyncLock)
                {
                    tcs = state.PendingUidsTcs;
                }
                tcs?.TrySetResult(uidTimestamps);
            }
            else if (string.Equals(packetType, ResponseVCardsPacketType, StringComparison.OrdinalIgnoreCase))
            {
                var vcards = ParseVCardsPacket(rawBody);
                TaskCompletionSource<List<(string Uid, string RawVCard)>>? tcs;
                lock (state.SyncLock)
                {
                    tcs = state.PendingVCardsTcs;
                }
                tcs?.TrySetResult(vcards);
            }

            return Task.CompletedTask;
        }

        public static Dictionary<string, long> ParseUidsTimestampsPacket(JsonElement rawBody)
        {
            var map = new Dictionary<string, long>(StringComparer.Ordinal);
            if (rawBody.ValueKind != JsonValueKind.Object)
                return map;

            foreach (var prop in rawBody.EnumerateObject())
            {
                // Protocol quirk: "uids" array is mixed at the root alongside "<uid>": <timestamp>
                if (string.Equals(prop.Name, "uids", StringComparison.OrdinalIgnoreCase))
                    continue;

                long ts = 0;
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out long n))
                {
                    ts = n;
                }
                else if (prop.Value.ValueKind == JsonValueKind.String && long.TryParse(prop.Value.GetString(), out long s))
                {
                    ts = s;
                }
                else if (prop.Value.ValueKind != JsonValueKind.Null)
                {
                    continue;
                }

                map[prop.Name] = ts;
            }

            return map;
        }

        public static List<(string Uid, string RawVCard)> ParseVCardsPacket(JsonElement rawBody)
        {
            var list = new List<(string Uid, string RawVCard)>();
            if (rawBody.ValueKind != JsonValueKind.Object)
                return list;

            foreach (var prop in rawBody.EnumerateObject())
            {
                // Skip root "uids" array metadata key
                if (string.Equals(prop.Name, "uids", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    string? rawVCard = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(rawVCard))
                    {
                        list.Add((prop.Name, rawVCard));
                    }
                }
            }

            return list;
        }

        private Task SendPacketAsync<T>(DeviceSession session, string packetType, T body)
        {
            if (SendPacketOverride != null)
            {
                return SendPacketOverride(session, packetType, body!);
            }
            return session.SendPacketAsync(packetType, body);
        }

        private static async Task<T> WaitWithTimeoutAsync<T>(Task<T> task, TimeSpan timeout, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delayTask = Task.Delay(timeout, timeoutCts.Token);
            var completed = await Task.WhenAny(task, delayTask).ConfigureAwait(false);
            if (completed == task)
            {
                timeoutCts.Cancel();
                return await task.ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0.#}s.");
        }

        private DeviceIndexState GetOrCreateState(string deviceId)
        {
            return _devices.GetOrAdd(deviceId, id => new DeviceIndexState
            {
                Status = new DeviceContactsStatusDto { DeviceId = id }
            });
        }

        private void PublishStatus(string deviceId)
        {
            var status = GetStatus(deviceId);
            if (status != null)
            {
                EventBus.Publish(new ContactsUpdatedEvent(
                    status.DeviceId,
                    status.ContactCount,
                    status.IsSyncing,
                    status.LastSyncedUnixMs,
                    status.LastError));
            }
        }

        private static Dictionary<string, long> BuildTimestampMap(IEnumerable<ContactEntry>? contacts)
        {
            var map = new Dictionary<string, long>(StringComparer.Ordinal);
            if (contacts == null) return map;
            foreach (var c in contacts)
            {
                if (c != null && !string.IsNullOrWhiteSpace(c.Uid))
                {
                    map[c.Uid] = c.LastModifiedMs;
                }
            }
            return map;
        }

        private static DeviceContactsStatusDto CloneStatus(DeviceContactsStatusDto src)
        {
            return new DeviceContactsStatusDto
            {
                DeviceId = src.DeviceId,
                ContactCount = src.ContactCount,
                LastSyncedUnixMs = src.LastSyncedUnixMs,
                IsSyncing = src.IsSyncing,
                SyncRevision = src.SyncRevision,
                LastError = src.LastError
            };
        }

        public void Dispose()
        {
            foreach (var kvp in _devices)
            {
                lock (kvp.Value.SyncLock)
                {
                    try { kvp.Value.ActiveSyncCts?.Cancel(); } catch { }
                    kvp.Value.ActiveSyncCts?.Dispose();
                    kvp.Value.ActiveSyncCts = null;
                    kvp.Value.PendingUidsTcs?.TrySetCanceled();
                    kvp.Value.PendingVCardsTcs?.TrySetCanceled();
                    kvp.Value.PhoneIndex = PhoneLookupIndex.Empty;
                    kvp.Value.UidTimestamps.Clear();
                }
            }
            _devices.Clear();
        }
    }
}
