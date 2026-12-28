using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Network;
using KerkenezConnect.Services;

namespace KerkenezConnect.UI.Tabs
{
    public class DevicesView : UserControl
    {
        private sealed class BufferedPanel : Panel
        {
            public BufferedPanel(bool resizeRedraw = false)
            {
                DoubleBuffered = true;
                ResizeRedraw = resizeRedraw;
            }
        }

        private sealed class BufferedFlowLayoutPanel : FlowLayoutPanel
        {
            public BufferedFlowLayoutPanel()
            {
                DoubleBuffered = true;
            }
        }

        private readonly ConnectDaemonService _daemon;
        private readonly ToolTip _toolTip = new() { InitialDelay = 250, AutoPopDelay = 8000, ReshowDelay = 100, ShowAlways = true };
        private FlowLayoutPanel _devicesPanel = null!;
        private Button _btnDiscoverNow = null!;
        private Button _btnAddByIp = null!;
        private Label _lblHeader = null!;
        private Label _lblIpInfo = null!;
        private string? _lastRenderSignature;

        internal int RebuildCount { get; private set; }

        public DevicesView(ConnectDaemonService daemon)
        {
            _daemon = daemon;
            InitializeComponent();

            EventBus.Subscribe<DeviceDiscoveredEvent>(OnDeviceDiscovered);
            EventBus.Subscribe<DeviceConnectedEvent>(OnDeviceConnected);
            EventBus.Subscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);
            EventBus.Subscribe<DevicePairingChangedEvent>(OnPairingChanged);
            EventBus.Subscribe<DevicePairingRequestedEvent>(OnPairingRequested);
            EventBus.Subscribe<BatteryStatusChangedEvent>(OnBatteryChanged);
            _daemon.PairingManager.DeviceUpdated += OnDeviceUpdated;

            RefreshDevicesList();
        }

        private void InitializeComponent()
        {
            this.Dock = DockStyle.Fill;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F);
            this.AutoScroll = true;
            this.DoubleBuffered = true;

            float scale = (this.DeviceDpi > 0 ? this.DeviceDpi : 96f) / 96f;

