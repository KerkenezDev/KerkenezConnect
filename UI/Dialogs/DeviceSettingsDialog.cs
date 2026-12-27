using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services;

namespace KerkenezConnect.UI.Dialogs
{
    public class DeviceSettingsDialog : Form
    {
        private readonly TrustedDevice _device;
        private readonly ConnectDaemonService _daemon;

        private CheckBox _chkEnableNotifs = null!;
        private CheckBox _chkShowDesktopNotifs = null!;
        private CheckBox _chkQuietNotifs = null!;
        private CheckBox _chkPersistentNotifs = null!;
        private CheckBox _chkClipboard = null!;
        private CheckBox _chkBattery = null!;
        private CheckBox _chkPauseMedia = null!;
        private CheckBox _chkContactsSync = null!;

        public DeviceSettingsDialog(TrustedDevice device, ConnectDaemonService daemon)
        {
            _device = device;
            _daemon = daemon;

            InitializeComponent();
        }

        private void InitializeComponent()
        {
            float scale = (this.DeviceDpi > 0 ? this.DeviceDpi : 96f) / 96f;

            this.Text = $"{_device.DeviceName} Settings";
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.StartPosition = FormStartPosition.CenterParent;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.ShowInTaskbar = false;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            this.ClientSize = new Size((int)(580 * scale), (int)(660 * scale));
            this.MinimumSize = new Size((int)(520 * scale), (int)(600 * scale));

            // ==================== 1. Header Banner ====================
            var pnlHeader = new Panel
            {
                Dock = DockStyle.Top,
                Height = (int)(78 * scale),
                BackColor = Color.White,
                Padding = new Padding((int)(22 * scale), (int)(12 * scale), (int)(22 * scale), (int)(12 * scale))
            };
            pnlHeader.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(226, 232, 240));
                e.Graphics.DrawLine(p, 0, pnlHeader.Height - 1, pnlHeader.Width, pnlHeader.Height - 1);
            };

            string typeIcon = DeviceIconHelper.GetDeviceIcon(_device.DeviceType);

