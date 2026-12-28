using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.UI.Controls;
using KerkenezConnect.UI.Dialogs;
using KerkenezConnect.UI.Tabs;

namespace KerkenezConnect.UI
{
    public class MainForm : Form
    {
        private readonly ConnectDaemonService _daemon;

        private SidebarNav _sidebar = null!;
        private Panel _contentPanel = null!;
        private StatusStrip _statusStrip = null!;
        private ToolStripStatusLabel _lblStatus = null!;
        private ToolStripStatusLabel _lblMetrics = null!;

        private DevicesView? _devicesView;
        private QuickShareView? _quickShareView;
        private SecondDisplayView? _secondDisplayView;
        private RcloneView? _rcloneView;
        private SmsView? _smsView;
        private bool _isRcloneTabNotifiedOpen;
        private ContactsView? _contactsView;
        private NotificationsView? _notificationsView;
        private ClipboardView? _clipboardView;
        private SettingsView? _settingsView;
        private LogsView? _logsView;

        private Panel _pnlMentalReminderBanner = null!;
        private SidebarTab? _mentalPreviousTab;
        private Action<MentalExportSessionResult>? _mentalSessionCallback;
        private bool _isMentalExportActive;

        public bool SuppressFirstRunShortcutsPrompt { get; set; }
        public bool IsMentalExportActive => _isMentalExportActive;
        internal bool IsMentalReminderVisible => _pnlMentalReminderBanner?.Visible ?? false;

        private readonly Dictionary<SidebarTab, UserControl> _tabs = new();
        public List<string> PendingStagedNearbyPaths { get; private set; } = new();
        private bool _disposed;

        public MainForm(ConnectDaemonService daemon)
        {
            _daemon = daemon;
            this.AutoScaleMode = AutoScaleMode.Dpi;

            InitializeComponent();
            ApplyWindowDimensions(true);

            EventBus.Subscribe<DeviceConnectedEvent>(OnDeviceConnected);
            EventBus.Subscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);
            EventBus.Subscribe<BatteryStatusChangedEvent>(OnBatteryChanged);

            UpdateStatusStrip();
        }

        private void InitializeComponent()
        {
            // Title & Icon
            this.Text = "Kerkenez Connect";
            LoadAppIcon();

            this.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.KeyPreview = true;

            // 1. Status Strip
            _statusStrip = new StatusStrip
            {
                Dock = DockStyle.Bottom,
                BackColor = Color.FromArgb(242, 244, 247),
                Font = new Font("Segoe UI", 8.5F),
                Height = 26
            };

            _lblStatus = new ToolStripStatusLabel
            {
                Text = "Ready - KDE Connect Protocol v8",
                Spring = true,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(50, 50, 50)
            };

            _lblMetrics = new ToolStripStatusLabel
            {
                Text = $"Port: {_daemon.ConfigService.Settings.TcpPort} (TCP/UDP)",
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = Color.FromArgb(80, 80, 80)
            };

            _statusStrip.Items.Add(_lblStatus);
            _statusStrip.Items.Add(_lblMetrics);

            // 2. Content Panel (tabs are created lazily on first visit to minimize memory & GDI handles)
            _contentPanel = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(248, 249, 250)
            };

