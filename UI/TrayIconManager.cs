using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Services;
using KerkenezConnect.UI.Dialogs;

namespace KerkenezConnect.UI
{
    public class TrayIconManager : IDisposable
    {
        private readonly NotifyIcon _notifyIcon;
        private readonly ContextMenuStrip _contextMenu;
        private readonly ConnectDaemonService _daemon;
        private readonly Action<int?> _openUiAction;
        private readonly Action _exitAction;

        private readonly System.Windows.Forms.Timer _singleClickTimer;
        private readonly Font _menuFontRegular = new("Segoe UI", 9F, FontStyle.Regular);
        private readonly Font _menuFontBold = new("Segoe UI", 9F, FontStyle.Bold);
        private Icon _normalIcon;
        private bool _disposed;

        public TrayIconManager(ConnectDaemonService daemon, Action<int?> openUiAction, Action exitAction)
        {
            _daemon = daemon;
            _openUiAction = openUiAction;
            _exitAction = exitAction;

            _normalIcon = LoadAppIcon();

            _contextMenu = new ContextMenuStrip
            {
                Font = _menuFontRegular
            };
            _contextMenu.Opening += (s, e) => RebuildContextMenu();

            _notifyIcon = new NotifyIcon
            {
                Icon = _normalIcon,
                Text = "Kerkenez Connect",
                ContextMenuStrip = _contextMenu,
                Visible = true
            };

            // Timer to distinguish single-click (open context menu) from double-click (open UI)
            _singleClickTimer = new System.Windows.Forms.Timer
            {
                Interval = Math.Max(150, Math.Min(300, SystemInformation.DoubleClickTime))
            };
            _singleClickTimer.Tick += (s, e) =>
            {
                _singleClickTimer.Stop();
                ShowContextMenuAtCursor();
            };

            _notifyIcon.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    _singleClickTimer.Stop();
                    _singleClickTimer.Start();
                }
            };

