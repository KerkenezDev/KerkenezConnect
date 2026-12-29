using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services;

namespace KerkenezConnect.UI.Tabs
{
    public class SettingsView : UserControl
    {
        private readonly ConnectDaemonService _daemon;

        private FlowLayoutPanel _mainFlow = null!;
        private TextBox _txtDeviceName = null!;
        private Button _btnTypeDesktop = null!;
        private Button _btnTypeLaptop = null!;
        private Button _btnTypeTablet = null!;
        private string _selectedDeviceType = "desktop";

        private Label _lblDeviceId = null!;
        private Label _lblFingerprint = null!;

        private NumericUpDown _numUdpPort = null!;
        private NumericUpDown _numTcpPort = null!;
        private NumericUpDown _numDiscoveryInterval = null!;

        // Custom IPs (KDE Connect customDevices)
        private ListBox _lstCustomDevices = null!;
        private TextBox _txtNewCustomIp = null!;
        private NumericUpDown _numNewCustomPort = null!;
        private Button _btnAddCustomIp = null!;
        private Button _btnRemoveCustomIp = null!;

        // Security & Pairing
        private CheckBox _chkRequirePairingConfirm = null!;
        private CheckBox _chkAutoAcceptTrusted = null!;

        // Core Features
        private CheckBox _chkClipboardSync = null!;
        private CheckBox _chkSharePasswords = null!;
        private NumericUpDown _numMaxClipboardSize = null!;
        private CheckBox _chkNotifications = null!;
        private CheckBox _chkSendDesktopNotifs = null!;
        private CheckBox _chkQuietNotifications = null!;
        private CheckBox _chkPauseMediaDuringCalls = null!;
        private CheckBox _chkBattery = null!;
        private CheckBox _chkBatteryAlert = null!;
        private NumericUpDown _numBatteryThreshold = null!;

        // File Transfer
        private TextBox _txtIncomingPath = null!;
        private Button _btnBrowseIncomingPath = null!;

        // Nearby Sharing (Quick Share & LocalSend v2)
        private ComboBox _cmbDefaultNearbyProtocol = null!;
        private CheckBox _chkQuickShareStart = null!;
        private ComboBox _cmbQuickShareVisibility = null!;
        private NumericUpDown _numQuickSharePort = null!;
        private CheckBox _chkLocalSendStart = null!;
        private NumericUpDown _numLocalSendPort = null!;
        private TextBox _txtLocalSendAlias = null!;
        private CheckBox _chkLocalSendRequirePin = null!;
        private TextBox _txtLocalSendPin = null!;
        private TextBox _txtNearbyIncomingPath = null!;
        private Button _btnBrowseNearbyIncomingPath = null!;

        // Second Display (Android)
        private CheckBox _chkDisplayWatchers = null!;
        private NumericUpDown _numDisplayControlPort = null!;
        private ComboBox _cmbDisplayCodec = null!;
        private ComboBox _cmbDisplayQuality = null!;
        private CheckBox _chkDisplayAutoLaunchUsb = null!;
        private Label _lblDisplayDriverInfo = null!;

        // UI & Layout
        private CheckBox _chkCollapseSidebar = null!;
        private NumericUpDown _numWidthScale = null!;
        private NumericUpDown _numHeightScale = null!;
        private Button _btnPresetDefault = null!;
        private Button _btnPresetCompact = null!;
        private Button _btnPresetLarge = null!;

        // Process & Tray
        private CheckBox _chkAlwaysKeepOn = null!;
        private CheckBox _chkStartWithWindows = null!;
        private CheckBox _chkTrayNotifs = null!;
        private ComboBox _cmbTrayFlyoutTheme = null!;
        private Button _btnCreateShortcuts = null!;

        private Button _btnSave = null!;
        private Button _btnReset = null!;
        private bool _isLoadingSettings;

        public SettingsView(ConnectDaemonService daemon)
        {
            _daemon = daemon;
            InitializeComponent();
            LoadSettings();
            _daemon.ConfigService.SettingsChanged += OnConfigSettingsChanged;
        }

        private void OnConfigSettingsChanged()
        {
            if (this.IsDisposed) return;
            if (this.InvokeRequired)
            {
                try { this.BeginInvoke(new Action(OnConfigSettingsChanged)); } catch { }
                return;
            }
            SyncCustomDevicesList();
            SyncNotificationCheckboxes();
        }

        private void SyncNotificationCheckboxes()
        {
            var s = _daemon.ConfigService.Settings;
            _isLoadingSettings = true;
            try
            {
                _chkNotifications.Checked = s.EnableNotificationMirroring;
                _chkSendDesktopNotifs.Checked = s.SendDesktopNotifications;
                _chkQuietNotifications.Checked = s.QuietNotifications;
                _chkTrayNotifs.Checked = s.EnableTrayNotifications;
            }
            finally
            {
                _isLoadingSettings = false;
            }
        }

        private void SyncCustomDevicesList()
        {
            var s = _daemon.ConfigService.Settings;
            _lstCustomDevices.BeginUpdate();
            _lstCustomDevices.Items.Clear();
            if (s.CustomDevices != null)
            {
                foreach (var ip in s.CustomDevices)
                {
                    _lstCustomDevices.Items.Add(ip);
                }
            }
            _lstCustomDevices.EndUpdate();
        }

        private void InitializeComponent()
        {
            this.Dock = DockStyle.Fill;
            this.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            this.BackColor = Color.FromArgb(248, 249, 250);

            var scrollPanel = new Panel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                Padding = new Padding(24, 18, 24, 24)
            };