            // 2b. Subtle reminder banner when user switches away from Contacts during active Mental export
            _pnlMentalReminderBanner = new Panel
            {
                Dock = DockStyle.Top,
                Height = 36,
                BackColor = Color.FromArgb(254, 243, 199),
                Padding = new Padding(14, 4, 14, 4),
                Visible = false
            };
            _pnlMentalReminderBanner.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(252, 211, 77));
                e.Graphics.DrawLine(p, 0, _pnlMentalReminderBanner.Height - 1, _pnlMentalReminderBanner.Width, _pnlMentalReminderBanner.Height - 1);
            };
            var lblReminder = new Label
            {
                Text = "Mental export in progress — return to Contacts to approve or cancel.",
                Dock = DockStyle.Fill,
                ForeColor = Color.FromArgb(146, 64, 14),
                Font = new Font("Segoe UI", 8.75F, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft
            };
            var btnReturn = new Button
            {
                Text = "Return to Contacts",
                Dock = DockStyle.Right,
                Width = 132,
                BackColor = Color.White,
                ForeColor = Color.FromArgb(146, 64, 14),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 8.25F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnReturn.FlatAppearance.BorderColor = Color.FromArgb(245, 158, 11);
            btnReturn.Click += (s, e) => ShowTab(SidebarTab.Contacts);
            _pnlMentalReminderBanner.Controls.Add(lblReminder);
            _pnlMentalReminderBanner.Controls.Add(btnReturn);

            // 3. Sidebar Nav (matches KerkenezTicket sidebar)
            _sidebar = new SidebarNav();
            _sidebar.IsCollapsed = _daemon.ConfigService.Settings.CollapseSidebarByDefault;
            _sidebar.TabChanged += (s, tab) => ShowTab(tab);

            // Add controls
            this.Controls.Add(_contentPanel);
            this.Controls.Add(_pnlMentalReminderBanner);
            this.Controls.Add(_sidebar);
            this.Controls.Add(_statusStrip);

            // Initial view (lazily instantiates only DevicesView)
            ShowTab(SidebarTab.Devices);
        }

        internal QuickShareView? QuickShareViewIfLoaded => _quickShareView;
        internal SecondDisplayView? SecondDisplayViewIfLoaded => _secondDisplayView;
        internal RcloneView? RcloneViewIfLoaded => _rcloneView;
        internal ContactsView? ContactsViewIfLoaded => _contactsView;
        internal SidebarTab ActiveTab => _sidebar.SelectedTab;

        private UserControl GetOrCreateTab(SidebarTab tab)
        {
            if (_tabs.TryGetValue(tab, out var existing))
            {
                return existing;
            }

            UserControl created = tab switch
            {
                SidebarTab.Devices => _devicesView = new DevicesView(_daemon),
                SidebarTab.QuickShare => _quickShareView = new QuickShareView(_daemon),
                SidebarTab.SecondDisplay => _secondDisplayView = new SecondDisplayView(_daemon),
                SidebarTab.Rclone => _rcloneView = new RcloneView(_daemon),
                SidebarTab.Sms => _smsView = new SmsView(_daemon),
                SidebarTab.Contacts => _contactsView = new ContactsView(_daemon, OpenSmsForContact),
                SidebarTab.Notifications => _notificationsView = new NotificationsView(_daemon),
                SidebarTab.Clipboard => _clipboardView = new ClipboardView(_daemon),
                SidebarTab.Settings => _settingsView = new SettingsView(_daemon),
                SidebarTab.Logs => _logsView = new LogsView(_daemon),
                _ => _devicesView = new DevicesView(_daemon)
            };

            _tabs[tab] = created;
            _contentPanel.Controls.Add(created);

            if (tab == SidebarTab.QuickShare && _quickShareView != null && PendingStagedNearbyPaths.Count > 0)
            {
                var pending = PendingStagedNearbyPaths.ToList();
                PendingStagedNearbyPaths.Clear();
                _quickShareView.StagePaths(pending);
            }

            return created;
        }

        public void OpenNearbySend(IReadOnlyList<string> paths)
        {
            PendingStagedNearbyPaths = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            ShowTab(SidebarTab.QuickShare);
            if (_quickShareView != null && PendingStagedNearbyPaths.Count > 0)
            {
                var pending = PendingStagedNearbyPaths.ToList();
                PendingStagedNearbyPaths.Clear();
                _quickShareView.StagePaths(pending);
            }
        }

        public void OpenSmsForContact(string deviceId, string phoneNumber, string? displayName = null)
        {
            ShowTab(SidebarTab.Sms);
            _smsView?.OpenNewSmsForContact(deviceId, phoneNumber, displayName);
        }

        public bool HasActiveModalDialog()
        {
            foreach (Form f in Application.OpenForms)
            {
                if (!ReferenceEquals(f, this) && f.Modal && f.Visible)
                {
                    return true;
                }
            }
            return false;
        }

        public void StartMentalExportSession(string? preferredDeviceId, Action<MentalExportSessionResult> onCompleted, bool restorePreviousTabOnFinish = true)
        {
            if (_isMentalExportActive)
            {
                onCompleted(MentalExportSessionResult.Cancelled());
                return;
            }

            _mentalPreviousTab = ActiveTab;
            ShowTab(SidebarTab.Contacts);

            var paired = _daemon.PairingManager.PairedDevices
                .OrderBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            string? chosenDeviceId = null;

            if (!string.IsNullOrWhiteSpace(preferredDeviceId) &&
                paired.Any(d => string.Equals(d.DeviceId, preferredDeviceId, StringComparison.OrdinalIgnoreCase)))
            {
                chosenDeviceId = preferredDeviceId;
            }
            else if (paired.Count == 1)
            {
                chosenDeviceId = paired[0].DeviceId;
            }
            else if (paired.Count >= 2)
            {
                var onlineIds = new HashSet<string>(
                    _daemon.ConnectionManager.ActiveSessions.Select(s => s.DeviceId),
                    StringComparer.OrdinalIgnoreCase);

                var choices = paired.Select(d => new MentalDeviceChoice
                {
                    DeviceId = d.DeviceId,
                    DeviceName = string.IsNullOrWhiteSpace(d.DeviceName) ? d.DeviceId : d.DeviceName,
                    DeviceType = d.DeviceType,
                    IsOnline = onlineIds.Contains(d.DeviceId),
                    ContactCount = _daemon.ContactsPlugin.GetStatus(d.DeviceId)?.ContactCount ?? 0
                }).ToList();

                using var picker = new MentalDevicePickerDialog(choices);
                if (picker.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(picker.SelectedDeviceId))
                {
                    if (restorePreviousTabOnFinish && _mentalPreviousTab.HasValue)
                    {
                        ShowTab(_mentalPreviousTab.Value);
                    }
                    _mentalPreviousTab = null;
                    onCompleted(MentalExportSessionResult.Cancelled());
                    return;
                }
                chosenDeviceId = picker.SelectedDeviceId;
            }

            _isMentalExportActive = true;
            _mentalSessionCallback = onCompleted;
            UpdateMentalReminderBanner();

            _contactsView?.BeginMentalExportSession(chosenDeviceId, result =>
            {
                _isMentalExportActive = false;
                var prevTab = _mentalPreviousTab;
                _mentalPreviousTab = null;
                var cb = _mentalSessionCallback;
                _mentalSessionCallback = null;
                UpdateMentalReminderBanner();

                if (restorePreviousTabOnFinish && prevTab.HasValue && prevTab.Value != SidebarTab.Contacts)
                {
                    ShowTab(prevTab.Value);
                }

                cb?.Invoke(result);
            });
        }

        private void UpdateMentalReminderBanner()
        {
            if (_pnlMentalReminderBanner == null) return;
            _pnlMentalReminderBanner.Visible = _isMentalExportActive && ActiveTab != SidebarTab.Contacts;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_isMentalExportActive)
            {
                _isMentalExportActive = false;
                var cb = _mentalSessionCallback;
                _mentalSessionCallback = null;
                _contactsView?.EndMentalExportSession();
                UpdateMentalReminderBanner();
                cb?.Invoke(MentalExportSessionResult.Cancelled());
            }
            base.OnFormClosing(e);
        }

        public void RefreshDevicesIfLoaded()
        {
            _devicesView?.RefreshDevicesList();
        }

        private void LoadAppIcon()
        {
            try
            {
                using var stream = typeof(MainForm).Assembly.GetManifestResourceStream("KerkenezConnect.app.ico");
                if (stream != null)
                {
                    this.Icon = new Icon(stream);
                    return;
                }
                if (File.Exists("app.ico"))
                {
                    this.Icon = new Icon("app.ico");
                    return;
                }
            }
            catch { }
            this.Icon = SystemIcons.Application;
        }

        public void ApplyWindowDimensions(bool force = true)
        {
            var currentScreen = Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen ?? Screen.AllScreens.FirstOrDefault();
            var workingArea = currentScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);

            var s = _daemon.ConfigService.Settings;
            double widthScale = (s.WindowWidthScale > 0.1 && s.WindowWidthScale <= 1.0) ? s.WindowWidthScale : 0.60;
            double heightScale = (s.WindowHeightScale > 0.1 && s.WindowHeightScale <= 1.0) ? s.WindowHeightScale : 0.56;

            int targetWidth = (int)Math.Round(workingArea.Width * widthScale);
            int targetHeight = (int)Math.Round(workingArea.Height * heightScale);

            int minWidth = Math.Min(780, workingArea.Width);
            int minHeight = Math.Min(480, workingArea.Height);

            targetWidth = Math.Clamp(targetWidth, minWidth, workingArea.Width);
            targetHeight = Math.Clamp(targetHeight, minHeight, workingArea.Height);

            this.MinimumSize = new Size(minWidth, minHeight);
            this.Size = new Size(targetWidth, targetHeight);
            this.StartPosition = FormStartPosition.Manual;
            this.Location = new Point(
                workingArea.Left + Math.Max(0, (workingArea.Width - targetWidth) / 2),
                workingArea.Top + Math.Max(0, (workingArea.Height - targetHeight) / 2)
            );
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ApplyWindowDimensions(true);
            this.BeginInvoke(new Action(() =>
            {
                _smsView?.ApplySavedRightPaneWidth();
                _contactsView?.ApplySavedRightPaneWidth();
                _notificationsView?.ApplySavedRightPaneWidth();

                if (!SuppressFirstRunShortcutsPrompt && _daemon.ConfigService.IsFirstRun && !ShortcutService.ShortcutsExist)
                {
                    try
                    {
                        var res = MessageBox.Show(
                            this,
                            "Welcome to Kerkenez Connect!\r\n\r\nWould you like to create Desktop and Start Menu shortcuts for easy access?",
                            "Create Shortcuts",
                            MessageBoxButtons.YesNo,
                            MessageBoxIcon.Question);

                        if (res == DialogResult.Yes)
                        {
                            ShortcutService.CreateShortcuts(createDesktop: true, createStartMenu: true);
                        }
                    }
                    catch { }
                }
            }));
        }

        public void ShowTab(SidebarTab tab)
        {
            var activeTab = GetOrCreateTab(tab);
            _sidebar.SelectedTab = tab;

            foreach (var kvp in _tabs)
            {
                kvp.Value.Visible = (kvp.Key == tab);
            }

            activeTab.BringToFront();
            if (activeTab is SmsView smsView)
            {
                this.BeginInvoke(new Action(smsView.ApplySavedRightPaneWidth));
            }
            else if (activeTab is ContactsView contactsView)
            {
                contactsView.RefreshView();
                this.BeginInvoke(new Action(contactsView.ApplySavedRightPaneWidth));
            }
            else if (activeTab is NotificationsView notifView)
            {
                this.BeginInvoke(new Action(notifView.ApplySavedRightPaneWidth));
            }
            else if (activeTab is QuickShareView qsView)
            {
                qsView.RefreshView();
            }
            else if (activeTab is SecondDisplayView sdView)
            {
                sdView.RefreshView();
            }
            else if (activeTab is RcloneView rcloneView)
            {
                rcloneView.RefreshView();
            }

            if (DaemonIpcService.IsUiSubprocess)
            {
                bool shouldBeOpen = tab == SidebarTab.Rclone;
                if (shouldBeOpen != _isRcloneTabNotifiedOpen)
                {
                    _isRcloneTabNotifiedOpen = shouldBeOpen;
                    DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "rclone_ui_tab_open", Flag = shouldBeOpen });
                }
            }

            UpdateMentalReminderBanner();
        }

        private void UpdateStatusStrip()
        {
            if (this.InvokeRequired)
            {
                this.BeginInvoke(new Action(UpdateStatusStrip));
                return;
            }

            int pairedCount = _daemon.PairingManager.PairedDevices.Count;
            var activeSessions = _daemon.ConnectionManager.ActiveSessions.ToList();

            if (activeSessions.Count > 0)
            {
                var deviceDescriptions = activeSessions.Select(s =>
                {
                    string name = !string.IsNullOrWhiteSpace(s.DeviceName) ? s.DeviceName : s.DeviceId;
                    string pairedStr = s.IsPaired ? "Paired" : "Unpaired";
                    return $"{name} ({pairedStr})";
                });

                _lblStatus.Text = $"Connected to {string.Join(", ", deviceDescriptions)}";

                var batteryParts = new List<string>();
                foreach (var session in activeSessions)
                {
                    string name = !string.IsNullOrWhiteSpace(session.DeviceName) ? session.DeviceName : session.DeviceId;
                    if (_daemon.PairingManager.TryGetDevice(session.DeviceId, out var dev) && dev != null && dev.LastBatteryPercent >= 0)
                    {
                        string chg = dev.IsCharging ? " ⚡" : "";
                        batteryParts.Add($"{name}: {dev.LastBatteryPercent}%{chg}");
                    }
                }

                if (batteryParts.Count > 0)
                {
                    _lblMetrics.Text = $"{string.Join(" | ", batteryParts)} | Port: {_daemon.ConfigService.Settings.TcpPort}";
                }
                else
                {
                    _lblMetrics.Text = $"Port: {_daemon.ConfigService.Settings.TcpPort}";
                }

                _sidebar.FooterStatusText = $"Connected: {string.Join(", ", activeSessions.Select(s => !string.IsNullOrWhiteSpace(s.DeviceName) ? s.DeviceName : s.DeviceId))}";
            }
            else
            {
                _lblStatus.Text = "Listening for Android devices on local network...";
                _lblMetrics.Text = $"Port: {_daemon.ConfigService.Settings.TcpPort}";
                _sidebar.FooterStatusText = pairedCount > 0 ? $"Paired: {pairedCount} device{(pairedCount > 1 ? "s" : "")}" : "No devices connected";
            }
        }

        private void OnDeviceConnected(DeviceConnectedEvent e) => UpdateStatusStrip();
        private void OnDeviceDisconnected(DeviceDisconnectedEvent e) => UpdateStatusStrip();
        private void OnBatteryChanged(BatteryStatusChangedEvent e) => UpdateStatusStrip();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing)
                {
                    if (DaemonIpcService.IsUiSubprocess)
                    {
                        if (_isRcloneTabNotifiedOpen)
                        {
                            _isRcloneTabNotifiedOpen = false;
                            DaemonIpcService.SendCommand(new DaemonIpcCommand { Command = "rclone_ui_tab_open", Flag = false });
                        }

                        var summary = _daemon.RcloneDaemonManager.GetRuntimeSummary();
                        bool hasActiveRclone = summary != null && (
                            summary.Shares.Any(s => s.IsActive) ||
                            summary.WebServes.Any(w => w.IsActive) ||
                            summary.Transfers.Any(t => string.Equals(t.Status, "Running", StringComparison.OrdinalIgnoreCase)));
                        if (hasActiveRclone)
                        {
                            DaemonIpcService.SendCommand(new DaemonIpcCommand
                            {
                                Command = "show_toast",
                                ExtraId = "LAN Share",
                                Text = "Continuing in background — manage from tray"
                            });
                        }
                    }

                    EventBus.Unsubscribe<DeviceConnectedEvent>(OnDeviceConnected);
                    EventBus.Unsubscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);
                    EventBus.Unsubscribe<BatteryStatusChangedEvent>(OnBatteryChanged);

                    foreach (var kvp in _tabs)
                    {
                        kvp.Value.Dispose();
                    }
                    _tabs.Clear();
                }
            }
            base.Dispose(disposing);
        }
    }
}