            var topBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = (int)(68 * scale),
                Padding = new Padding((int)(16 * scale), (int)(10 * scale), (int)(16 * scale), (int)(10 * scale)),
                BackColor = Color.White
            };

            topBar.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(222, 226, 230), 1);
                e.Graphics.DrawLine(p, 0, topBar.Height - 1, topBar.Width, topBar.Height - 1);
            };

            _lblHeader = new Label
            {
                Text = "Devices & Pairing",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 11.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 30, 30),
                AutoSize = true,
                Location = new Point((int)(16 * scale), (int)(10 * scale))
            };

            string localIps = string.Join(", ", UdpDiscoveryService.GetActiveLocalIPv4Addresses().Select(a => a.LocalIp.ToString()));
            _lblIpInfo = new Label
            {
                Text = $"📡 Local PC IP: {localIps}  |  Port: {_daemon.ConfigService.Settings.TcpPort}",
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = Color.FromArgb(100, 105, 115),
                AutoSize = true,
                Location = new Point((int)(16 * scale), (int)(38 * scale))
            };

            var rightActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0)
            };

            _btnAddByIp = new Button
            {
                Text = "➕  Add by IP",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(12 * scale), (int)(5 * scale), (int)(12 * scale), (int)(5 * scale)),
                Margin = new Padding(0, (int)(14 * scale), (int)(8 * scale), 0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnAddByIp.Click += OnAddByIpClicked;
            _toolTip.SetToolTip(_btnAddByIp, "Connect to an Android device directly using its local Wi-Fi IP address");

            _btnDiscoverNow = new Button
            {
                Text = "🔄  Broadcast Now",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(12 * scale), (int)(5 * scale), (int)(12 * scale), (int)(5 * scale)),
                Margin = new Padding(0, (int)(14 * scale), 0, 0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnDiscoverNow.Click += (s, e) =>
            {
                _daemon.DiscoveryService.BroadcastIdentity();
                RefreshDevicesList();
            };
            _toolTip.SetToolTip(_btnDiscoverNow, "Broadcast UDP beacon to discover active KDE Connect devices on the local network");

            rightActions.Controls.Add(_btnAddByIp);
            rightActions.Controls.Add(_btnDiscoverNow);

            topBar.Controls.Add(_lblHeader);
            topBar.Controls.Add(_lblIpInfo);
            topBar.Controls.Add(rightActions);

            _devicesPanel = new BufferedFlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true,
                Padding = new Padding((int)(20 * scale), (int)(15 * scale), (int)(20 * scale), (int)(20 * scale))
            };

            this.Controls.Add(_devicesPanel);
            this.Controls.Add(topBar);

            this.Resize += (s, e) => UpdateCardsWidth();
            _devicesPanel.ClientSizeChanged += (s, e) => UpdateCardsWidth();
        }

        private void UpdateCardsWidth()
        {
            float scale = (this.DeviceDpi > 0 ? this.DeviceDpi : 96f) / 96f;
            int targetWidth = Math.Max((int)(340 * scale), _devicesPanel.ClientSize.Width - (int)(44 * scale));
            bool isCompact = targetWidth < (int)(840 * scale);
            foreach (Control c in _devicesPanel.Controls)
            {
                if (c is Panel card)
                {
                    card.Width = targetWidth;
                    if (card.Tag is Action<bool> updateCardButtons)
                    {
                        updateCardButtons(isCompact);
                    }
                }
            }
        }

        private void OnAddByIpClicked(object? sender, EventArgs e)
        {
            using var dlg = new Dialogs.AddByIpDialog(_daemon);
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                string ipStr = dlg.SelectedEndpoint;
                if (_daemon.ConfigService.AddCustomDeviceIp(ipStr, out var targetIp, out int targetPort, out string normalized))
                {
                    _daemon.ProbeCustomDeviceEndpoint(targetIp, targetPort);
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(350);
                        RefreshDevicesList();
                    });
                    MessageBox.Show(
                        $"Saved '{normalized}' to remembered Custom IPs and sent connection request to {targetIp}:{targetPort}.\r\nCheck the KDE Connect app on your phone!",
                        "Kerkenez Connect",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                else
                {
                    MessageBox.Show("Invalid IPv4 address entered.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private static void DisposePanelChildren(Control parent)
        {
            while (parent.Controls.Count > 0)
            {
                var child = parent.Controls[0];
                parent.Controls.RemoveAt(0);
                child.Dispose();
            }
        }

        public void RefreshDevicesList()
        {
            if (this.IsDisposed) return;
            if (this.InvokeRequired)
            {
                try { this.BeginInvoke(new Action(RefreshDevicesList)); } catch { }
                return;
            }

            var deviceMap = new Dictionary<string, TrustedDevice>(StringComparer.OrdinalIgnoreCase);
            foreach (var dev in _daemon.PairingManager.GetAllDevices())
            {
                if (_daemon.PairingManager.IsSelf(dev.DeviceId, dev.DeviceName, dev.CertificateSha256))
                    continue;
                deviceMap[dev.DeviceId] = dev;
            }

            var activeSessions = _daemon.ConnectionManager.ActiveSessions.ToDictionary(s => s.DeviceId, StringComparer.OrdinalIgnoreCase);
            foreach (var session in _daemon.ConnectionManager.ActiveSessions)
            {
                if (_daemon.PairingManager.IsSelf(session.DeviceId, session.DeviceName, session.CertificateFingerprint))
                    continue;

                if (!deviceMap.TryGetValue(session.DeviceId, out var dev))
                {
                    dev = new TrustedDevice
                    {
                        DeviceId = session.DeviceId,
                        DeviceName = session.DeviceName,
                        DeviceType = session.DeviceType,
                        CertificateSha256 = session.CertificateFingerprint,
                        IsPaired = session.IsPaired,
                        LastSeen = DateTimeOffset.UtcNow
                    };
                    deviceMap[session.DeviceId] = dev;
                }
            }

            var orderedDevices = deviceMap.Values
                .OrderByDescending(d => d.IsPaired)
                .ThenByDescending(d => activeSessions.ContainsKey(d.DeviceId))
                .ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(d => d.DeviceId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            string renderSignature = BuildRenderSignature(orderedDevices, activeSessions);
            if (string.Equals(renderSignature, _lastRenderSignature, StringComparison.Ordinal))
            {
                return;
            }

            _lastRenderSignature = renderSignature;
            RebuildCount++;

            int scrollY = Math.Abs(_devicesPanel.AutoScrollPosition.Y);
            bool suppressRedraw = _devicesPanel.IsHandleCreated;
            if (suppressRedraw)
            {
                NativeMethods.SendMessage(_devicesPanel.Handle, NativeMethods.WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
            }

            _devicesPanel.SuspendLayout();
            try
            {
                DisposePanelChildren(_devicesPanel);

                if (orderedDevices.Count == 0)
                {
                    var lblEmpty = new Label
                    {
                        Text = "No Android devices discovered yet.\r\n\r\n" +
                               "• Ensure both phone and PC are connected to the same local Wi-Fi or Ethernet network.\r\n" +
                               "• Pull down to refresh inside the Android KDE Connect app.\r\n" +
                               "• If your router isolates Wi-Fi from LAN, click '➕ Add by IP' above to connect directly.",
                        ForeColor = Color.FromArgb(110, 115, 125),
                        Font = new Font("Segoe UI", 9.5F, FontStyle.Regular),
                        AutoSize = true,
                        Padding = new Padding(10, 20, 10, 10)
                    };
                    _devicesPanel.Controls.Add(lblEmpty);
                    return;
                }

                foreach (var dev in orderedDevices)
                {
                    bool isConnected = activeSessions.TryGetValue(dev.DeviceId, out var session);
                    var card = CreateDeviceCard(dev, isConnected, session);
                    _devicesPanel.Controls.Add(card);
                }
            }
            finally
            {
                _devicesPanel.ResumeLayout();
                if (scrollY > 0)
                {
                    _devicesPanel.AutoScrollPosition = new Point(0, scrollY);
                }
                if (suppressRedraw)
                {
                    NativeMethods.SendMessage(_devicesPanel.Handle, NativeMethods.WM_SETREDRAW, new IntPtr(1), IntPtr.Zero);
                    _devicesPanel.Invalidate(true);
                    _devicesPanel.Update();
                }
            }
        }

        private static string BuildRenderSignature(
            List<TrustedDevice> devices,
            Dictionary<string, DeviceSession> activeSessions)
        {
            if (devices.Count == 0) return "EMPTY";

            var sb = new StringBuilder(devices.Count * 128);
            foreach (var dev in devices)
            {
                bool isConnected = activeSessions.TryGetValue(dev.DeviceId, out var session);
                string remoteEp = session?.RemoteEndPoint?.Address?.ToString() ?? string.Empty;
                int remotePort = session?.RemoteTcpPort ?? 0;

                sb.Append(dev.DeviceId).Append('|')
                  .Append(dev.DeviceName).Append('|')
                  .Append(dev.DeviceType ?? string.Empty).Append('|')
                  .Append(dev.IsPaired ? '1' : '0').Append('|')
                  .Append(isConnected ? '1' : '0').Append('|')
                  .Append(session?.HasPendingIncomingPairRequest == true ? '1' : '0').Append('|')
                  .Append(session?.PendingVerificationKey ?? string.Empty).Append('|')
                  .Append(remoteEp).Append(':').Append(remotePort).Append('|')
                  .Append(dev.LastKnownIp ?? string.Empty).Append(':').Append(dev.LastKnownTcpPort).Append('|')
                  .Append(dev.LastBatteryPercent).Append('|')
                  .Append(dev.IsCharging ? '1' : '0').Append('|')
                  .Append(dev.EnableNotifications ? '1' : '0').Append('|')
                  .Append(dev.ShowDesktopNotifications ? '1' : '0').Append('|')
                  .Append(dev.QuietNotifications ? '1' : '0').Append('|')
                  .Append(dev.PersistentNotifications ? '1' : '0').Append(';');
            }
            return sb.ToString();
        }

        private Label CreateBadge(string text, Color backColor, Color foreColor, Color borderColor, float scale, string? tooltip = null)
        {
            var badge = new Label
            {
                Text = text,
                Font = new Font("Segoe UI", 8.5F, FontStyle.Regular),
                AutoSize = true,
                BackColor = backColor,
                ForeColor = foreColor,
                Padding = new Padding((int)(6 * scale), (int)(2 * scale), (int)(6 * scale), (int)(2 * scale)),
                Margin = new Padding(0, 0, (int)(5 * scale), 0),
                Cursor = Cursors.Default
            };
            badge.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new Rectangle(0, 0, badge.Width - 1, badge.Height - 1);
                using var pen = new Pen(borderColor, 1);
                DrawRoundedRectangle(e.Graphics, pen, rect, 3);
            };
            if (!string.IsNullOrEmpty(tooltip))
            {
                _toolTip.SetToolTip(badge, tooltip);
            }
            return badge;
        }

        private static void DrawRoundedRectangle(Graphics g, Pen pen, Rectangle bounds, int radius)
        {
            using var path = GetRoundedPath(bounds, radius);
            g.DrawPath(pen, path);
        }

        private static GraphicsPath GetRoundedPath(Rectangle bounds, int radius)
        {
            int diameter = radius * 2;
            var path = new GraphicsPath();
            var arc = new Rectangle(bounds.Location, new Size(diameter, diameter));

            path.AddArc(arc, 180, 90);
            arc.X = bounds.Right - diameter;
            path.AddArc(arc, 270, 90);
            arc.Y = bounds.Bottom - diameter;
            path.AddArc(arc, 0, 90);
            arc.X = bounds.Left;
            path.AddArc(arc, 90, 90);
            path.CloseFigure();
            return path;
        }

        private Button CreateActionButton(
            string icon,
            string label,
            string tooltip,
            Color backColor,
            Color borderColor,
            Color foreColor,
            Color hoverColor,
            float scale,
            bool compact,
            EventHandler onClick)
        {
            var btn = new Button
            {
                Text = compact ? icon : $"{icon}  {label}",
                Tag = (icon, label),
                Font = new Font("Segoe UI", compact ? 10F : 9F, FontStyle.Regular),
                AutoSize = !compact,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Size = compact ? new Size((int)(34 * scale), (int)(32 * scale)) : Size.Empty,
                MinimumSize = compact ? new Size((int)(34 * scale), (int)(32 * scale)) : new Size((int)(70 * scale), (int)(32 * scale)),
                Padding = compact ? Padding.Empty : new Padding((int)(8 * scale), (int)(4 * scale), (int)(8 * scale), (int)(4 * scale)),
                Margin = new Padding((int)(2 * scale), 0, (int)(2 * scale), 0),
                BackColor = backColor,
                ForeColor = foreColor,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                UseMnemonic = false,
                TextAlign = ContentAlignment.MiddleCenter
            };
            btn.FlatAppearance.BorderColor = borderColor;
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.MouseOverBackColor = hoverColor;
            btn.Click += onClick;
            _toolTip.SetToolTip(btn, tooltip);
            return btn;
        }

        private Panel CreateDeviceCard(TrustedDevice dev, bool isConnected, DeviceSession? session)
        {
            float scale = (this.DeviceDpi > 0 ? this.DeviceDpi : 96f) / 96f;
            int cardWidth = Math.Max((int)(340 * scale), _devicesPanel.ClientSize.Width - (int)(44 * scale));
            int cardHeight = (int)(86 * scale);
            bool isCompact = cardWidth < (int)(840 * scale);

            var card = new BufferedPanel(resizeRedraw: true)
            {
                Width = cardWidth,
                Height = cardHeight,
                Margin = new Padding(0, 0, 0, (int)(10 * scale)),
                BackColor = Color.White
            };

            Color accentColor;
            if (session != null && session.HasPendingIncomingPairRequest)
            {
                accentColor = Color.FromArgb(245, 158, 11);
            }
            else if (isConnected)
            {
                accentColor = dev.IsPaired ? Color.FromArgb(16, 185, 129) : Color.FromArgb(59, 130, 246);
            }
            else
            {
                accentColor = Color.FromArgb(203, 213, 225);
            }

            card.Paint += (s, e) =>
            {
                using var pen = new Pen(Color.FromArgb(226, 232, 240), 1);
                e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);

                using var brush = new SolidBrush(accentColor);
                e.Graphics.FillRectangle(brush, 0, 0, (int)(4 * scale), card.Height);
            };

            card.MouseEnter += (s, e) => card.BackColor = Color.FromArgb(252, 253, 255);
            card.MouseLeave += (s, e) => card.BackColor = Color.White;

            // 1. Right Actions Flow Panel
            int actionTopPadding = Math.Max(0, (int)((cardHeight - (32 * scale)) / 2));
            var pnlActions = new BufferedFlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.Transparent,
                Margin = Padding.Empty,
                Padding = new Padding(0, actionTopPadding, (int)(14 * scale), 0)
            };

            if (dev.IsPaired)
            {
                if (isConnected && session != null)
                {
                    // Alerts button
                    var btnAlerts = CreateActionButton(
                        "🔔",
                        "Alerts",
                        "Alerts — View incoming notifications mirrored from this phone",
                        Color.FromArgb(250, 245, 255),
                        Color.FromArgb(221, 214, 254),
                        Color.FromArgb(109, 40, 217),
                        Color.FromArgb(237, 233, 254),
                        scale,
                        isCompact,
                        (s, e) => (this.FindForm() as MainForm)?.ShowTab(SidebarTab.Notifications));
                    pnlActions.Controls.Add(btnAlerts);

                    // Messages button
                    var btnSms = CreateActionButton(
                        "💬",
                        "SMS",
                        "Messages — Open SMS tab to read and compose text messages",
                        Color.FromArgb(239, 246, 255),
                        Color.FromArgb(191, 219, 254),
                        Color.FromArgb(29, 78, 216),
                        Color.FromArgb(219, 234, 254),
                        scale,
                        isCompact,
                        (s, e) =>
                        {
                            _ = _daemon.SmsPlugin.RequestConversationsAsync(session);
                            (this.FindForm() as MainForm)?.ShowTab(SidebarTab.Sms);
                        });
                    pnlActions.Controls.Add(btnSms);

                    // Ping button
                    Button? btnPing = null;
                    btnPing = CreateActionButton(
                        "⚡",
                        "Ping",
                        "Ping Phone — Sends a sound/vibrate alert to locate your phone or test connectivity",
                        Color.FromArgb(240, 253, 244),
                        Color.FromArgb(187, 247, 208),
                        Color.FromArgb(21, 128, 61),
                        Color.FromArgb(220, 252, 231),
                        scale,
                        isCompact,
                        async (s, e) =>
                        {
                            if (btnPing == null || !btnPing.Enabled) return;
                            btnPing.Enabled = false;
                            btnPing.Text = "⏳";
                            try
                            {
                                await _daemon.PingPlugin.SendPingAsync(session);
                                NotificationService.ShowToast(
                                    "Ping Sent",
                                    $"Ping alert sent to {dev.DeviceName}! Check your phone.",
                                    "Kerkenez Connect",
                                    ToastIcon.Info);

                                btnPing.Text = "✓";
                                await Task.Delay(1200);
                            }
                            catch
                            {
                                btnPing.Text = "✕";
                                await Task.Delay(1200);
                            }
                            finally
                            {
                                bool currCompact = card.Width < (int)(840 * scale);
                                btnPing.Text = currCompact ? "⚡" : "⚡  Ping";
                                btnPing.Enabled = true;
                            }
                        });
                    pnlActions.Controls.Add(btnPing);
                }

                // Settings button for paired device
                var btnSettings = CreateActionButton(
                    "⚙️",
                    "Settings",
                    "Device Settings — Configure notifications, quiet mode, clipboard, and features for this device",
                    Color.FromArgb(243, 244, 246),
                    Color.FromArgb(209, 213, 219),
                    Color.FromArgb(55, 65, 81),
                    Color.FromArgb(229, 231, 235),
                    scale,
                    isCompact,
                    (s, e) =>
                    {
                        using var dlg = new Dialogs.DeviceSettingsDialog(dev, _daemon);
                        if (dlg.ShowDialog(this) == DialogResult.OK)
                        {
                            RefreshDevicesList();
                        }
                    });
                pnlActions.Controls.Add(btnSettings);

                // Unpair button
                var btnUnpair = CreateActionButton(
                    "✕",
                    "Unpair",
                    "Unpair — Disconnect and forget this device",
                    Color.FromArgb(255, 241, 242),
                    Color.FromArgb(254, 205, 211),
                    Color.FromArgb(190, 18, 60),
                    Color.FromArgb(255, 228, 230),
                    scale,
                    isCompact,
                    async (s, e) =>
                    {
                        var confirm = MessageBox.Show(
                            $"Are you sure you want to unpair '{dev.DeviceName}'?",
                            "Confirm Unpair",
                            MessageBoxButtons.YesNo,
                            MessageBoxIcon.Question);

                        if (confirm != DialogResult.Yes) return;

                        if (session != null) await session.SendPairResponseAsync(false);
                        _daemon.PairingManager.Unpair(dev.DeviceId);
                        RefreshDevicesList();
                    });
                pnlActions.Controls.Add(btnUnpair);
            }
            else if (session != null && session.HasPendingIncomingPairRequest)
            {
                var btnAccept = CreateActionButton(
                    "✓",
                    "Accept",
                    "Accept pairing request from this phone",
                    Color.FromArgb(22, 163, 74),
                    Color.FromArgb(21, 128, 61),
                    Color.White,
                    Color.FromArgb(21, 128, 61),
                    scale,
                    isCompact,
                    async (s, e) =>
                    {
                        await session.AcceptPairingAsync();
                        RefreshDevicesList();
                    });

                var btnReject = CreateActionButton(
                    "✕",
                    "Decline",
                    "Decline incoming pairing request",
                    Color.FromArgb(255, 241, 242),
                    Color.FromArgb(254, 205, 211),
                    Color.FromArgb(220, 38, 38),
                    Color.FromArgb(255, 228, 230),
                    scale,
                    isCompact,
                    async (s, e) =>
                    {
                        await session.RejectPairingAsync();
                        RefreshDevicesList();
                    });

                pnlActions.Controls.Add(btnAccept);
                pnlActions.Controls.Add(btnReject);
            }
            else
            {
                Button? btnPair = null;
                btnPair = CreateActionButton(
                    "🔗",
                    "Pair",
                    "Send pairing request to this device",
                    Color.FromArgb(37, 99, 235),
                    Color.FromArgb(29, 78, 216),
                    Color.White,
                    Color.FromArgb(29, 78, 216),
                    scale,
                    isCompact,
                    async (s, e) =>
                    {
                        if (btnPair != null)
                        {
                            btnPair.Enabled = false;
                            btnPair.Text = "⏳";
                        }
                        try
                        {
                            if (session != null)
                            {
                                await session.RequestPairingAsync();
                            }
                            else if (!string.IsNullOrWhiteSpace(dev.LastKnownIp) && IPAddress.TryParse(dev.LastKnownIp, out var knownIp))
                            {
                                int port = dev.LastKnownTcpPort > 0 ? dev.LastKnownTcpPort : _daemon.ConfigService.Settings.TcpPort;
                                await _daemon.ConnectionManager.ConnectToDeviceByIpAsync(knownIp, port);
                                if (_daemon.ConnectionManager.TryGetSession(dev.DeviceId, out var newSession) && newSession != null)
                                {
                                    await newSession.RequestPairingAsync();
                                }
                            }
                            else if (IPAddress.TryParse(dev.DeviceId.Replace("remote-ip-", "").Replace("_", "."), out var ip))
                            {
                                await _daemon.ConnectionManager.ConnectToDeviceByIpAsync(ip);
                            }
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show($"Pairing error: {ex.Message}", "Pairing", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }
                        finally
                        {
                            RefreshDevicesList();
                        }
                    });

                var btnForget = CreateActionButton(
                    "✕",
                    "Forget",
                    "Remove this discovered device",
                    Color.FromArgb(241, 245, 249),
                    Color.FromArgb(203, 213, 225),
                    Color.FromArgb(100, 116, 139),
                    Color.FromArgb(248, 250, 252),
                    scale,
                    isCompact,
                    (s, e) =>
                    {
                        _daemon.PairingManager.RemoveDevice(dev.DeviceId);
                        RefreshDevicesList();
                    });

                pnlActions.Controls.Add(btnPair);
                pnlActions.Controls.Add(btnForget);
            }

            // Tag card with responsive button updater
            card.Tag = new Action<bool>(compact =>
            {
                foreach (Control c in pnlActions.Controls)
                {
                    if (c is Button btn && btn.Tag is ValueTuple<string, string> tuple)
                    {
                        string icon = tuple.Item1;
                        string label = tuple.Item2;
                        btn.Text = compact ? icon : $"{icon}  {label}";
                        btn.AutoSize = !compact;
                        btn.Size = compact ? new Size((int)(34 * scale), (int)(32 * scale)) : Size.Empty;
                        btn.MinimumSize = compact ? new Size((int)(34 * scale), (int)(32 * scale)) : new Size((int)(70 * scale), (int)(32 * scale));
                        btn.Padding = compact ? Padding.Empty : new Padding((int)(8 * scale), (int)(4 * scale), (int)(8 * scale), (int)(4 * scale));
                        btn.Font = new Font("Segoe UI", compact ? 10F : 9F, FontStyle.Regular);
                    }
                }
            });

            // 2. Left Info Panel
            var pnlInfo = new BufferedPanel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.Transparent,
                Padding = Padding.Empty
            };

            string deviceIcon = DeviceIconHelper.GetDeviceIcon(dev.DeviceType);

            var lblName = new Label
            {
                Text = $"{deviceIcon}  {dev.DeviceName}",
                Font = new Font("Segoe UI", 11.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                Location = new Point((int)(16 * scale), (int)(14 * scale)),
                AutoSize = true
            };
            _toolTip.SetToolTip(lblName, $"{dev.DeviceName} ({DeviceIconHelper.GetDeviceTypeDisplayName(dev.DeviceType)})");
            pnlInfo.Controls.Add(lblName);

            var pnlBadges = new BufferedFlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.Transparent,
                Location = new Point((int)(16 * scale), (int)(44 * scale)),
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };

            // Badge: Connection Status
            if (session != null && session.HasPendingIncomingPairRequest)
            {
                pnlBadges.Controls.Add(CreateBadge(
                    $"⚠️ Pair Request (PIN: {session.PendingVerificationKey})",
                    Color.FromArgb(254, 243, 199),
                    Color.FromArgb(180, 83, 9),
                    Color.FromArgb(253, 230, 138),
                    scale,
                    "Incoming pairing request waiting for confirmation"));
            }
            else if (isConnected)
            {
                string ipInfo = "";
                if (session?.RemoteEndPoint != null)
                {
                    var addr = session.RemoteEndPoint.Address.IsIPv4MappedToIPv6
                        ? session.RemoteEndPoint.Address.MapToIPv4()
                        : session.RemoteEndPoint.Address;
                    int displayPort = session.RemoteTcpPort > 0 ? session.RemoteTcpPort : 1716;
                    ipInfo = $" (IP: {addr}:{displayPort})";
                }

                if (dev.IsPaired)
                {
                    pnlBadges.Controls.Add(CreateBadge(
                        "● Connected",
                        Color.FromArgb(236, 253, 245),
                        Color.FromArgb(5, 150, 105),
                        Color.FromArgb(167, 243, 208),
                        scale,
                        $"Device is actively connected{ipInfo}"));
                }
                else
                {
                    pnlBadges.Controls.Add(CreateBadge(
                        "○ Discovered",
                        Color.FromArgb(239, 246, 255),
                        Color.FromArgb(29, 78, 216),
                        Color.FromArgb(191, 219, 254),
                        scale,
                        $"Device discovered on local network{ipInfo}"));
                }
            }
            else
            {
                string offText = dev.IsPaired ? "○ Offline" : "○ Disconnected";
                int knownPort = dev.LastKnownTcpPort > 0 ? dev.LastKnownTcpPort : 1716;
                string lastIpNote = !string.IsNullOrWhiteSpace(dev.LastKnownIp) ? $" (Last IP: {dev.LastKnownIp}:{knownPort})" : "";
                pnlBadges.Controls.Add(CreateBadge(
                    offText,
                    Color.FromArgb(248, 250, 252),
                    Color.FromArgb(100, 116, 139),
                    Color.FromArgb(226, 232, 240),
                    scale,
                    $"Device is currently disconnected{lastIpNote}"));
            }

            // Badge: Battery (Compact: icon + value)
            if (dev.LastBatteryPercent >= 0)
            {
                if (dev.IsCharging)
                {
                    pnlBadges.Controls.Add(CreateBadge(
                        $"⚡ {dev.LastBatteryPercent}%",
                        Color.FromArgb(236, 253, 245),
                        Color.FromArgb(4, 120, 87),
                        Color.FromArgb(167, 243, 208),
                        scale,
                        $"Battery: {dev.LastBatteryPercent}% (Charging)"));
                }
                else if (dev.LastBatteryPercent <= 20)
                {
                    pnlBadges.Controls.Add(CreateBadge(
                        $"🪫 {dev.LastBatteryPercent}%",
                        Color.FromArgb(254, 242, 242),
                        Color.FromArgb(220, 38, 38),
                        Color.FromArgb(254, 202, 202),
                        scale,
                        $"Low battery: {dev.LastBatteryPercent}%"));
                }
                else
                {
                    pnlBadges.Controls.Add(CreateBadge(
                        $"🔋 {dev.LastBatteryPercent}%",
                        Color.FromArgb(248, 250, 252),
                        Color.FromArgb(51, 65, 85),
                        Color.FromArgb(226, 232, 240),
                        scale,
                        $"Battery: {dev.LastBatteryPercent}%"));
                }
            }
            else
            {
                pnlBadges.Controls.Add(CreateBadge(
                    "⚡ --",
                    Color.FromArgb(248, 250, 252),
                    Color.FromArgb(148, 163, 184),
                    Color.FromArgb(226, 232, 240),
                    scale,
                    "Battery level unknown"));
            }

            // Badges: Notification / Quiet / Persistent status (Compact icons with rich tooltips)
            if (dev.IsPaired)
            {
                if (!dev.EnableNotifications)
                {
                    pnlBadges.Controls.Add(CreateBadge(
                        "🔕",
                        Color.FromArgb(254, 242, 242),
                        Color.FromArgb(185, 28, 28),
                        Color.FromArgb(254, 202, 202),
                        scale,
                        "Notifications: Disabled for this device"));
                }
                else
                {
                    if (!dev.ShowDesktopNotifications)
                    {
                        pnlBadges.Controls.Add(CreateBadge(
                            "🪟✕",
                            Color.FromArgb(241, 245, 249),
                            Color.FromArgb(100, 116, 139),
                            Color.FromArgb(226, 232, 240),
                            scale,
                            "Desktop Popups: Off (Notifications only logged in app)"));
                    }
                    if (dev.QuietNotifications)
                    {
                        pnlBadges.Controls.Add(CreateBadge(
                            "🤫",
                            Color.FromArgb(243, 232, 255),
                            Color.FromArgb(126, 34, 206),
                            Color.FromArgb(233, 213, 255),
                            scale,
                            "Quiet Mode: Zero noise / silent alerts on PC"));
                    }
                    if (dev.PersistentNotifications)
                    {
                        pnlBadges.Controls.Add(CreateBadge(
                            "📌",
                            Color.FromArgb(254, 243, 199),
                            Color.FromArgb(180, 83, 9),
                            Color.FromArgb(253, 230, 138),
                            scale,
                            "Persistent: Notifications stay on screen until closed"));
                    }
                }
            }

            pnlBadges.WrapContents = true;
            pnlInfo.Controls.Add(pnlBadges);
            pnlInfo.Resize += (s, e) => pnlBadges.MaximumSize = new Size(Math.Max(50, pnlInfo.Width - (int)(16 * scale)), 0);

            // Add to card: Actions docked Right FIRST, Info docked Fill SECOND
            card.Controls.Add(pnlActions);
            card.Controls.Add(pnlInfo);
            pnlActions.BringToFront();

            return card;
        }

        private void OnDeviceDiscovered(DeviceDiscoveredEvent e)
        {
            if (_daemon.PairingManager.IsSelf(e.DeviceId, e.DeviceName)) return;
            RefreshDevicesList();
        }
        private void OnDeviceConnected(DeviceConnectedEvent e) => RefreshDevicesList();
        private void OnDeviceDisconnected(DeviceDisconnectedEvent e) => RefreshDevicesList();
        private void OnPairingChanged(DevicePairingChangedEvent e) => RefreshDevicesList();
        private void OnPairingRequested(DevicePairingRequestedEvent e) => RefreshDevicesList();
        private void OnBatteryChanged(BatteryStatusChangedEvent e) => RefreshDevicesList();
        private void OnDeviceUpdated(TrustedDevice _) => RefreshDevicesList();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                EventBus.Unsubscribe<DeviceDiscoveredEvent>(OnDeviceDiscovered);
                EventBus.Unsubscribe<DeviceConnectedEvent>(OnDeviceConnected);
                EventBus.Unsubscribe<DeviceDisconnectedEvent>(OnDeviceDisconnected);
                EventBus.Unsubscribe<DevicePairingChangedEvent>(OnPairingChanged);
                EventBus.Unsubscribe<DevicePairingRequestedEvent>(OnPairingRequested);
                EventBus.Unsubscribe<BatteryStatusChangedEvent>(OnBatteryChanged);
                _daemon.PairingManager.DeviceUpdated -= OnDeviceUpdated;

                DisposePanelChildren(_devicesPanel);
                _toolTip.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