            _mainFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0)
            };

            const int ContentW = 760;

            // ==================== 1. Device Identity Card ====================
            var pnlIdentityCard = CreateCardPanel(ContentW);
            pnlIdentityCard.Controls.Add(CreateSectionHeader("📱  Device Identity"));

            pnlIdentityCard.Controls.Add(new Label
            {
                Text = "Device Name:",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(40, 40, 40),
                Margin = new Padding(0, 0, 0, 4)
            });

            _txtDeviceName = new TextBox
            {
                Width = ContentW - 28,
                Font = new Font("Segoe UI", 9.5F),
                Margin = new Padding(0, 0, 0, 10)
            };
            pnlIdentityCard.Controls.Add(_txtDeviceName);

            pnlIdentityCard.Controls.Add(new Label
            {
                Text = "Device Type:",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(40, 40, 40),
                Margin = new Padding(0, 0, 0, 4)
            });

            var barDeviceType = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Padding = new Padding(0, 2, 0, 8),
                Margin = new Padding(0, 0, 0, 10)
            };

            _btnTypeDesktop = CreateOptionButton($"{DeviceIconHelper.GetDeviceIcon("desktop")}  Desktop", () => SetDeviceType("desktop"));
            _btnTypeLaptop = CreateOptionButton($"{DeviceIconHelper.GetDeviceIcon("laptop")}  Laptop", () => SetDeviceType("laptop"));
            _btnTypeTablet = CreateOptionButton($"{DeviceIconHelper.GetDeviceIcon("tablet")}  Tablet", () => SetDeviceType("tablet"));

            barDeviceType.Controls.Add(_btnTypeDesktop);
            barDeviceType.Controls.Add(_btnTypeLaptop);
            barDeviceType.Controls.Add(_btnTypeTablet);
            pnlIdentityCard.Controls.Add(barDeviceType);

            _lblDeviceId = new Label
            {
                Text = "Device ID: ...",
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = Color.FromArgb(110, 115, 125),
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 3)
            };
            pnlIdentityCard.Controls.Add(_lblDeviceId);

            _lblFingerprint = new Label
            {
                Text = "SHA-256 Fingerprint: ...",
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = Color.FromArgb(110, 115, 125),
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 4)
            };
            pnlIdentityCard.Controls.Add(_lblFingerprint);

            // ==================== 2. Networking Card ====================
            var pnlNetCard = CreateCardPanel(ContentW);
            pnlNetCard.Controls.Add(CreateSectionHeader("🌐  Networking & Discovery (Port 1716)"));

            var rowPorts = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0, 0, 0, 10)
            };

            var pnlUdp = new FlowLayoutPanel { Width = 230, AutoSize = true, FlowDirection = FlowDirection.TopDown, Margin = new Padding(0, 0, 15, 0) };
            pnlUdp.Controls.Add(new Label { Text = "UDP Discovery Port:", AutoSize = true, Font = new Font("Segoe UI", 8.75F), Margin = new Padding(0, 0, 0, 3) });
            _numUdpPort = new NumericUpDown { Width = 160, Minimum = 1024, Maximum = 65535, Value = 1716, Font = new Font("Segoe UI", 9.5F) };
            pnlUdp.Controls.Add(_numUdpPort);

            var pnlTcp = new FlowLayoutPanel { Width = 230, AutoSize = true, FlowDirection = FlowDirection.TopDown, Margin = new Padding(0, 0, 15, 0) };
            pnlTcp.Controls.Add(new Label { Text = "TCP Connection Port:", AutoSize = true, Font = new Font("Segoe UI", 8.75F), Margin = new Padding(0, 0, 0, 3) });
            _numTcpPort = new NumericUpDown { Width = 160, Minimum = 1024, Maximum = 65535, Value = 1716, Font = new Font("Segoe UI", 9.5F) };
            pnlTcp.Controls.Add(_numTcpPort);

            var pnlInt = new FlowLayoutPanel { Width = 230, AutoSize = true, FlowDirection = FlowDirection.TopDown, Margin = new Padding(0) };
            pnlInt.Controls.Add(new Label { Text = "Discovery Interval (Seconds):", AutoSize = true, Font = new Font("Segoe UI", 8.75F), Margin = new Padding(0, 0, 0, 3) });
            _numDiscoveryInterval = new NumericUpDown { Width = 160, Minimum = 5, Maximum = 300, Value = 20, Font = new Font("Segoe UI", 9.5F) };
            pnlInt.Controls.Add(_numDiscoveryInterval);

            rowPorts.Controls.Add(pnlUdp);
            rowPorts.Controls.Add(pnlTcp);
            rowPorts.Controls.Add(pnlInt);
            pnlNetCard.Controls.Add(rowPorts);

            // Custom Device IPs (KDE Connect customDevices)
            pnlNetCard.Controls.Add(new Label
            {
                Text = "Custom Device Static IPs (KDE Connect parity):",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(40, 40, 40),
                Margin = new Padding(0, 4, 0, 2)
            });

            pnlNetCard.Controls.Add(new Label
            {
                Text = "Probe static IP addresses directly via UDP packets (crucial if router Wi-Fi AP isolation blocks broadcasts).",
                AutoSize = true,
                Font = new Font("Segoe UI", 8.25F),
                ForeColor = Color.FromArgb(110, 115, 125),
                Margin = new Padding(0, 0, 0, 6)
            });

            _lstCustomDevices = new ListBox
            {
                Width = ContentW - 28,
                Height = 70,
                Font = new Font("Consolas", 9.5F),
                Margin = new Padding(0, 0, 0, 6)
            };
            _lstCustomDevices.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Delete)
                {
                    e.SuppressKeyPress = true;
                    OnRemoveCustomIpClick(s, e);
                }
            };
            pnlNetCard.Controls.Add(_lstCustomDevices);

            var rowCustomIpButtons = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0, 0, 0, 4)
            };

            _txtNewCustomIp = new TextBox
            {
                Width = 190,
                Font = new Font("Segoe UI", 9.5F),
                PlaceholderText = "e.g. 192.168.2.41",
                Margin = new Padding(0, 0, 8, 0)
            };
            _txtNewCustomIp.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    OnAddCustomIpClick(s, e);
                }
            };

            var lblCustomPort = new Label
            {
                Text = "Port:",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F),
                Margin = new Padding(0, 4, 4, 0)
            };

            _numNewCustomPort = new NumericUpDown
            {
                Width = 78,
                Minimum = 1,
                Maximum = 65535,
                Value = 1716,
                Font = new Font("Segoe UI", 9.5F),
                Margin = new Padding(0, 0, 8, 0)
            };

            _btnAddCustomIp = new Button
            {
                Text = "+ Add IP",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(0, 28),
                Padding = new Padding(10, 3, 10, 3),
                FlatStyle = FlatStyle.System,
                Font = new Font("Segoe UI", 9F),
                Margin = new Padding(0, 0, 8, 0),
                Cursor = Cursors.Hand
            };
            _btnAddCustomIp.Click += OnAddCustomIpClick;

            _btnRemoveCustomIp = new Button
            {
                Text = "- Remove Selected",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(0, 28),
                Padding = new Padding(10, 3, 10, 3),
                FlatStyle = FlatStyle.System,
                Font = new Font("Segoe UI", 9F),
                Cursor = Cursors.Hand
            };
            _btnRemoveCustomIp.Click += OnRemoveCustomIpClick;

            rowCustomIpButtons.Controls.Add(_txtNewCustomIp);
            rowCustomIpButtons.Controls.Add(lblCustomPort);
            rowCustomIpButtons.Controls.Add(_numNewCustomPort);
            rowCustomIpButtons.Controls.Add(_btnAddCustomIp);
            rowCustomIpButtons.Controls.Add(_btnRemoveCustomIp);
            pnlNetCard.Controls.Add(rowCustomIpButtons);

            // ==================== 3. Security & Pairing Card ====================
            var pnlSecurityCard = CreateCardPanel(ContentW);
            pnlSecurityCard.Controls.Add(CreateSectionHeader("🔒  Pairing & Device Security"));

            _chkRequirePairingConfirm = new CheckBox
            {
                Text = "Require interactive confirmation prompt for incoming pairing requests (Recommended for safety)",
                AutoSize = true,
                Checked = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                Margin = new Padding(0, 4, 0, 4)
            };

            _chkAutoAcceptTrusted = new CheckBox
            {
                Text = "Auto-accept reconnects from previously paired and remembered devices",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                Margin = new Padding(0, 4, 0, 4)
            };

            pnlSecurityCard.Controls.Add(_chkRequirePairingConfirm);
            pnlSecurityCard.Controls.Add(_chkAutoAcceptTrusted);

            // ==================== 4. Core Features Card ====================
            var pnlFeaturesCard = CreateCardPanel(ContentW);
            pnlFeaturesCard.Controls.Add(CreateSectionHeader("⚡  Core Feature Plugins (KDE Connect Parity)"));

            _chkClipboardSync = new CheckBox
            {
                Text = "Enable Bidirectional Clipboard Synchronization (with loop-suppression)",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                Margin = new Padding(0, 4, 0, 4)
            };

            _chkSharePasswords = new CheckBox
            {
                Text = "Share Passwords from Password Managers (KDE Connect sendPassword)",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                Margin = new Padding(24, 0, 0, 6)
            };

            var rowMaxClip = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(24, 0, 0, 8)
            };
            rowMaxClip.Controls.Add(new Label { Text = "Max Clipboard File Size (MB):", AutoSize = true, Margin = new Padding(0, 4, 8, 0) });
            _numMaxClipboardSize = new NumericUpDown { Width = 100, Minimum = 1, Maximum = 2048, Value = 50, Font = new Font("Segoe UI", 9F) };
            rowMaxClip.Controls.Add(_numMaxClipboardSize);

            _chkNotifications = new CheckBox
            {
                Text = "Enable Phone Notification Mirroring (Receive phone alerts on PC)",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                Margin = new Padding(0, 4, 0, 4)
            };

            _chkSendDesktopNotifs = new CheckBox
            {
                Text = "Show Windows Desktop Popups for Phone Notifications",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                Margin = new Padding(24, 0, 0, 4)
            };
            _chkSendDesktopNotifs.CheckedChanged += (s, e) =>
            {
                if (!_isLoadingSettings && _chkSendDesktopNotifs.Checked && !_chkTrayNotifs.Checked)
                {
                    _chkTrayNotifs.Checked = true;
                }
            };

            _chkQuietNotifications = new CheckBox
            {
                Text = "Global Quiet Mode (Silence all mirrored notification sounds on Windows)",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                Margin = new Padding(24, 0, 0, 4)
            };

            _chkPauseMediaDuringCalls = new CheckBox
            {
                Text = "Pause Media During Phone Calls (Auto-pause music/video on incoming/outgoing calls)",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                Margin = new Padding(24, 0, 0, 8)
            };

            _chkBattery = new CheckBox
            {
                Text = "Enable Battery Monitoring & Telemetry",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                Margin = new Padding(0, 4, 0, 4)
            };

            _chkBatteryAlert = new CheckBox
            {
                Text = "Show Low Battery Warning Alerts",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                Margin = new Padding(24, 0, 0, 4)
            };

            var rowThresh = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(24, 2, 0, 6)
            };
            rowThresh.Controls.Add(new Label { Text = "Low Battery Alert Threshold (%):", AutoSize = true, Margin = new Padding(0, 4, 10, 0) });
            _numBatteryThreshold = new NumericUpDown { Width = 100, Minimum = 5, Maximum = 50, Value = 15, Font = new Font("Segoe UI", 9F) };
            rowThresh.Controls.Add(_numBatteryThreshold);

            pnlFeaturesCard.Controls.Add(_chkClipboardSync);
            pnlFeaturesCard.Controls.Add(_chkSharePasswords);
            pnlFeaturesCard.Controls.Add(rowMaxClip);
            pnlFeaturesCard.Controls.Add(_chkNotifications);
            pnlFeaturesCard.Controls.Add(_chkSendDesktopNotifs);
            pnlFeaturesCard.Controls.Add(_chkQuietNotifications);
            pnlFeaturesCard.Controls.Add(_chkPauseMediaDuringCalls);
            pnlFeaturesCard.Controls.Add(_chkBattery);
            pnlFeaturesCard.Controls.Add(_chkBatteryAlert);
            pnlFeaturesCard.Controls.Add(rowThresh);

            // ==================== 5. File Sharing Card ====================
            var pnlFileCard = CreateCardPanel(ContentW);
            pnlFileCard.Controls.Add(CreateSectionHeader("📁  File Sharing & Downloads"));

            pnlFileCard.Controls.Add(new Label
            {
                Text = "Incoming Files Destination Folder:",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(40, 40, 40),
                Margin = new Padding(0, 0, 0, 4)
            });

            var rowPath = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0, 0, 0, 6)
            };

            _txtIncomingPath = new TextBox
            {
                Width = ContentW - 140,
                Font = new Font("Segoe UI", 9F),
                Margin = new Padding(0, 0, 8, 0)
            };

            _btnBrowseIncomingPath = new Button
            {
                Text = "Browse...",
                AutoSize = true,
                FlatStyle = FlatStyle.System,
                Font = new Font("Segoe UI", 9F),
                Cursor = Cursors.Hand
            };
            _btnBrowseIncomingPath.Click += (s, e) =>
            {
                using var fbd = new FolderBrowserDialog();
                if (Directory.Exists(_txtIncomingPath.Text)) fbd.SelectedPath = _txtIncomingPath.Text;
                if (fbd.ShowDialog() == DialogResult.OK)
                {
                    _txtIncomingPath.Text = fbd.SelectedPath;
                }
            };

            rowPath.Controls.Add(_txtIncomingPath);
            rowPath.Controls.Add(_btnBrowseIncomingPath);
            pnlFileCard.Controls.Add(rowPath);

            // ==================== 5b. Nearby Sharing Card (Quick Share & LocalSend v2) ====================
            var pnlNearbyCard = CreateCardPanel(ContentW);
            pnlNearbyCard.Controls.Add(CreateSectionHeader("📡  Nearby Sharing (Quick Share & LocalSend)"));

            var rowDefaultProto = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0, 0, 0, 8)
            };
            rowDefaultProto.Controls.Add(new Label { Text = "Default Protocol in Quick Share Tab:", AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold), Margin = new Padding(0, 5, 10, 0) });
            _cmbDefaultNearbyProtocol = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160, Font = new Font("Segoe UI", 9F) };
            _cmbDefaultNearbyProtocol.Items.AddRange(new object[] { "Quick Share", "LocalSend", "All" });
            rowDefaultProto.Controls.Add(_cmbDefaultNearbyProtocol);
            pnlNearbyCard.Controls.Add(rowDefaultProto);

            // Quick Share settings
            pnlNearbyCard.Controls.Add(new Label { Text = "Google Quick Share (LAN IPv4):", AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold), ForeColor = Color.FromArgb(40, 40, 40), Margin = new Padding(0, 4, 0, 3) });
            _chkQuickShareStart = new CheckBox { Text = "Start Quick Share automatically on daemon launch", AutoSize = true, Margin = new Padding(0, 0, 0, 4) };
            pnlNearbyCard.Controls.Add(_chkQuickShareStart);

            var rowQsOpts = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(24, 0, 0, 8)
            };
            rowQsOpts.Controls.Add(new Label { Text = "Default Visibility:", AutoSize = true, Margin = new Padding(0, 5, 8, 0) });
            _cmbQuickShareVisibility = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160, Margin = new Padding(0, 0, 18, 0) };
            _cmbQuickShareVisibility.Items.AddRange(new object[] { "Everyone (10 min)", "Always Everyone" });
            rowQsOpts.Controls.Add(_cmbQuickShareVisibility);
            rowQsOpts.Controls.Add(new Label { Text = "TCP Port:", AutoSize = true, Margin = new Padding(0, 5, 8, 0) });
            _numQuickSharePort = new NumericUpDown { Width = 100, Minimum = 1024, Maximum = 65535, Value = 53318 };
            rowQsOpts.Controls.Add(_numQuickSharePort);
            pnlNearbyCard.Controls.Add(rowQsOpts);

            // LocalSend v2 settings
            pnlNearbyCard.Controls.Add(new Label { Text = "LocalSend v2:", AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold), ForeColor = Color.FromArgb(40, 40, 40), Margin = new Padding(0, 4, 0, 3) });
            _chkLocalSendStart = new CheckBox { Text = "Start LocalSend v2 automatically on daemon launch", AutoSize = true, Margin = new Padding(0, 0, 0, 4) };
            pnlNearbyCard.Controls.Add(_chkLocalSendStart);

            var rowLsOpts = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(24, 0, 0, 6)
            };
            rowLsOpts.Controls.Add(new Label { Text = "Port (UDP/TCP):", AutoSize = true, Margin = new Padding(0, 5, 8, 0) });
            _numLocalSendPort = new NumericUpDown { Width = 100, Minimum = 1024, Maximum = 65535, Value = 53317, Margin = new Padding(0, 0, 18, 0) };
            rowLsOpts.Controls.Add(_numLocalSendPort);
            rowLsOpts.Controls.Add(new Label { Text = "Alias (optional):", AutoSize = true, Margin = new Padding(0, 5, 8, 0) });
            _txtLocalSendAlias = new TextBox { Width = 220, PlaceholderText = "Defaults to Device Name" };
            rowLsOpts.Controls.Add(_txtLocalSendAlias);
            pnlNearbyCard.Controls.Add(rowLsOpts);

            var rowLsPin = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(24, 0, 0, 8)
            };
            _chkLocalSendRequirePin = new CheckBox { Text = "Require PIN for incoming LocalSend transfers:", AutoSize = true, Margin = new Padding(0, 3, 8, 0) };
            _txtLocalSendPin = new TextBox { Width = 120, PlaceholderText = "e.g. 1234", Enabled = false };
            _chkLocalSendRequirePin.CheckedChanged += (s, e) => _txtLocalSendPin.Enabled = _chkLocalSendRequirePin.Checked;
            rowLsPin.Controls.Add(_chkLocalSendRequirePin);
            rowLsPin.Controls.Add(_txtLocalSendPin);
            pnlNearbyCard.Controls.Add(rowLsPin);

            pnlNearbyCard.Controls.Add(new Label
            {
                Text = "Nearby Save Folder (optional override):",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(40, 40, 40),
                Margin = new Padding(0, 4, 0, 4)
            });

            var rowNearbyPath = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0, 0, 0, 4)
            };
            _txtNearbyIncomingPath = new TextBox
            {
                Width = ContentW - 140,
                Font = new Font("Segoe UI", 9F),
                PlaceholderText = "Leave blank to use Incoming Files Destination Folder above",
                Margin = new Padding(0, 0, 8, 0)
            };
            _btnBrowseNearbyIncomingPath = new Button
            {
                Text = "Browse...",
                AutoSize = true,
                FlatStyle = FlatStyle.System,
                Font = new Font("Segoe UI", 9F),
                Cursor = Cursors.Hand
            };
            _btnBrowseNearbyIncomingPath.Click += (s, e) =>
            {
                using var fbd = new FolderBrowserDialog();
                if (Directory.Exists(_txtNearbyIncomingPath.Text)) fbd.SelectedPath = _txtNearbyIncomingPath.Text;
                else if (Directory.Exists(_txtIncomingPath.Text)) fbd.SelectedPath = _txtIncomingPath.Text;
                if (fbd.ShowDialog() == DialogResult.OK)
                {
                    _txtNearbyIncomingPath.Text = fbd.SelectedPath;
                }
            };
            rowNearbyPath.Controls.Add(_txtNearbyIncomingPath);
            rowNearbyPath.Controls.Add(_btnBrowseNearbyIncomingPath);
            pnlNearbyCard.Controls.Add(rowNearbyPath);

            // ==================== 6. UI & Layout Card ====================
            var pnlUiCard = CreateCardPanel(ContentW);
            pnlUiCard.Controls.Add(CreateSectionHeader("🎨  UI & Layout"));

            _chkCollapseSidebar = new CheckBox
            {
                Text = "Collapse Sidebar by Default (60px Mini Mode)",
                AutoSize = true,
                Margin = new Padding(0, 4, 0, 8)
            };
            pnlUiCard.Controls.Add(_chkCollapseSidebar);

            var rowScale = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0, 0, 0, 8)
            };

            var pnlW = new FlowLayoutPanel { Width = 230, AutoSize = true, FlowDirection = FlowDirection.TopDown, Margin = new Padding(0, 0, 15, 0) };
            pnlW.Controls.Add(new Label { Text = "Width Scale (% of screen):", AutoSize = true, Font = new Font("Segoe UI", 8.75F), Margin = new Padding(0, 0, 0, 3) });
            _numWidthScale = new NumericUpDown { Width = 150, Minimum = 30, Maximum = 100, Value = 60, Font = new Font("Segoe UI", 9F) };
            pnlW.Controls.Add(_numWidthScale);

            var pnlH = new FlowLayoutPanel { Width = 230, AutoSize = true, FlowDirection = FlowDirection.TopDown, Margin = new Padding(0, 0, 15, 0) };
            pnlH.Controls.Add(new Label { Text = "Height Scale (% of screen):", AutoSize = true, Font = new Font("Segoe UI", 8.75F), Margin = new Padding(0, 0, 0, 3) });
            _numHeightScale = new NumericUpDown { Width = 150, Minimum = 30, Maximum = 100, Value = 56, Font = new Font("Segoe UI", 9F) };
            pnlH.Controls.Add(_numHeightScale);

            rowScale.Controls.Add(pnlW);
            rowScale.Controls.Add(pnlH);
            pnlUiCard.Controls.Add(rowScale);

            var barPresets = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                Margin = new Padding(0, 2, 0, 4)
            };
            _btnPresetDefault = CreateOptionButton("Standard (60% × 56%)", () =>
            {
                _numWidthScale.Value = 60;
                _numHeightScale.Value = 56;
                var s = _daemon.ConfigService.Settings;
                s.WindowWidthScale = 0.60;
                s.WindowHeightScale = 0.56;
                s.WindowWidth = 0;
                s.WindowHeight = 0;
                _daemon.ConfigService.SaveConfig();
                (this.FindForm() as MainForm)?.ApplyWindowDimensions(true);
            });
            _btnPresetCompact = CreateOptionButton("Compact (50% × 45%)", () =>
            {
                _numWidthScale.Value = 50;
                _numHeightScale.Value = 45;
                var s = _daemon.ConfigService.Settings;
                s.WindowWidthScale = 0.50;
                s.WindowHeightScale = 0.45;
                s.WindowWidth = 0;
                s.WindowHeight = 0;
                _daemon.ConfigService.SaveConfig();
                (this.FindForm() as MainForm)?.ApplyWindowDimensions(true);
            });
            _btnPresetLarge = CreateOptionButton("Large (70% × 65%)", () =>
            {
                _numWidthScale.Value = 70;
                _numHeightScale.Value = 65;
                var s = _daemon.ConfigService.Settings;
                s.WindowWidthScale = 0.70;
                s.WindowHeightScale = 0.65;
                s.WindowWidth = 0;
                s.WindowHeight = 0;
                _daemon.ConfigService.SaveConfig();
                (this.FindForm() as MainForm)?.ApplyWindowDimensions(true);
            });
            barPresets.Controls.Add(_btnPresetDefault);
            barPresets.Controls.Add(_btnPresetCompact);
            barPresets.Controls.Add(_btnPresetLarge);
            pnlUiCard.Controls.Add(barPresets);

            var rowFlyoutTheme = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0, 8, 0, 2)
            };
            rowFlyoutTheme.Controls.Add(new Label
            {
                Text = "Tray Flyout Theme:",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(40, 40, 40),
                Margin = new Padding(0, 4, 10, 0)
            });
            _cmbTrayFlyoutTheme = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 180,
                Font = new Font("Segoe UI", 9F),
                Margin = new Padding(0)
            };
            _cmbTrayFlyoutTheme.Items.AddRange(new object[] { "System (Default)", "Frosted Dark", "Frosted Light" });
            rowFlyoutTheme.Controls.Add(_cmbTrayFlyoutTheme);
            pnlUiCard.Controls.Add(rowFlyoutTheme);

            // ==================== 6b. Second Display (Android) Card ====================
            var pnlDisplayCard = CreateCardPanel(ContentW);
            pnlDisplayCard.Controls.Add(CreateSectionHeader("🖥️  Second Display (Android)"));

            _chkDisplayWatchers = new CheckBox
            {
                Text = "Enable Second Display Watchers (USB ADB & Wi-Fi readiness listening)",
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 8)
            };
            pnlDisplayCard.Controls.Add(_chkDisplayWatchers);

            _chkDisplayAutoLaunchUsb = new CheckBox
            {
                Text = "Auto-launch companion app when a paired USB device connects",
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 8)
            };
            pnlDisplayCard.Controls.Add(_chkDisplayAutoLaunchUsb);

            var rowDispPorts = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Margin = new Padding(0, 0, 0, 8)
            };
            rowDispPorts.Controls.Add(new Label { Text = "Control Port:", AutoSize = true, Margin = new Padding(0, 4, 6, 0) });
            _numDisplayControlPort = new NumericUpDown { Minimum = 1024, Maximum = 65535, Width = 80, Margin = new Padding(0, 1, 16, 0) };
            rowDispPorts.Controls.Add(_numDisplayControlPort);

            rowDispPorts.Controls.Add(new Label { Text = "Codec:", AutoSize = true, Margin = new Padding(0, 4, 6, 0) });
            _cmbDisplayCodec = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140, Margin = new Padding(0, 1, 16, 0) };
            _cmbDisplayCodec.Items.AddRange(new object[] { "Auto (HEVC / H.264)", "H.264" });
            rowDispPorts.Controls.Add(_cmbDisplayCodec);

            rowDispPorts.Controls.Add(new Label { Text = "Quality:", AutoSize = true, Margin = new Padding(0, 4, 6, 0) });
            _cmbDisplayQuality = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 155, Margin = new Padding(0, 1, 0, 0) };
            _cmbDisplayQuality.Items.AddRange(new object[] { "Sharp Text & Drawing", "Balanced", "Low Latency" });
            rowDispPorts.Controls.Add(_cmbDisplayQuality);
            pnlDisplayCard.Controls.Add(rowDispPorts);

            _lblDisplayDriverInfo = new Label
            {
                Text = "",
                AutoSize = true,
                MaximumSize = new Size(ContentW - 28, 0),
                ForeColor = Color.FromArgb(85, 92, 102),
                Margin = new Padding(0, 2, 0, 8)
            };
            pnlDisplayCard.Controls.Add(_lblDisplayDriverInfo);

            var rowDispMaint = new FlowLayoutPanel
            {
                Width = ContentW - 28,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                Margin = new Padding(0)
            };
            var btnReinstallVdd = CreateOptionButton("Reinstall / Update Driver", () => LaunchElevatedDisplayTool("--display-install"));
            var btnUninstallVdd = CreateOptionButton("Uninstall Display Driver", () =>
            {
                if (MessageBox.Show(this.FindForm(),
                    "Uninstall the Virtual Display Driver (MttVDD) and Display Broker service?",
                    "Second Display", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    LaunchElevatedDisplayTool("--display-uninstall");
                }
            });
            rowDispMaint.Controls.Add(btnReinstallVdd);
            rowDispMaint.Controls.Add(btnUninstallVdd);
            pnlDisplayCard.Controls.Add(rowDispMaint);

            // ==================== 7. Process & System Tray Card ====================
            var pnlTrayCard = CreateCardPanel(ContentW);
            pnlTrayCard.Controls.Add(CreateSectionHeader("🛡️  Process & Background Daemon"));

            _chkAlwaysKeepOn = new CheckBox
            {
                Text = "Keep daemon running in background tray on window close (Flushes memory to ~5 MB)",
                AutoSize = true,
                Checked = true,
                Margin = new Padding(0, 4, 0, 4)
            };
            _chkStartWithWindows = new CheckBox
            {
                Text = "Start Kerkenez Connect with Windows (Runs minimized in system tray with --daemon)",
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                Margin = new Padding(0, 4, 0, 4)
            };
            _chkTrayNotifs = new CheckBox
            {
                Text = "Enable System Tray Balloon Alerts",
                AutoSize = true,
                Checked = true,
                Margin = new Padding(0, 4, 0, 4)
            };
            _chkTrayNotifs.CheckedChanged += (s, e) =>
            {
                if (!_isLoadingSettings && _chkTrayNotifs.Checked && _chkNotifications.Checked && !_chkSendDesktopNotifs.Checked)
                {
                    _chkSendDesktopNotifs.Checked = true;
                }
            };

            pnlTrayCard.Controls.Add(_chkAlwaysKeepOn);
            pnlTrayCard.Controls.Add(_chkStartWithWindows);
            pnlTrayCard.Controls.Add(_chkTrayNotifs);

            _btnCreateShortcuts = new Button
            {
                Text = "📌  Add Desktop & Start Menu Shortcuts",
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlatStyle = FlatStyle.System,
                Font = new Font("Segoe UI", 9F),
                Padding = new Padding(12, 6, 12, 6),
                Margin = new Padding(0, 8, 0, 4),
                Cursor = Cursors.Hand
            };
            _btnCreateShortcuts.Click += (s, e) =>
            {
                bool ok = ShortcutService.CreateShortcuts(createDesktop: true, createStartMenu: true);
                if (ok)
                {
                    MessageBox.Show(
                        "Desktop and Start Menu shortcuts have been created successfully.",
                        "Kerkenez Connect",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                else
                {
                    MessageBox.Show(
                        "Failed to create shortcuts.",
                        "Kerkenez Connect",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            };
            pnlTrayCard.Controls.Add(_btnCreateShortcuts);

            // ==================== 8. Bottom Action Bar ====================
            var pnlButtons = new FlowLayoutPanel
            {
                Width = ContentW,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0, 4, 0, 20)
            };

            _btnSave = new Button
            {
                Text = "💾  Save Settings",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(16, 8, 16, 8),
                Margin = new Padding(0, 0, 10, 0),
                FlatStyle = FlatStyle.System,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            _btnSave.Click += OnSaveSettingsClick;

            _btnReset = new Button
            {
                Text = "↺  Reset Defaults",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(16, 8, 16, 8),
                Margin = new Padding(0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnReset.Click += OnResetDefaultsClick;

            var lblVersionInfo = new Label
            {
                Text = $"v{WindowsIntegrationService.CurrentVersion} (Kerkenez Suite)",
                Font = new Font("Segoe UI", 8.5F, FontStyle.Regular),
                ForeColor = Color.FromArgb(128, 128, 128),
                AutoSize = true,
                Margin = new Padding(12, 10, 0, 0)
            };

            pnlButtons.Controls.Add(_btnSave);
            pnlButtons.Controls.Add(_btnReset);
            pnlButtons.Controls.Add(lblVersionInfo);

            _mainFlow.Controls.Add(pnlIdentityCard);
            _mainFlow.Controls.Add(pnlNetCard);
            _mainFlow.Controls.Add(pnlSecurityCard);
            _mainFlow.Controls.Add(pnlFeaturesCard);
            _mainFlow.Controls.Add(pnlFileCard);
            _mainFlow.Controls.Add(pnlNearbyCard);
            _mainFlow.Controls.Add(pnlDisplayCard);
            _mainFlow.Controls.Add(pnlUiCard);
            _mainFlow.Controls.Add(pnlTrayCard);
            _mainFlow.Controls.Add(pnlButtons);

            scrollPanel.Controls.Add(_mainFlow);
            this.Controls.Add(scrollPanel);
        }

        private static FlowLayoutPanel CreateCardPanel(int width)
        {
            var pnl = new FlowLayoutPanel
            {
                Width = width,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = Color.White,
                Padding = new Padding(16, 14, 16, 14),
                Margin = new Padding(0, 0, 0, 14)
            };

            pnl.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(222, 226, 230), 1);
                e.Graphics.DrawRectangle(p, 0, 0, pnl.Width - 1, pnl.Height - 1);
            };

            return pnl;
        }

        private static Label CreateSectionHeader(string text)
        {
            return new Label
            {
                Text = text,
                AutoSize = true,
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = Color.FromArgb(20, 20, 20),
                Margin = new Padding(0, 0, 0, 10)
            };
        }

        private static Button CreateOptionButton(string title, Action onClick)
        {
            var btn = new Button
            {
                Text = title,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(0, 34),
                Padding = new Padding(14, 6, 14, 6),
                Margin = new Padding(0, 0, 8, 4),
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 1;
            btn.Click += (s, e) => onClick();
            UpdateButtonState(btn, false);
            return btn;
        }

        private static void UpdateButtonState(Button? btn, bool isSelected)
        {
            if (btn == null) return;
            if (isSelected)
            {
                btn.BackColor = Color.FromArgb(0, 102, 204);
                btn.ForeColor = Color.White;
                btn.FlatAppearance.BorderColor = Color.FromArgb(0, 90, 180);
                btn.FlatAppearance.MouseOverBackColor = Color.FromArgb(0, 115, 230);
            }
            else
            {
                btn.BackColor = Color.FromArgb(245, 247, 250);
                btn.ForeColor = Color.FromArgb(45, 55, 72);
                btn.FlatAppearance.BorderColor = Color.FromArgb(215, 225, 235);
                btn.FlatAppearance.MouseOverBackColor = Color.FromArgb(235, 242, 250);
            }
        }

        private void SetDeviceType(string type)
        {
            _selectedDeviceType = type;
            UpdateButtonState(_btnTypeDesktop, type == "desktop");
            UpdateButtonState(_btnTypeLaptop, type == "laptop");
            UpdateButtonState(_btnTypeTablet, type == "tablet");
        }

        private void OnAddCustomIpClick(object? sender, EventArgs e)
        {
            string rawIp = _txtNewCustomIp.Text.Trim();
            string raw = rawIp.Contains(':') ? rawIp : $"{rawIp}:{(int)_numNewCustomPort.Value}";
            if (_daemon.ConfigService.AddCustomDeviceIp(raw, out var targetIp, out int targetPort, out string normalized))
            {
                SyncCustomDevicesList();
                _txtNewCustomIp.Clear();
                _daemon.ProbeCustomDeviceEndpoint(targetIp, targetPort);
            }
            else
            {
                MessageBox.Show("Please enter a valid IPv4 address and port (e.g. 192.168.1.50 and port 1716).", "Invalid IP", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OnRemoveCustomIpClick(object? sender, EventArgs e)
        {
            if (_lstCustomDevices.SelectedIndex >= 0 && _lstCustomDevices.SelectedItem != null)
            {
                string selected = _lstCustomDevices.SelectedItem.ToString() ?? "";
                _daemon.ConfigService.RemoveCustomDeviceIp(selected);
                SyncCustomDevicesList();
            }
        }

        private void LoadSettings()
        {
            _isLoadingSettings = true;
            try
            {
                var s = _daemon.ConfigService.Settings;

                _txtDeviceName.Text = s.DeviceName;
                SetDeviceType(s.DeviceType);

                _lblDeviceId.Text = $"Device ID: {s.DeviceId}";
                _lblFingerprint.Text = $"Local SHA-256 Fingerprint: {_daemon.CertificateService.CertificateSha256Fingerprint}";

                _numUdpPort.Value = Math.Clamp(s.UdpPort, 1024, 65535);
                _numTcpPort.Value = Math.Clamp(s.TcpPort, 1024, 65535);
                _numDiscoveryInterval.Value = Math.Clamp(s.DiscoveryIntervalSeconds, 5, 300);

                _lstCustomDevices.Items.Clear();
                if (s.CustomDevices != null)
                {
                    foreach (var ip in s.CustomDevices)
                    {
                        _lstCustomDevices.Items.Add(ip);
                    }
                }

                _chkRequirePairingConfirm.Checked = s.RequirePairingConfirmation;
                _chkAutoAcceptTrusted.Checked = s.AutoAcceptTrustedDevices;

                _chkClipboardSync.Checked = s.EnableClipboardSync;
                _chkSharePasswords.Checked = s.SharePasswords;
                _numMaxClipboardSize.Value = Math.Clamp(s.MaxClipboardFileSizeMB, 1, 2048);

                _chkNotifications.Checked = s.EnableNotificationMirroring;
                _chkSendDesktopNotifs.Checked = s.SendDesktopNotifications;
                _chkQuietNotifications.Checked = s.QuietNotifications;
                _chkPauseMediaDuringCalls.Checked = s.PauseMediaDuringCalls;

                _chkBattery.Checked = s.EnableBatteryMonitoring;
                _chkBatteryAlert.Checked = s.EnableBatteryAlert;
                _numBatteryThreshold.Value = Math.Clamp(s.LowBatteryAlertThreshold, 5, 50);

                _txtIncomingPath.Text = s.IncomingFilesPath;

                _cmbDefaultNearbyProtocol.SelectedIndex = (s.DefaultNearbyProtocol ?? "quickshare").ToLowerInvariant() switch
                {
                    "localsend" => 1,
                    "all" => 2,
                    _ => 0
                };
                _chkQuickShareStart.Checked = s.QuickShareStartEnabled;
                _cmbQuickShareVisibility.SelectedIndex = string.Equals(s.QuickShareDefaultVisibility, "AlwaysEveryone", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                _numQuickSharePort.Value = Math.Clamp(s.QuickSharePort, 1024, 65535);
                _chkLocalSendStart.Checked = s.LocalSendStartEnabled;
                _numLocalSendPort.Value = Math.Clamp(s.LocalSendPort, 1024, 65535);
                _txtLocalSendAlias.Text = s.LocalSendAlias ?? string.Empty;
                _chkLocalSendRequirePin.Checked = s.LocalSendRequirePin;
                _txtLocalSendPin.Text = s.LocalSendPin ?? string.Empty;
                _txtLocalSendPin.Enabled = _chkLocalSendRequirePin.Checked;
                _txtNearbyIncomingPath.Text = s.NearbyIncomingFilesPath ?? string.Empty;

                _chkDisplayWatchers.Checked = s.EnableSecondDisplayWatchers;
                _chkDisplayAutoLaunchUsb.Checked = s.DisplayAutoLaunchUsb;
                _numDisplayControlPort.Value = Math.Clamp(s.DisplayControlPort, 1024, 65535);
                _cmbDisplayCodec.SelectedIndex = string.Equals(s.DisplayPreferredCodec, "h264", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                _cmbDisplayQuality.SelectedIndex = (s.DisplayQualityPreset ?? "balanced").ToLowerInvariant() switch
                {
                    "sharp" => 0,
                    "low_latency" => 2,
                    _ => 1
                };
                var drv = _daemon.DisplayDaemonManager.GetDriverStatus();
                _lblDisplayDriverInfo.Text = drv.IsInstalled
                    ? $"Installed: MttVDD {drv.DriverVersion} ({drv.Architecture}) at {drv.InstallPath}{(drv.IsBrokerOutdated ? " (Display Broker update needed)" : "")}"
                    : $"Not installed (installs to {Services.Display.DisplayDaemonManager.GetDefaultVddInstallPath()})";

                _chkCollapseSidebar.Checked = s.CollapseSidebarByDefault;
                _numWidthScale.Value = (decimal)Math.Clamp(s.WindowWidthScale * 100, 30, 100);
                _numHeightScale.Value = (decimal)Math.Clamp(s.WindowHeightScale * 100, 30, 100);

                _chkAlwaysKeepOn.Checked = s.AlwaysKeepOn;
                _chkStartWithWindows.Checked = s.StartWithWindows || WindowsIntegrationService.IsStartWithWindowsEnabled();
                _chkTrayNotifs.Checked = s.EnableTrayNotifications;
                _cmbTrayFlyoutTheme.SelectedIndex = (s.TrayFlyoutTheme ?? "System").ToLowerInvariant() switch
                {
                    "dark" => 1,
                    "light" => 2,
                    _ => 0
                };
            }
            finally
            {
                _isLoadingSettings = false;
            }
        }

        private void OnSaveSettingsClick(object? sender, EventArgs e)
        {
            var s = _daemon.ConfigService.Settings;

            s.DeviceName = string.IsNullOrWhiteSpace(_txtDeviceName.Text) ? Environment.MachineName : _txtDeviceName.Text.Trim();
            s.DeviceType = _selectedDeviceType;

            s.UdpPort = (int)_numUdpPort.Value;
            s.TcpPort = (int)_numTcpPort.Value;
            s.DiscoveryIntervalSeconds = (int)_numDiscoveryInterval.Value;

            // If user typed a valid IP in the textbox without clicking '+ Add IP', include it automatically
            string pendingRaw = _txtNewCustomIp.Text.Trim();
            string pendingCustomIp = string.IsNullOrEmpty(pendingRaw)
                ? string.Empty
                : (pendingRaw.Contains(':') ? pendingRaw : $"{pendingRaw}:{(int)_numNewCustomPort.Value}");
            IPAddress? newlyAddedIp = null;
            int newlyAddedPort = 1716;
            if (!string.IsNullOrEmpty(pendingCustomIp) &&
                ConfigService.TryParseCustomEndpoint(pendingCustomIp, s.TcpPort, out var parsedPendingIp, out int parsedPendingPort) &&
                ConfigService.TryNormalizeCustomEndpoint(pendingCustomIp, s.TcpPort, out string normalizedPending))
            {
                if (!_lstCustomDevices.Items.Contains(normalizedPending))
                {
                    _lstCustomDevices.Items.Add(normalizedPending);
                    newlyAddedIp = parsedPendingIp;
                    newlyAddedPort = parsedPendingPort;
                }
                _txtNewCustomIp.Clear();
            }

            var customIps = new List<string>();
            foreach (var item in _lstCustomDevices.Items)
            {
                if (item != null && ConfigService.TryNormalizeCustomEndpoint(item.ToString(), s.TcpPort, out string norm))
                {
                    if (!customIps.Contains(norm, StringComparer.OrdinalIgnoreCase))
                    {
                        customIps.Add(norm);
                    }
                }
            }
            s.CustomDevices = customIps;

            s.RequirePairingConfirmation = _chkRequirePairingConfirm.Checked;
            s.AutoAcceptTrustedDevices = _chkAutoAcceptTrusted.Checked;

            s.EnableClipboardSync = _chkClipboardSync.Checked;
            s.SharePasswords = _chkSharePasswords.Checked;
            s.MaxClipboardFileSizeMB = (int)_numMaxClipboardSize.Value;

            s.EnableNotificationMirroring = _chkNotifications.Checked;
            s.SendDesktopNotifications = _chkSendDesktopNotifs.Checked;
            s.QuietNotifications = _chkQuietNotifications.Checked;
            s.PauseMediaDuringCalls = _chkPauseMediaDuringCalls.Checked;

            s.EnableBatteryMonitoring = _chkBattery.Checked;
            s.EnableBatteryAlert = _chkBatteryAlert.Checked;
            s.LowBatteryAlertThreshold = (int)_numBatteryThreshold.Value;

            s.IncomingFilesPath = string.IsNullOrWhiteSpace(_txtIncomingPath.Text) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") : _txtIncomingPath.Text.Trim();

            s.DefaultNearbyProtocol = _cmbDefaultNearbyProtocol.SelectedIndex switch
            {
                1 => "localsend",
                2 => "all",
                _ => "quickshare"
            };
            s.QuickShareStartEnabled = _chkQuickShareStart.Checked;
            s.QuickShareDefaultVisibility = _cmbQuickShareVisibility.SelectedIndex == 1 ? "AlwaysEveryone" : "Everyone10Min";
            s.QuickSharePort = (int)_numQuickSharePort.Value;
            s.LocalSendStartEnabled = _chkLocalSendStart.Checked;
            s.LocalSendPort = (int)_numLocalSendPort.Value;
            s.LocalSendAlias = _txtLocalSendAlias.Text.Trim();
            s.LocalSendRequirePin = _chkLocalSendRequirePin.Checked;
            s.LocalSendPin = _txtLocalSendPin.Text.Trim();
            s.NearbyIncomingFilesPath = _txtNearbyIncomingPath.Text.Trim();

            s.EnableSecondDisplayWatchers = _chkDisplayWatchers.Checked;
            s.DisplayAutoLaunchUsb = _chkDisplayAutoLaunchUsb.Checked;
            s.DisplayControlPort = (int)_numDisplayControlPort.Value;
            s.DisplayPreferredCodec = _cmbDisplayCodec.SelectedIndex == 1 ? "h264" : "auto";
            s.DisplayQualityPreset = _cmbDisplayQuality.SelectedIndex switch
            {
                0 => "sharp",
                2 => "low_latency",
                _ => "balanced"
            };

            s.CollapseSidebarByDefault = _chkCollapseSidebar.Checked;
            s.WindowWidthScale = (double)_numWidthScale.Value / 100.0;
            s.WindowHeightScale = (double)_numHeightScale.Value / 100.0;
            s.WindowWidth = 0;
            s.WindowHeight = 0;

            s.AlwaysKeepOn = _chkAlwaysKeepOn.Checked;
            s.StartWithWindows = _chkStartWithWindows.Checked;
            s.EnableTrayNotifications = _chkTrayNotifs.Checked;
            s.TrayFlyoutTheme = _cmbTrayFlyoutTheme.SelectedIndex switch
            {
                1 => "Dark",
                2 => "Light",
                _ => "System"
            };

            WindowsIntegrationService.SetStartWithWindows(_chkStartWithWindows.Checked);

            _daemon.ConfigService.SaveConfig();

            if (newlyAddedIp != null)
            {
                _daemon.ProbeCustomDeviceEndpoint(newlyAddedIp, newlyAddedPort);
            }

            (this.FindForm() as MainForm)?.ApplyWindowDimensions(true);

            MessageBox.Show("Configuration saved successfully!", "Kerkenez Connect", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _daemon.ConfigService.SettingsChanged -= OnConfigSettingsChanged;
            }
            base.Dispose(disposing);
        }

        private void LaunchElevatedDisplayTool(string modeFlag)
        {
            try
            {
                string installDir = Services.Display.DisplayDaemonManager.GetDefaultVddInstallPath();
                string userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
                string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "KerkenezConnect.exe");
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"{modeFlag} --install-dir \"{installDir}\" --user-sid \"{userSid}\"",
                    Verb = "runas",
                    UseShellExecute = true
                };
                System.Diagnostics.Process.Start(psi);
            }
            catch { }
        }

        private void OnResetDefaultsClick(object? sender, EventArgs e)
        {
            if (MessageBox.Show("Reset all settings to default values?", "Kerkenez Connect", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                var defaults = AppSettings.CreateDefault();
                _daemon.ConfigService.SaveConfig(defaults);
                WindowsIntegrationService.SetStartWithWindows(false);
                LoadSettings();
                (this.FindForm() as MainForm)?.ApplyWindowDimensions(true);
            }
        }
    }
}
