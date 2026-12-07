using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using KerkenezConnect.Common;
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
        private SmsView? _smsView;
        private NotificationsView? _notificationsView;
        private ClipboardView? _clipboardView;
        private SettingsView? _settingsView;
        private LogsView? _logsView;

        private readonly UserControl?[] _tabs = new UserControl?[6];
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

            // 3. Sidebar Nav (matches KerkenezTicket sidebar)
            _sidebar = new SidebarNav();
            _sidebar.IsCollapsed = _daemon.ConfigService.Settings.CollapseSidebarByDefault;
            _sidebar.TabChanged += (s, index) => ShowTab(index);

            // Add controls
            this.Controls.Add(_contentPanel);
            this.Controls.Add(_sidebar);
            this.Controls.Add(_statusStrip);

            // Initial view (lazily instantiates only DevicesView)
            ShowTab(0);
        }

        private UserControl GetOrCreateTab(int index)
        {
            var existing = _tabs[index];
            if (existing != null) return existing;

            UserControl created = index switch
            {
                0 => _devicesView = new DevicesView(_daemon),
                1 => _smsView = new SmsView(_daemon),
                2 => _notificationsView = new NotificationsView(_daemon),
                3 => _clipboardView = new ClipboardView(_daemon),
                4 => _settingsView = new SettingsView(_daemon),
                5 => _logsView = new LogsView(_daemon),
                _ => _devicesView = new DevicesView(_daemon)
            };

            _tabs[index] = created;
            _contentPanel.Controls.Add(created);
            return created;
        }

        public void RefreshDevicesIfLoaded()
        {
            _devicesView?.RefreshDevicesList();
        }

        private void LoadAppIcon()
        {
            try
            {
                using var stream = typeof(MainForm).Assembly.GetManifestResourceStream("KerkenezConnect.KerkenezDev.ico");
                if (stream != null)
                {
                    this.Icon = new Icon(stream);
                    return;
                }
                if (File.Exists("KerkenezDev.ico"))
                {
                    this.Icon = new Icon("KerkenezDev.ico");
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
                _notificationsView?.ApplySavedRightPaneWidth();

                if (_daemon.ConfigService.IsFirstRun && !ShortcutService.ShortcutsExist)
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

        public void ShowTab(int index)
        {
            if (index < 0 || index >= _tabs.Length) return;

            var activeTab = GetOrCreateTab(index);
            _sidebar.SelectedIndex = index;

            for (int i = 0; i < _tabs.Length; i++)
            {
                var tab = _tabs[i];
                if (tab == null) continue;
                tab.Visible = (i == index);
            }

            activeTab.BringToFront();
            if (activeTab is SmsView smsView)
            {
                this.BeginInvoke(new Action(smsView.ApplySavedRightPaneWidth));
            }
            else if (activeTab is NotificationsView notifView)
            {
                this.BeginInvoke(new Action(notifView.ApplySavedRightPaneWidth));
            }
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
                    EventBus.Unsubscribe<DeviceConnectedEvent>(OnDeviceConnected);
                    EventBus.Unsubscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);
                    EventBus.Unsubscribe<BatteryStatusChangedEvent>(OnBatteryChanged);

                    for (int i = 0; i < _tabs.Length; i++)
                    {
                        _tabs[i]?.Dispose();
                        _tabs[i] = null;
                    }
                }
            }
            base.Dispose(disposing);
        }
    }
}
