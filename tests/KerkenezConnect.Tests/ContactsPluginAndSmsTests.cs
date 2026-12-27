using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using KerkenezConnect.Models;
using KerkenezConnect.Network;
using KerkenezConnect.Pairing;
using KerkenezConnect.Plugins;
using KerkenezConnect.Services;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class ContactsPluginAndSmsTests
    {
        private static DeviceSession CreateProxySession(PairingManager pairing, string deviceId, string deviceName)
        {
            return new DeviceSession(
                new ConnectedSessionInfo
                {
                    DeviceId = deviceId,
                    DeviceName = deviceName,
                    DeviceType = "phone",
                    IsPaired = true
                },
                pairing);
        }

        [Fact]
        public void ParsePackets_SkipsUidsKeyAndHandlesNumericOrStringTimestamps()
        {
            using var uidsDoc = JsonDocument.Parse("""
            {
                "uids": ["1", "2", "3"],
                "1": 1700000000100,
                "2": "1700000000200",
                "3": 0
            }
            """);

            var map = ContactsPlugin.ParseUidsTimestampsPacket(uidsDoc.RootElement);
            Assert.Equal(3, map.Count);
            Assert.False(map.ContainsKey("uids"));
            Assert.Equal(1700000000100L, map["1"]);
            Assert.Equal(1700000000200L, map["2"]);
            Assert.Equal(0L, map["3"]);

            using var vcardsDoc = JsonDocument.Parse("""
            {
                "uids": ["1"],
                "1": "BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Ali\r\nTEL:+905321112233\r\nEND:VCARD\r\n"
            }
            """);

            var vcards = ContactsPlugin.ParseVCardsPacket(vcardsDoc.RootElement);
            Assert.Single(vcards);
            Assert.Equal("1", vcards[0].Uid);
        }

        [Fact]
        public async Task ContactsPlugin_RemoteCapabilityMissing_FailsFastWithoutTimeout()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "kc_cp_cap_" + Guid.NewGuid().ToString("N"));
            try
            {
                var config = new ConfigService();
                var pairing = new PairingManager(config);
                var session = CreateProxySession(pairing, "dev-no-cap", "NoCapPhone");
                session.SetRemoteCapabilitiesForTesting(incoming: new[] { "kdeconnect.ping" });

                using var plugin = new ContactsPlugin(new ContactsStoreService(tempDir))
                {
                    BatchTimeout = TimeSpan.FromSeconds(10),
                    PostSyncTrimAction = null,
                    SendPacketOverride = (s, type, body) => throw new InvalidOperationException("Should not send packets when capability missing!")
                };

                await plugin.SyncContactsAsync(session);

                var status = plugin.GetStatus("dev-no-cap");
                Assert.NotNull(status);
                Assert.False(status!.IsSyncing);
                Assert.Contains("disabled", status.LastError, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task ContactsPlugin_ChunkedSync12_OmittedUidCompletesAndNoOpSkipsFetch()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "kc_cp_chunk_" + Guid.NewGuid().ToString("N"));
            try
            {
                var config = new ConfigService();
                var pairing = new PairingManager(config);
                var session = CreateProxySession(pairing, "dev-chunk", "ChunkPhone");
                session.SetRemoteCapabilitiesForTesting(incoming: new[] { ContactsPlugin.RequestUidsPacketType });

                var store = new ContactsStoreService(tempDir);
                using var plugin = new ContactsPlugin(store)
                {
                    BatchTimeout = TimeSpan.FromSeconds(3),
                    PostSyncTrimAction = null
                };

                // 26 UIDs -> batches of 12, 12, 2
                var uidCount = 26;
                var chunkSizes = new List<int>();
                bool omitUid26 = true;
                int vcardRequestsInRun = 0;

                plugin.SendPacketOverride = async (s, type, body) =>
                {
                    if (type == ContactsPlugin.RequestUidsPacketType)
                    {
                        var dict = new Dictionary<string, object> { ["uids"] = Enumerable.Range(1, uidCount).Select(i => i.ToString()).ToList() };
                        for (int i = 1; i <= uidCount; i++) dict[i.ToString()] = 1000L + i;
                        string json = JsonSerializer.Serialize(dict);
                        using var doc = JsonDocument.Parse(json);
                        await plugin.HandlePacketAsync(s, ContactsPlugin.ResponseUidsPacketType, doc.RootElement.Clone(), 1);
                    }
                    else if (type == ContactsPlugin.RequestVCardsPacketType)
                    {
                        vcardRequestsInRun++;
                        var req = (ContactsRequestVCardsByUidBody)body;
                        chunkSizes.Add(req.Uids.Count);
                        var resp = new Dictionary<string, object> { ["uids"] = req.Uids };
                        foreach (var uid in req.Uids)
                        {
                            // Simulate Android omitting a UID deleted mid-sync
                            if (omitUid26 && uid == "26") continue;
                            resp[uid] = $"BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Kişi {uid}\r\nTEL:+90532000{int.Parse(uid):D4}\r\nEND:VCARD\r\n";
                        }
                        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(resp));
                        await plugin.HandlePacketAsync(s, ContactsPlugin.ResponseVCardsPacketType, doc.RootElement.Clone(), 2);
                    }
                };

                await plugin.SyncContactsAsync(session);

                Assert.Equal(new[] { 12, 12, 2 }, chunkSizes);
                Assert.Equal(25, plugin.GetStatus("dev-chunk")!.ContactCount);
                Assert.Equal("Kişi 1", plugin.ResolveDisplayName("dev-chunk", "05320000001"));

                // Incremental no-op re-sync with 25 remaining UIDs -> zero vCard requests
                uidCount = 25;
                omitUid26 = false;
                vcardRequestsInRun = 0;
                await plugin.SyncContactsAsync(session);
                Assert.Equal(0, vcardRequestsInRun);
                Assert.Equal(25, plugin.GetStatus("dev-chunk")!.ContactCount);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task ContactsPlugin_AbortedSync_DoesNotCommitDeletions()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "kc_cp_abort_" + Guid.NewGuid().ToString("N"));
            try
            {
                var config = new ConfigService();
                var pairing = new PairingManager(config);
                var session = CreateProxySession(pairing, "dev-abort", "AbortPhone");
                var store = new ContactsStoreService(tempDir);

                // Seed 2 existing contacts on disk
                store.SaveContacts(new DeviceContactsCache
                {
                    DeviceId = "dev-abort",
                    SyncRevision = 1,
                    Contacts = new()
                    {
                        new ContactEntry { Uid = "1", LastModifiedMs = 100, DisplayName = "Kept One", Phones = new() { new ContactPhone { RawNumber = "+905321111111", NormalizedDigits = "905321111111" } } },
                        new ContactEntry { Uid = "2", LastModifiedMs = 100, DisplayName = "Deleted Maybe", Phones = new() { new ContactPhone { RawNumber = "+905322222222", NormalizedDigits = "905322222222" } } }
                    }
                });

                using var plugin = new ContactsPlugin(store)
                {
                    BatchTimeout = TimeSpan.FromMilliseconds(150),
                    PostSyncTrimAction = null
                };
                plugin.WarmupIndexesFromDisk(new[] { "dev-abort" });

                // Remote reports UID "2" removed and UID "3" added, then never replies to request_vcards_by_uid
                plugin.SendPacketOverride = async (s, type, body) =>
                {
                    if (type == ContactsPlugin.RequestUidsPacketType)
                    {
                        using var doc = JsonDocument.Parse("""{"uids":["1","3"],"1":100,"3":200}""");
                        await plugin.HandlePacketAsync(s, ContactsPlugin.ResponseUidsPacketType, doc.RootElement.Clone(), 1);
                    }
                };

                await plugin.SyncContactsAsync(session);

                // Existing cache must remain intact (UID "2" NOT deleted)
                var loaded = store.LoadContacts("dev-abort");
                Assert.NotNull(loaded);
                Assert.Equal(2, loaded!.Contacts.Count);
                Assert.Equal("Deleted Maybe", plugin.ResolveDisplayName("dev-abort", "05322222222"));
                Assert.Contains("timed out", plugin.GetStatus("dev-abort")!.LastError, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("Contacts plugin permission prompt", plugin.GetStatus("dev-abort")!.LastError, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void DeviceSession_ApplyRemoteCapabilities_CapturesPreTlsCapabilities()
        {
            var config = new ConfigService();
            var pairing = new PairingManager(config);
            var session = CreateProxySession(pairing, "dev-caps", "CapsPhone");

            Assert.False(session.HasReceivedRemoteCapabilities);
            session.ApplyRemoteCapabilities(
                incoming: new[] { ContactsPlugin.RequestUidsPacketType, ContactsPlugin.RequestVCardsPacketType },
                outgoing: new[] { ContactsPlugin.ResponseUidsPacketType });

            Assert.True(session.HasReceivedRemoteCapabilities);
            Assert.True(session.SupportsIncomingCapability(ContactsPlugin.RequestUidsPacketType));
            Assert.False(session.SupportsIncomingCapability("kdeconnect.nonexistent"));
        }

        [Fact]
        public async Task SmsPlugin_MultiDeviceIsolationAndLiveNameRefresh()
        {
            var config = new ConfigService();
            var pairing = new PairingManager(config);
            var devA = CreateProxySession(pairing, "dev-A", "Phone A");
            var devB = CreateProxySession(pairing, "dev-B", "Phone B");

            string? resolvedForA = null;
            using var sms = new SmsPlugin(config, (devId, addr) =>
            {
                if (devId == "dev-A" && addr.EndsWith("1234567")) return resolvedForA;
                if (devId == "dev-B" && addr.EndsWith("9999999")) return "B Contact";
                return null;
            });

            // Both phones share Android thread_id = 1
            using var msgA = JsonDocument.Parse("""{"messages":[{"_id":10,"thread_id":1,"body":"Hello A","date":1700000001000,"type":1,"read":1,"addresses":[{"address":"+905321234567"}]}]}""");
            using var msgB = JsonDocument.Parse("""{"messages":[{"_id":20,"thread_id":1,"body":"Hello B","date":1700000002000,"type":1,"read":1,"addresses":[{"address":"+905339999999"}]}]}""");

            await sms.HandlePacketAsync(devA, "kdeconnect.sms.messages", msgA.RootElement, 1);
            await sms.HandlePacketAsync(devB, "kdeconnect.sms.messages", msgB.RootElement, 2);

            var convs = sms.GetConversations();
            Assert.Equal(2, convs.Count);
            Assert.Single(sms.GetMessagesForThread("dev-A", 1));
            Assert.Equal("Hello A", sms.GetMessagesForThread("dev-A", 1)[0].Body);
            Assert.Single(sms.GetMessagesForThread("dev-B", 1));
            Assert.Equal("Hello B", sms.GetMessagesForThread("dev-B", 1)[0].Body);
            Assert.Equal("B Contact", convs.First(c => c.DeviceId == "dev-B").ContactName);
            Assert.Equal("+905321234567", convs.First(c => c.DeviceId == "dev-A").ContactName);

            // Contacts finish syncing later -> RefreshContactNames updates existing thread live
            resolvedForA = "Ahmet Yılmaz";
            Assert.Equal(1, sms.RefreshContactNames("dev-A"));
            Assert.Equal("Ahmet Yılmaz", sms.GetConversations().First(c => c.DeviceId == "dev-A").ContactName);

            // Subsequent SMS with raw address must NOT overwrite resolved name back to raw number
            resolvedForA = null;
            using var msgA2 = JsonDocument.Parse("""{"messages":[{"_id":11,"thread_id":1,"body":"Second A","date":1700000003000,"type":1,"read":1,"addresses":[{"address":"+905321234567"}]}]}""");
            await sms.HandlePacketAsync(devA, "kdeconnect.sms.messages", msgA2.RootElement, 3);
            Assert.Equal("Ahmet Yılmaz", sms.GetConversations().First(c => c.DeviceId == "dev-A").ContactName);
        }

        [Fact]
        public void PairingManager_ReloadFromDisk_CopiesEnableContactsSync()
        {
            var config = new ConfigService();
            var pairing = new PairingManager(config);
            string id = "test-contacts-toggle-" + Guid.NewGuid().ToString("N");
            try
            {
                pairing.SetPairingStatus(id, true, "AA:BB", "TogglePhone");
                Assert.True(pairing.TryGetDevice(id, out var initial) && initial!.EnableContactsSync);

                // Simulate another process updating devices.dat with EnableContactsSync = false
                var devices = config.LoadTrustedDevices();
                var target = devices.First(d => d.DeviceId == id);
                target.EnableContactsSync = false;
                config.SaveTrustedDevices(devices);

                pairing.ReloadFromDisk();
                Assert.True(pairing.TryGetDevice(id, out var reloaded) && !reloaded!.EnableContactsSync);
            }
            finally
            {
                pairing.RemoveDevice(id);
            }
        }
    }
}
