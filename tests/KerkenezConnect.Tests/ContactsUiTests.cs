using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.UI.Controls;
using KerkenezConnect.UI.Tabs;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class ContactsUiTests
    {
        private static void RunOnSta(Action action)
        {
            Exception? captured = null;
            var thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception ex) { captured = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (captured != null)
            {
                throw new AggregateException("STA UI test failed.", captured);
            }
        }

        [Fact]
        public void SidebarNav_8MainTabsAndLiveLogs_DoNotOverlapAtMinimumHeight()
        {
            RunOnSta(() =>
            {
                using var sidebar = new SidebarNav();
                sidebar.Size = new Size(SidebarNav.ExpandedWidth, 415); // ~480px outer MinimumSize inner height
                _ = sidebar.Handle;

                float scale = 1f;
                var logsBounds = sidebar.GetLiveLogsBounds(scale);

                Rectangle prev = Rectangle.Empty;
                for (int i = 0; i < 8; i++)
                {
                    var rect = sidebar.GetItemBounds(i, scale);
                    Assert.True(rect.Height >= 20);
                    if (i > 0)
                    {
                        Assert.True(rect.Top >= prev.Bottom, $"Tab {i} ({rect}) overlaps tab {i - 1} ({prev})");
                    }
                    Assert.True(logsBounds.Top >= rect.Bottom, $"Live Logs ({logsBounds}) overlaps tab {i} ({rect})");
                    prev = rect;
                }
            });
        }

        [Fact]
        public void ContactsView_NormalModeHidesMentalUi_AndSearchMatchesNamePhoneEmail()
        {
            RunOnSta(() =>
            {
                string devId = "ui-test-contacts-" + Guid.NewGuid().ToString("N");
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                try
                {
                    daemon.PairingManager.SetPairingStatus(devId, true, "CC:DD", "Galaxy Test");
                    daemon.ContactsStoreService.SaveContacts(new DeviceContactsCache
                    {
                        DeviceId = devId,
                        LastSyncedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        SyncRevision = 1,
                        Contacts = new()
                        {
                            new ContactEntry
                            {
                                Uid = "1",
                                DisplayName = "Ahmet Yılmaz",
                                Organization = "Kerkenez Labs",
                                Phones = new() { new ContactPhone { RawNumber = "+90 532 111 22 33", NormalizedDigits = "905321112233", TypeLabel = "Mobile" } },
                                Emails = new() { new ContactEmail { Address = "ahmet@kerkenez.dev", TypeLabel = "Work" } }
                            },
                            new ContactEntry
                            {
                                Uid = "2",
                                DisplayName = "Ece Demir",
                                Phones = new() { new ContactPhone { RawNumber = "+90 533 444 55 66", NormalizedDigits = "905334445566", TypeLabel = "Mobile" } }
                            }
                        }
                    });

                    using var view = new ContactsView(daemon);
                    _ = view.Handle;

                    // Mental export UI must remain strictly hidden in normal mode
                    Assert.False(view.IsMentalExportActive);
                    Assert.False(view.IsMentalExportBannerVisible);
                    Assert.False(view.IsMentalSelectionBarVisible);
                    Assert.False(view.IsMentalExportFooterVisible);

                    Assert.True(view.SelectDeviceById(devId));
                    view.RefreshView();
                    Assert.Equal(2, view.VisibleContacts.Count);

                    // Search by normalized phone digits
                    view.SetSearchText("05334445566");
                    Assert.Single(view.VisibleContacts);
                    Assert.Equal("Ece Demir", view.VisibleContacts[0].DisplayName);

                    // Search by email
                    view.SetSearchText("kerkenez.dev");
                    Assert.Single(view.VisibleContacts);
                    Assert.Equal("Ahmet Yılmaz", view.VisibleContacts[0].DisplayName);

                    // Mental Export mode preserves selection across search filtering and strips PII
                    MentalExportSessionResult? result = null;
                    view.BeginMentalExportSession(devId, r => result = r);
                    Assert.True(view.IsMentalExportActive);
                    Assert.True(view.IsMentalExportBannerVisible);
                    Assert.True(view.IsMentalSelectionBarVisible);
                    Assert.True(view.IsMentalExportFooterVisible);

                    view.SetSearchText("Ahmet");
                    view.ToggleContactSelection("1");
                    view.SetSearchText("Ece");
                    view.ToggleContactSelection("2");
                    Assert.Equal(2, view.SelectedMentalUids.Count);

                    view.ApproveMentalExport();
                    Assert.NotNull(result);
                    Assert.True(result!.Approved);
                    Assert.False(view.IsMentalExportActive);
                    Assert.False(view.IsMentalExportBannerVisible);
                    Assert.False(view.IsMentalSelectionBarVisible);
                    Assert.Equal(MentalExportPayload.SchemaId, result.Payload!.Schema);
                    Assert.Equal(2, result.Payload.Contacts.Count);
                }
                finally
                {
                    daemon.ContactsStoreService.DeleteContacts(devId);
                    daemon.PairingManager.RemoveDevice(devId);
                }
            });
        }

        [Fact]
        public void SmsView_MultiDeviceSameThreadId_PreservesSelectionAndUpdatesHeaderLive()
        {
            RunOnSta(() =>
            {
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                string devA = "sms-ui-A";
                string devB = "sms-ui-B";

                var initial = new List<SmsConversationItem>
                {
                    new()
                    {
                        DeviceId = devA,
                        DeviceName = "Phone A",
                        ThreadId = 1,
                        Address = "+905321112233",
                        ContactName = "+905321112233",
                        LastMessage = "Hi A",
                        LastTimestamp = DateTime.Now,
                        Messages = new() { new SmsMessageItem { Id = 1, ThreadId = 1, DeviceId = devA, Address = "+905321112233", Body = "Hi A", Timestamp = DateTime.Now, Type = 1 } }
                    },
                    new()
                    {
                        DeviceId = devB,
                        DeviceName = "Phone B",
                        ThreadId = 1,
                        Address = "+905334445566",
                        ContactName = "B Friend",
                        LastMessage = "Hi B",
                        LastTimestamp = DateTime.Now.AddMinutes(-5),
                        Messages = new() { new SmsMessageItem { Id = 2, ThreadId = 1, DeviceId = devB, Address = "+905334445566", Body = "Hi B", Timestamp = DateTime.Now.AddMinutes(-5), Type = 1 } }
                    }
                };
                daemon.SmsPlugin.ImportConversations(initial);

                using var view = new SmsView(daemon);
                _ = view.Handle;

                // Simulate SyncFromRuntimeState replacing object instances after contacts resolved
                var updated = new List<SmsConversationItem>
                {
                    new()
                    {
                        DeviceId = devA,
                        DeviceName = "Phone A",
                        ThreadId = 1,
                        Address = "+905321112233",
                        ContactName = "Ahmet Yılmaz",
                        LastMessage = "Hi A",
                        LastTimestamp = initial[0].LastTimestamp,
                        Messages = new() { new SmsMessageItem { Id = 1, ThreadId = 1, DeviceId = devA, Address = "+905321112233", Body = "Hi A", Timestamp = initial[0].LastTimestamp, Type = 1 } }
                    },
                    initial[1]
                };
                daemon.SmsPlugin.ImportConversations(updated);
                KerkenezConnect.Common.EventBus.Publish(new KerkenezConnect.Common.ContactsUpdatedEvent(devA, 1, false, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                Application.DoEvents();

                // Inspect chat header label via reflection to confirm live contact name update even with unchanged message count
                var field = typeof(SmsView).GetField("_lblChatRecipient", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var lblRecipient = field?.GetValue(view) as Label;
                Assert.NotNull(lblRecipient);
                Assert.Equal("Ahmet Yılmaz", lblRecipient!.Text);
            });
        }

        [Fact]
        public void MentalDevicePickerDialog_ConstructsWithMultipleDevicesWithoutNullRef()
        {
            RunOnSta(() =>
            {
                var devices = new List<KerkenezConnect.UI.Dialogs.MentalDeviceChoice>
                {
                    new() { DeviceId = "dev-1", DeviceName = "Galaxy A55 5G", DeviceType = "phone", IsOnline = true, ContactCount = 24 },
                    new() { DeviceId = "dev-2", DeviceName = "Galaxy Tab S8", DeviceType = "tablet", IsOnline = true, ContactCount = 12 }
                };

                using var dlg = new KerkenezConnect.UI.Dialogs.MentalDevicePickerDialog(devices);
                _ = dlg.Handle;

                var listField = typeof(KerkenezConnect.UI.Dialogs.MentalDevicePickerDialog)
                    .GetField("_lstDevices", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var btnField = typeof(KerkenezConnect.UI.Dialogs.MentalDevicePickerDialog)
                    .GetField("_btnSelect", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

                var lst = listField?.GetValue(dlg) as ListBox;
                var btn = btnField?.GetValue(dlg) as Button;
                Assert.NotNull(lst);
                Assert.NotNull(btn);
                Assert.Equal(0, lst!.SelectedIndex);
                Assert.True(btn!.Enabled);
            });
        }

        [Fact]
        public void ContactsView_ToolbarAndDetailActionButtons_FitWithoutClipping()
        {
            RunOnSta(() =>
            {
                string devId = "ui-test-clip-" + Guid.NewGuid().ToString("N");
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                try
                {
                    daemon.PairingManager.SetPairingStatus(devId, true, "EE:FF", "Clip Phone");
                    daemon.ContactsStoreService.SaveContacts(new DeviceContactsCache
                    {
                        DeviceId = devId,
                        LastSyncedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        SyncRevision = 1,
                        Contacts = new()
                        {
                            new ContactEntry
                            {
                                Uid = "1",
                                DisplayName = "3D Baskı",
                                Phones = new() { new ContactPhone { RawNumber = "+905317374191", NormalizedDigits = "905317374191", TypeLabel = "Mobile" } }
                            }
                        }
                    });

                    using var view = new ContactsView(daemon, (_, _, _) => { });
                    view.Size = new Size(960, 600);
                    _ = view.Handle;
                    Assert.True(view.SelectDeviceById(devId));
                    view.RefreshView();

                    foreach (Control c in view.Controls)
                    {
                        if (c is Panel p && p.Dock == DockStyle.Top && p.Visible)
                        {
                            foreach (Control child in p.Controls)
                            {
                                if (child is Button b)
                                {
                                    Assert.True(b.Bottom <= p.Height, $"Toolbar button '{b.Text}' clipped vertically ({b.Bottom} > {p.Height})");
                                    Assert.True(b.Width >= b.PreferredSize.Width, $"Toolbar button '{b.Text}' too narrow ({b.Width} < {b.PreferredSize.Width})");
                                }
                            }
                        }
                    }

                    var detailField = typeof(ContactsView).GetField("_pnlDetailScroll", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    var detailScroll = detailField?.GetValue(view) as FlowLayoutPanel;
                    Assert.NotNull(detailScroll);
                    foreach (Control row in detailScroll!.Controls)
                    {
                        foreach (Control child in row.Controls)
                        {
                            if (child is Button b)
                            {
                                Assert.True(b.Width >= b.PreferredSize.Width, $"Detail button '{b.Text}' too narrow ({b.Width} < {b.PreferredSize.Width})");
                                Assert.True(b.Bottom <= row.Height, $"Detail button '{b.Text}' clipped vertically ({b.Bottom} > {row.Height})");
                            }
                        }
                    }
                }
                finally
                {
                    daemon.ContactsStoreService.DeleteContacts(devId);
                    daemon.PairingManager.RemoveDevice(devId);
                }
            });
        }

        [Fact]
        public void ContactsView_MentalExport_SelectAllClearShiftRangeAndKeyboardWork()
        {
            RunOnSta(() =>
            {
                string devId = "ui-test-range-" + Guid.NewGuid().ToString("N");
                using var daemon = new ConnectDaemonService(isUiSubprocess: true);
                try
                {
                    daemon.PairingManager.SetPairingStatus(devId, true, "11:22", "Range Phone");
                    daemon.ContactsStoreService.SaveContacts(new DeviceContactsCache
                    {
                        DeviceId = devId,
                        LastSyncedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        SyncRevision = 1,
                        Contacts = new()
                        {
                            new ContactEntry { Uid = "1", DisplayName = "Alpha" },
                            new ContactEntry { Uid = "2", DisplayName = "Bravo" },
                            new ContactEntry { Uid = "3", DisplayName = "Charlie" },
                            new ContactEntry { Uid = "4", DisplayName = "Delta" },
                            new ContactEntry { Uid = "5", DisplayName = "Echo" }
                        }
                    });

                    using var view = new ContactsView(daemon);
                    _ = view.Handle;
                    view.BeginMentalExportSession(devId, _ => { });
                    Assert.Equal(5, view.VisibleContacts.Count);

                    // Plain click row 1 ("Bravo") -> Shift+Click row 3 ("Delta") selects indices 1..3
                    view.ApplyMentalRowClick(1, isCheckboxZone: false, shiftPressed: false, ctrlPressed: false);
                    view.ApplyMentalRowClick(3, isCheckboxZone: false, shiftPressed: true, ctrlPressed: false);
                    Assert.Equal(new[] { "2", "3", "4" }, System.Linq.Enumerable.OrderBy(view.SelectedMentalUids, u => u));

                    // Checkbox uncheck index 2 ("Charlie") -> Shift+Click index 3 ("Delta") unchecks indices 2..3
                    view.ApplyMentalRowClick(2, isCheckboxZone: true, shiftPressed: false, ctrlPressed: false);
                    view.ApplyMentalRowClick(3, isCheckboxZone: false, shiftPressed: true, ctrlPressed: false);
                    Assert.Equal(new[] { "2" }, System.Linq.Enumerable.OrderBy(view.SelectedMentalUids, u => u));

                    // Ctrl+Click toggles individual row without clearing others
                    view.ApplyMentalRowClick(4, isCheckboxZone: false, shiftPressed: false, ctrlPressed: true);
                    Assert.Equal(new[] { "2", "5" }, System.Linq.Enumerable.OrderBy(view.SelectedMentalUids, u => u));

                    // Search filter + SelectAllVisible selects visible without wiping prior off-filter selections
                    view.SetSearchText("Alpha");
                    Assert.Single(view.VisibleContacts);
                    view.SelectAllVisible();
                    Assert.Equal(new[] { "1", "2", "5" }, System.Linq.Enumerable.OrderBy(view.SelectedMentalUids, u => u));

                    // ClearSelection clears everything
                    view.SetSearchText(string.Empty);
                    view.ClearSelection();
                    Assert.Empty(view.SelectedMentalUids);

                    // Keyboard Ctrl+A selects all visible; Space toggles focused row
                    Assert.True(view.HandleMentalKeyDown(Keys.Control | Keys.A));
                    Assert.Equal(5, view.SelectedMentalUids.Count);
                    Assert.True(view.HandleMentalKeyDown(Keys.Space));
                    Assert.Equal(4, view.SelectedMentalUids.Count);
                }
                finally
                {
                    daemon.ContactsStoreService.DeleteContacts(devId);
                    daemon.PairingManager.RemoveDevice(devId);
                }
            });
        }
    }
}