            _notifyIcon.MouseDoubleClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    _singleClickTimer.Stop();
                    _openUiAction(null);
                }
            };

            NotificationService.BalloonRequested += OnBalloonRequested;
            EventBus.Subscribe<BatteryStatusChangedEvent>(OnBatteryChanged);
            EventBus.Subscribe<DeviceConnectedEvent>(OnDeviceConnected);
            EventBus.Subscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);

            UpdateTooltip();
        }

        private static Icon LoadAppIcon()
        {
            try
            {
                using var stream = typeof(TrayIconManager).Assembly.GetManifestResourceStream("KerkenezConnect.KerkenezDev.ico");
                if (stream != null)
                {
                    return new Icon(stream, 16, 16);
                }
                if (File.Exists("KerkenezDev.ico"))
                {
                    return new Icon("KerkenezDev.ico", 16, 16);
                }
            }
            catch { }
            return SystemIcons.Application;
        }

        private void ShowContextMenuAtCursor()
        {
            try
            {
                var method = typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic);
                if (method != null)
                {
                    method.Invoke(_notifyIcon, null);
                    return;
                }
            }
            catch { }

            RebuildContextMenu();
            _contextMenu.Show(Cursor.Position);
        }

        private void DisposeMenuItems()
        {
            while (_contextMenu.Items.Count > 0)
            {
                var item = _contextMenu.Items[0];
                _contextMenu.Items.RemoveAt(0);
                if (item is ToolStripMenuItem menuItem)
                {
                    while (menuItem.DropDownItems.Count > 0)
                    {
                        var sub = menuItem.DropDownItems[0];
                        menuItem.DropDownItems.RemoveAt(0);
                        sub.Dispose();
                    }
                }
                item.Dispose();
            }
        }

        private void RebuildContextMenu()
        {
            DisposeMenuItems();

            // 1. Top Open App Button
            var itemOpen = new ToolStripMenuItem("📱  Open App")
            {
                Font = _menuFontBold
            };
            itemOpen.Click += (s, e) => _openUiAction(null);
            _contextMenu.Items.Add(itemOpen);

            _contextMenu.Items.Add(new ToolStripSeparator());

            // 2. Paired Devices Expandable Submenus
            var pairedDevices = _daemon.PairingManager.PairedDevices;

            if (pairedDevices.Count > 0)
            {
                foreach (var dev in pairedDevices)
                {
                    var activeSession = _daemon.ConnectionManager.ActiveSessions
                        .FirstOrDefault(sess => string.Equals(sess.DeviceId, dev.DeviceId, StringComparison.OrdinalIgnoreCase));

                    bool isConnected = activeSession != null;
                    string statusSuffix;

                    if (isConnected)
                    {
                        if (dev.LastBatteryPercent >= 0)
                        {
                            string chg = dev.IsCharging ? " ⚡" : "";
                            statusSuffix = $" ({dev.LastBatteryPercent}%{chg})";
                        }
                        else
                        {
                            statusSuffix = " (Connected)";
                        }
                    }
                    else
                    {
                        statusSuffix = " (Offline)";
                    }

                    string devIcon = DeviceIconHelper.GetDeviceIcon(dev.DeviceType);
                    var devMenu = new ToolStripMenuItem($"{devIcon}  {dev.DeviceName}{statusSuffix}")
                    {
                        Font = isConnected ? _menuFontBold : _menuFontRegular
                    };

                    // Submenu item: SMS / Messages...
                    var itemSms = new ToolStripMenuItem("💬  SMS / Messages...");
                    itemSms.Click += (s, e) =>
                    {
                        if (isConnected && activeSession != null)
                        {
                            _ = _daemon.SmsPlugin.RequestConversationsAsync(activeSession);
                        }
                        _openUiAction(1); // Tab index 1 = Messages & SMS
                    };
                    devMenu.DropDownItems.Add(itemSms);

                    // Submenu item: See Notifications...
                    var itemNotifs = new ToolStripMenuItem("🔔  See Notifications...");
                    itemNotifs.Click += (s, e) =>
                    {
                        if (isConnected && activeSession != null)
                        {
                            _ = _daemon.NotificationPlugin.RequestNotificationsAsync(activeSession);
                        }
                        _openUiAction(2); // Tab index 2 = Notifications
                    };
                    devMenu.DropDownItems.Add(itemNotifs);

                    // Submenu item: Send Ping
                    var itemPing = new ToolStripMenuItem("🔔  Send Ping")
                    {
                        Enabled = isConnected
                    };
                    itemPing.Click += async (s, e) =>
                    {
                        if (activeSession != null)
                        {
                            await _daemon.PingPlugin.SendPingAsync(activeSession, "Ping from Kerkenez Connect");
                            NotificationService.ShowToast("Ping Sent", $"Sent ping to {dev.DeviceName}.", "Kerkenez Connect");
                        }
                    };
                    devMenu.DropDownItems.Add(itemPing);

                    // Submenu item: Sync Clipboard
                    var itemSyncClip = new ToolStripMenuItem("📋  Sync Clipboard")
                    {
                        Enabled = isConnected
                    };
                    itemSyncClip.Click += async (s, e) =>
                    {
                        await _daemon.ClipboardPlugin.BroadcastLocalClipboardAsync();
                    };
                    devMenu.DropDownItems.Add(itemSyncClip);

                    devMenu.DropDownItems.Add(new ToolStripSeparator());

                    // Submenu item: Device Settings...
                    var itemDevSettings = new ToolStripMenuItem("⚙️  Device Settings...");
                    itemDevSettings.Click += (s, e) =>
                    {
                        using var dlg = new DeviceSettingsDialog(dev, _daemon);
                        if (dlg.ShowDialog() == DialogResult.OK)
                        {
                            RebuildContextMenu();
                        }
                    };
                    devMenu.DropDownItems.Add(itemDevSettings);

                    // Submenu item: Quick toggle Notifications
                    var itemDevNotifs = new ToolStripMenuItem(dev.EnableNotifications ? "🔔  Get Notifications: On" : "🔕  Get Notifications: Off");
                    itemDevNotifs.Click += (s, e) =>
                    {
                        _daemon.PairingManager.UpdateDeviceSettings(dev.DeviceId, d => d.EnableNotifications = !d.EnableNotifications);
                        _daemon.NotificationPlugin.OnNotificationSettingsChanged();
                        RebuildContextMenu();
                    };
                    devMenu.DropDownItems.Add(itemDevNotifs);

                    // Submenu item: Quick toggle Desktop Popups
                    var itemDevToasts = new ToolStripMenuItem(dev.ShowDesktopNotifications ? "🪟  Desktop Popups: On" : "🚫  Desktop Popups: Off");
                    itemDevToasts.Click += (s, e) =>
                    {
                        _daemon.PairingManager.UpdateDeviceSettings(dev.DeviceId, d => d.ShowDesktopNotifications = !d.ShowDesktopNotifications);
                        _daemon.NotificationPlugin.OnNotificationSettingsChanged();
                        RebuildContextMenu();
                    };
                    devMenu.DropDownItems.Add(itemDevToasts);

                    // Submenu item: Quick toggle Quiet Mode
                    var itemDevQuiet = new ToolStripMenuItem(dev.QuietNotifications ? "🤫  Quiet Mode: On" : "🔊  Quiet Mode: Off");
                    itemDevQuiet.Click += (s, e) =>
                    {
                        _daemon.PairingManager.UpdateDeviceSettings(dev.DeviceId, d => d.QuietNotifications = !d.QuietNotifications);
                        _daemon.NotificationPlugin.OnNotificationSettingsChanged();
                        RebuildContextMenu();
                    };
                    devMenu.DropDownItems.Add(itemDevQuiet);

                    devMenu.DropDownItems.Add(new ToolStripSeparator());

                    // Submenu item: Unpair
                    var itemUnpair = new ToolStripMenuItem("❌  Unpair Device");
                    itemUnpair.Click += (s, e) =>
                    {
                        if (MessageBox.Show($"Unpair {dev.DeviceName}?", "Kerkenez Connect", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                        {
                            if (activeSession != null)
                            {
                                _ = activeSession.UnpairAsync();
                            }
                            else
                            {
                                _daemon.PairingManager.SetPairingStatus(dev.DeviceId, false);
                            }
                            RebuildContextMenu();
                        }
                    };
                    devMenu.DropDownItems.Add(itemUnpair);

                    _contextMenu.Items.Add(devMenu);
                }
            }
            else
            {
                var itemNoDevices = new ToolStripMenuItem("📱  No devices paired")
                {
                    Enabled = false
                };
                _contextMenu.Items.Add(itemNoDevices);
            }

            _contextMenu.Items.Add(new ToolStripSeparator());

            // 3. Quick Global Actions
            var itemGlobalClip = new ToolStripMenuItem("📋  Sync Clipboard Now");
            itemGlobalClip.Click += async (s, e) =>
            {
                await _daemon.ClipboardPlugin.BroadcastLocalClipboardAsync();
            };
            _contextMenu.Items.Add(itemGlobalClip);

            var itemToggleNotifs = new ToolStripMenuItem(GetNotificationsToggleText());
            itemToggleNotifs.Click += (s, e) =>
            {
                var st = _daemon.ConfigService.Settings;
                bool currentlyEnabled = st.EnableNotificationMirroring && st.SendDesktopNotifications && st.EnableTrayNotifications;
                if (currentlyEnabled)
                {
                    st.SendDesktopNotifications = false;
                    st.EnableTrayNotifications = false;
                }
                else
                {
                    st.EnableNotificationMirroring = true;
                    st.SendDesktopNotifications = true;
                    st.EnableTrayNotifications = true;
                }
                _daemon.ConfigService.SaveConfig();
                _daemon.NotificationPlugin.OnNotificationSettingsChanged();
                itemToggleNotifs.Text = GetNotificationsToggleText();
            };
            _contextMenu.Items.Add(itemToggleNotifs);

            var itemSettings = new ToolStripMenuItem("⚙️  Settings...");
            itemSettings.Click += (s, e) => _openUiAction(4); // Tab index 4 = Settings
            _contextMenu.Items.Add(itemSettings);

            _contextMenu.Items.Add(new ToolStripSeparator());

            // 4. Exit
            var itemExit = new ToolStripMenuItem("❌  Exit Kerkenez Connect");
            itemExit.Click += (s, e) => _exitAction();
            _contextMenu.Items.Add(itemExit);
        }

        private string GetNotificationsToggleText()
        {
            var s = _daemon.ConfigService.Settings;
            bool enabled = s.EnableNotificationMirroring && s.SendDesktopNotifications && s.EnableTrayNotifications;
            return enabled
                ? "🔔  Notifications: Enabled"
                : "🔕  Notifications: Disabled";
        }

        private void OnBatteryChanged(BatteryStatusChangedEvent e)
        {
            UpdateTooltip();
        }

        private void OnDeviceConnected(DeviceConnectedEvent e)
        {
            UpdateTooltip();
        }

        private void OnDeviceDisconnected(DeviceDisconnectedEvent e)
        {
            UpdateTooltip();
        }

        private void UpdateTooltip()
        {
            try
            {
                var activeSessions = _daemon.ConnectionManager.ActiveSessions.ToList();
                if (activeSessions.Count > 0)
                {
                    var names = activeSessions.Select(s =>
                    {
                        string name = !string.IsNullOrWhiteSpace(s.DeviceName) ? s.DeviceName : s.DeviceId;
                        if (_daemon.PairingManager.TryGetDevice(s.DeviceId, out var dev) && dev != null && dev.LastBatteryPercent >= 0)
                        {
                            return $"{name} ({dev.LastBatteryPercent}%)";
                        }
                        return name;
                    });
                    string tt = $"Kerkenez Connect: {string.Join(", ", names)}";
                    if (tt.Length > 63) tt = tt.Substring(0, 60) + "...";
                    SetTooltip(tt);
                }
                else
                {
                    int pairedCount = _daemon.PairingManager.PairedDevices.Count;
                    SetTooltip(pairedCount > 0 ? $"Kerkenez Connect: {pairedCount} paired" : "Kerkenez Connect: Listening");
                }
            }
            catch { }
        }

        private void SetTooltip(string text)
        {
            if (text.Length > 63) text = text.Substring(0, 60) + "...";
            _notifyIcon.Text = text;
        }

        private void OnBalloonRequested(string title, string text, ToastIcon icon)
        {
            var s = _daemon.ConfigService.Settings;
            if (s.EnableNotificationMirroring && s.SendDesktopNotifications && s.EnableTrayNotifications)
            {
                ShowNotification(title, text, icon);
            }
        }

        public void ShowNotification(string title, string text, ToastIcon icon = ToastIcon.Info)
        {
            ToolTipIcon winIcon = icon switch
            {
                ToastIcon.Warning => ToolTipIcon.Warning,
                ToastIcon.Error => ToolTipIcon.Error,
                ToastIcon.None => ToolTipIcon.None,
                _ => ToolTipIcon.Info
            };
            ShowNotification(title, text, winIcon);
        }

        public void ShowNotification(string title, string text, ToolTipIcon icon)
        {
            try
            {
                _notifyIcon.ShowBalloonTip(3000, title, text, icon);
            }
            catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            NotificationService.BalloonRequested -= OnBalloonRequested;
            EventBus.Unsubscribe<BatteryStatusChangedEvent>(OnBatteryChanged);
            EventBus.Unsubscribe<DeviceConnectedEvent>(OnDeviceConnected);
            EventBus.Unsubscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);

            _singleClickTimer.Stop();
            _singleClickTimer.Dispose();
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            DisposeMenuItems();
            _contextMenu.Dispose();
            _menuFontRegular.Dispose();
            _menuFontBold.Dispose();
            _normalIcon.Dispose();
        }
    }
}