            var lblTitle = new Label
            {
                Text = $"{typeIcon}  {_device.DeviceName}",
                Font = new Font("Segoe UI", 12.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                AutoSize = true,
                Location = new Point((int)(20 * scale), (int)(14 * scale))
            };

            string statusText = _device.IsPaired ? "✓ Paired Device" : "○ Discovered";
            string idPreview = _device.DeviceId.Length > 18 ? _device.DeviceId.Substring(0, 16) + "..." : _device.DeviceId;
            string typeDisplay = DeviceIconHelper.GetDeviceTypeDisplayName(_device.DeviceType);
            var lblSub = new Label
            {
                Text = $"{statusText}  •  ID: {idPreview}  •  Type: {typeDisplay}",
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = Color.FromArgb(100, 116, 139),
                AutoSize = true,
                Location = new Point((int)(22 * scale), (int)(44 * scale))
            };

            pnlHeader.Controls.Add(lblTitle);
            pnlHeader.Controls.Add(lblSub);

            // ==================== 2. Footer Panel ====================
            var pnlFooter = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = (int)(64 * scale),
                BackColor = Color.White,
                Padding = new Padding((int)(20 * scale), (int)(14 * scale), (int)(20 * scale), (int)(14 * scale))
            };
            pnlFooter.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(226, 232, 240));
                e.Graphics.DrawLine(p, 0, 0, pnlFooter.Width, 0);
            };

            var btnCancel = new Button
            {
                Text = "Cancel",
                Font = new Font("Segoe UI", 9F),
                Size = new Size((int)(92 * scale), (int)(36 * scale)),
                FlatStyle = FlatStyle.System,
                DialogResult = DialogResult.Cancel,
                Cursor = Cursors.Hand
            };

            var btnSave = new Button
            {
                Text = "Save & Apply",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                Size = new Size((int)(116 * scale), (int)(36 * scale)),
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            btnSave.FlatAppearance.BorderSize = 0;
            btnSave.Click += OnSaveClick;

            var pnlFooterRight = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                AutoSize = true,
                BackColor = Color.Transparent,
                Padding = Padding.Empty,
                Margin = Padding.Empty
            };
            pnlFooterRight.Controls.Add(btnSave);
            pnlFooterRight.Controls.Add(btnCancel);
            pnlFooter.Controls.Add(pnlFooterRight);

            // ==================== 3. Scrollable Body ====================
            var pnlBody = new Panel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                Padding = new Padding((int)(20 * scale), (int)(16 * scale), (int)(20 * scale), (int)(20 * scale))
            };

            var flow = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };

            int cardWidth = (int)(520 * scale);
            int rowWidth = cardWidth - (int)(32 * scale);

            // ------------------ Card 1: Notifications & Noise Control ------------------
            var cardNotifs = CreateCard(cardWidth, scale);
            cardNotifs.Controls.Add(CreateSectionHeader("🔔  Notifications & Noise Control", scale));

            // Row 1: Get Notifications from this device
            _chkEnableNotifs = new CheckBox { Checked = _device.EnableNotifications };
            var rowEnableNotifs = CreateSettingRow(
                "📥",
                "Get notifications from this device",
                "Receive and mirror alerts, incoming calls, and app notifications on this PC",
                _chkEnableNotifs,
                rowWidth,
                scale);
            cardNotifs.Controls.Add(rowEnableNotifs);

            // Row 2: Show Desktop Popup Toasts
            _chkShowDesktopNotifs = new CheckBox { Checked = _device.ShowDesktopNotifications };
            var rowShowDesktop = CreateSettingRow(
                "🪟",
                "Show Windows desktop popups (toasts)",
                "Display visual toast notification cards on Windows when alerts arrive",
                _chkShowDesktopNotifs,
                rowWidth,
                scale);
            cardNotifs.Controls.Add(rowShowDesktop);

            // Row 3: Quiet Mode (Zero Noise / Silent)
            _chkQuietNotifs = new CheckBox { Checked = _device.QuietNotifications };
            var rowQuiet = CreateSettingRow(
                "🤫",
                "Quiet mode (Zero noise / Silent)",
                "Never play notification sounds or chimes in Windows for this device",
                _chkQuietNotifs,
                rowWidth,
                scale);
            cardNotifs.Controls.Add(rowQuiet);

            // Row 4: Persistent Notifications
            _chkPersistentNotifs = new CheckBox { Checked = _device.PersistentNotifications };
            var rowPersistent = CreateSettingRow(
                "📌",
                "Persistent notification banners",
                "Keep desktop alert cards on screen until you manually close or click them",
                _chkPersistentNotifs,
                rowWidth,
                scale);
            cardNotifs.Controls.Add(rowPersistent);

            // Wire dependency state updates
            void UpdateNotifDependencies()
            {
                bool notifsOn = _chkEnableNotifs.Checked;
                rowShowDesktop.Enabled = notifsOn;
                _chkShowDesktopNotifs.Enabled = notifsOn;

                rowQuiet.Enabled = notifsOn;
                _chkQuietNotifs.Enabled = notifsOn;

                bool toastsOn = notifsOn && _chkShowDesktopNotifs.Checked;
                rowPersistent.Enabled = toastsOn;
                _chkPersistentNotifs.Enabled = toastsOn;
            }

            _chkEnableNotifs.CheckedChanged += (s, e) => UpdateNotifDependencies();
            _chkShowDesktopNotifs.CheckedChanged += (s, e) => UpdateNotifDependencies();
            UpdateNotifDependencies();

            flow.Controls.Add(cardNotifs);

            // ------------------ Card 2: Features & Integrations ------------------
            var cardFeatures = CreateCard(cardWidth, scale);
            cardFeatures.Controls.Add(CreateSectionHeader("⚡  Device Features & Integrations", scale));

            // Row 5: Clipboard Sync
            _chkClipboard = new CheckBox { Checked = _device.EnableClipboardSync };
            var rowClipboard = CreateSettingRow(
                "📋",
                "Sync clipboard with this device",
                "Automatically synchronize clipboard copy/paste bidirectionally with this device",
                _chkClipboard,
                rowWidth,
                scale);
            cardFeatures.Controls.Add(rowClipboard);

            // Row 6: Low Battery Warnings
            _chkBattery = new CheckBox { Checked = _device.EnableBatteryAlerts };
            var rowBattery = CreateSettingRow(
                "🔋",
                "Show low battery warnings",
                "Display desktop warning alerts when this device's battery level drops low",
                _chkBattery,
                rowWidth,
                scale);
            cardFeatures.Controls.Add(rowBattery);

            // Row 7: Pause Media During Calls
            _chkPauseMedia = new CheckBox { Checked = _device.PauseMediaOnCalls };
            var rowPauseMedia = CreateSettingRow(
                "⏸️",
                "Pause PC media during phone calls",
                "Automatically pause playing music/video on PC when a call rings or starts",
                _chkPauseMedia,
                rowWidth,
                scale);
            cardFeatures.Controls.Add(rowPauseMedia);

            // Row 8: Contacts Sync
            _chkContactsSync = new CheckBox { Checked = _device.EnableContactsSync };
            var rowContactsSync = CreateSettingRow(
                "👤",
                "Sync contacts from this device",
                "Cache phone contacts encrypted locally for name resolution and Contacts tab",
                _chkContactsSync,
                rowWidth,
                scale);
            cardFeatures.Controls.Add(rowContactsSync);

            flow.Controls.Add(cardFeatures);

            // ------------------ Card 3: Quick Actions & Test ------------------
            var cardActions = CreateCard(cardWidth, scale);
            cardActions.Controls.Add(CreateSectionHeader("🛠️  Quick Actions & Test", scale));

            var rowActionButtons = new FlowLayoutPanel
            {
                Width = rowWidth,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Padding = new Padding(0, (int)(4 * scale), 0, (int)(4 * scale)),
                Margin = Padding.Empty,
                BackColor = Color.Transparent
            };

            var btnTestNotif = new Button
            {
                Text = "🔔  Send Test Toast",
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size((int)(130 * scale), (int)(32 * scale)),
                Padding = new Padding((int)(10 * scale), (int)(4 * scale), (int)(10 * scale), (int)(4 * scale)),
                Margin = new Padding(0, 0, (int)(8 * scale), (int)(6 * scale)),
                BackColor = Color.FromArgb(243, 244, 246),
                ForeColor = Color.FromArgb(30, 41, 59),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            btnTestNotif.Click += (s, e) =>
            {
                bool isQuiet = _chkQuietNotifs.Checked;
                bool isPersistent = _chkPersistentNotifs.Checked;
                NotificationService.ShowToast(
                    $"Test Alert from {_device.DeviceName}",
                    isQuiet ? "Quiet mode active (100% silent, zero noise)." : "Normal mode (with system chime).",
                    _device.DeviceName,
                    ToastIcon.Info,
                    isQuiet: isQuiet,
                    isPersistent: isPersistent,
                    deviceId: _device.DeviceId,
                    deviceName: _device.DeviceName);
            };
            rowActionButtons.Controls.Add(btnTestNotif);

            var activeSession = _daemon.ConnectionManager.ActiveSessions
                .FirstOrDefault(sess => string.Equals(sess.DeviceId, _device.DeviceId, StringComparison.OrdinalIgnoreCase));

            var btnPing = new Button
            {
                Text = "⚡  Send Ping",
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size((int)(100 * scale), (int)(32 * scale)),
                Padding = new Padding((int)(10 * scale), (int)(4 * scale), (int)(10 * scale), (int)(4 * scale)),
                Margin = new Padding(0, 0, (int)(8 * scale), (int)(6 * scale)),
                Enabled = activeSession != null,
                BackColor = Color.FromArgb(243, 244, 246),
                ForeColor = Color.FromArgb(30, 41, 59),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            btnPing.Click += async (s, e) =>
            {
                if (activeSession != null)
                {
                    await _daemon.PingPlugin.SendPingAsync(activeSession, "Ping from Kerkenez Connect");
                    NotificationService.ShowToast("Ping Sent", $"Ping alert sent to {_device.DeviceName}.", "Kerkenez Connect");
                }
            };
            rowActionButtons.Controls.Add(btnPing);

            cardActions.Controls.Add(rowActionButtons);
            flow.Controls.Add(cardActions);

            pnlBody.Controls.Add(flow);

            this.Controls.Add(pnlBody);
            this.Controls.Add(pnlFooter);
            this.Controls.Add(pnlHeader);

            this.AcceptButton = btnSave;
            this.CancelButton = btnCancel;
        }

        private FlowLayoutPanel CreateCard(int width, float scale)
        {
            var card = new FlowLayoutPanel
            {
                Width = width,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = Color.White,
                Padding = new Padding((int)(16 * scale), (int)(14 * scale), (int)(16 * scale), (int)(14 * scale)),
                Margin = new Padding(0, 0, 0, (int)(14 * scale))
            };

            card.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(226, 232, 240), 1);
                e.Graphics.DrawRectangle(p, 0, 0, card.Width - 1, card.Height - 1);
            };

            return card;
        }

        private Label CreateSectionHeader(string title, float scale)
        {
            return new Label
            {
                Text = title,
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                AutoSize = true,
                Margin = new Padding(0, 0, 0, (int)(8 * scale))
            };
        }

        private Panel CreateSettingRow(
            string icon,
            string title,
            string description,
            CheckBox chk,
            int width,
            float scale)
        {
            int rowHeight = (int)(54 * scale);

            var row = new Panel
            {
                Width = width,
                Height = rowHeight,
                BackColor = Color.FromArgb(250, 250, 252),
                Margin = new Padding(0, 0, 0, (int)(6 * scale)),
                Cursor = Cursors.Hand
            };

            row.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(238, 242, 246), 1);
                e.Graphics.DrawRectangle(p, 0, 0, row.Width - 1, row.Height - 1);
            };

            // Left icon
            var lblIcon = new Label
            {
                Text = icon,
                Font = new Font("Segoe UI Emoji", 12F),
                Location = new Point((int)(10 * scale), (int)(14 * scale)),
                AutoSize = true,
                BackColor = Color.Transparent,
                Cursor = Cursors.Hand
            };

            // Right checkbox
            chk.AutoSize = true;
            chk.Location = new Point(width - (int)(32 * scale), (int)(17 * scale));
            chk.BackColor = Color.Transparent;
            chk.Cursor = Cursors.Hand;

            // Title label
            var lblTitle = new Label
            {
                Text = title,
                Font = new Font("Segoe UI", 9.25F, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                Location = new Point((int)(38 * scale), (int)(8 * scale)),
                AutoSize = true,
                BackColor = Color.Transparent,
                Cursor = Cursors.Hand
            };

            // Description label
            var lblDesc = new Label
            {
                Text = description,
                Font = new Font("Segoe UI", 8.25F, FontStyle.Regular),
                ForeColor = Color.FromArgb(100, 116, 139),
                Location = new Point((int)(38 * scale), (int)(28 * scale)),
                Width = width - (int)(78 * scale),
                Height = (int)(22 * scale),
                BackColor = Color.Transparent,
                Cursor = Cursors.Hand
            };

            // Click anywhere on row to toggle
            void Toggle(object? s, EventArgs e)
            {
                if (chk.Enabled)
                {
                    chk.Checked = !chk.Checked;
                }
            }

            row.Click += Toggle;
            lblIcon.Click += Toggle;
            lblTitle.Click += Toggle;
            lblDesc.Click += Toggle;

            // Hover effects
            void OnHoverEnter(object? s, EventArgs e)
            {
                if (chk.Enabled)
                {
                    row.BackColor = Color.FromArgb(241, 245, 249);
                }
            }

            void OnHoverLeave(object? s, EventArgs e)
            {
                row.BackColor = Color.FromArgb(250, 250, 252);
            }

            row.MouseEnter += OnHoverEnter;
            row.MouseLeave += OnHoverLeave;
            lblIcon.MouseEnter += OnHoverEnter;
            lblIcon.MouseLeave += OnHoverLeave;
            lblTitle.MouseEnter += OnHoverEnter;
            lblTitle.MouseLeave += OnHoverLeave;
            lblDesc.MouseEnter += OnHoverEnter;
            lblDesc.MouseLeave += OnHoverLeave;

            // React to enabled/disabled state
            chk.EnabledChanged += (s, e) =>
            {
                lblTitle.ForeColor = chk.Enabled ? Color.FromArgb(15, 23, 42) : Color.FromArgb(160, 174, 192);
                lblDesc.ForeColor = chk.Enabled ? Color.FromArgb(100, 116, 139) : Color.FromArgb(180, 190, 205);
                row.Cursor = chk.Enabled ? Cursors.Hand : Cursors.Default;
                lblIcon.Cursor = chk.Enabled ? Cursors.Hand : Cursors.Default;
                lblTitle.Cursor = chk.Enabled ? Cursors.Hand : Cursors.Default;
                lblDesc.Cursor = chk.Enabled ? Cursors.Hand : Cursors.Default;
            };

            row.Controls.Add(lblIcon);
            row.Controls.Add(lblTitle);
            row.Controls.Add(lblDesc);
            row.Controls.Add(chk);

            return row;
        }

        private void OnSaveClick(object? sender, EventArgs e)
        {
            _daemon.PairingManager.UpdateDeviceSettings(_device.DeviceId, dev =>
            {
                dev.EnableNotifications = _chkEnableNotifs.Checked;
                dev.ShowDesktopNotifications = _chkShowDesktopNotifs.Checked;
                dev.QuietNotifications = _chkQuietNotifs.Checked;
                dev.PersistentNotifications = _chkPersistentNotifs.Checked;
                dev.EnableClipboardSync = _chkClipboard.Checked;
                dev.EnableBatteryAlerts = _chkBattery.Checked;
                dev.PauseMediaOnCalls = _chkPauseMedia.Checked;
                dev.EnableContactsSync = _chkContactsSync.Checked;
            });

            this.DialogResult = DialogResult.OK;
            this.Close();
        }
    }
}
