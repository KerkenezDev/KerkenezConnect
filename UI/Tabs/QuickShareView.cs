using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.UI.Dialogs;

namespace KerkenezConnect.UI.Tabs
{
    public sealed class QuickShareView : UserControl
    {
        private sealed record ProtocolOption(string Key, string Label)
        {
            public override string ToString() => Label;
        }

        private readonly ConnectDaemonService _daemon;
        private readonly ToolTip _toolTip = new() { InitialDelay = 250, AutoPopDelay = 8000, ReshowDelay = 100, ShowAlways = true };
        private readonly List<string> _stagedPaths = new();
        private readonly System.Windows.Forms.Timer _countdownTimer;

        private ComboBox _cmbProtocol = null!;
        private FlowLayoutPanel _pnlProviderToggles = null!;
        private Panel _pnlErrorBanner = null!;
        private Label _lblErrorBanner = null!;
        private Button _btnRefresh = null!;
        private Button _btnSelectFiles = null!;
        private Button _btnSelectFolder = null!;
        private Button _btnSendText = null!;

        private FlowLayoutPanel _bodyFlow = null!;
        private Label _lblDevicesHeader = null!;
        private FlowLayoutPanel _peersFlow = null!;
        private Label _lblTransfersHeader = null!;
        private FlowLayoutPanel _transfersFlow = null!;

        private Panel _stagedDrawer = null!;
        private Label _lblStagedSummary = null!;
        private FlowLayoutPanel _stagedChipsFlow = null!;

        private bool _suppressProtocolChange;
        private bool _protocolInitialized;
        private string _selectedProtocolKey = "all";
        private bool _disposed;

        public IReadOnlyList<string> StagedPaths => _stagedPaths;
        public bool IsStagedDrawerVisible => _stagedDrawer.Visible;
        public string SelectedProtocolKey => _selectedProtocolKey;

        public QuickShareView(ConnectDaemonService daemon)
        {
            _daemon = daemon;
            _countdownTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _countdownTimer.Tick += (s, e) => RefreshProviderTogglesOnly();

            InitializeComponent();
            EventBus.Subscribe<NearbyShareUpdatedEvent>(OnNearbyShareUpdated);
            RefreshView();
        }

        public void SelectProtocolFilter(string protocolKey)
        {
            _selectedProtocolKey = string.IsNullOrWhiteSpace(protocolKey) ? "all" : protocolKey;
            if (_cmbProtocol.Items.Count > 0)
            {
                _suppressProtocolChange = true;
                try
                {
                    for (int i = 0; i < _cmbProtocol.Items.Count; i++)
                    {
                        if (_cmbProtocol.Items[i] is ProtocolOption opt &&
                            string.Equals(opt.Key, _selectedProtocolKey, StringComparison.OrdinalIgnoreCase))
                        {
                            _cmbProtocol.SelectedIndex = i;
                            break;
                        }
                    }
                }
                finally
                {
                    _suppressProtocolChange = false;
                }
            }
            RefreshPeersSection();
        }

        public void StagePaths(IEnumerable<string> paths)
        {
            if (paths == null) return;
            bool changed = false;

            foreach (string raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string trimmed = raw.Trim();
                if (!File.Exists(trimmed) && !Directory.Exists(trimmed)) continue;

                string full = Path.GetFullPath(trimmed);
                if (!_stagedPaths.Any(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase)))
                {
                    _stagedPaths.Add(full);
                    changed = true;
                }
            }

            if (changed || _stagedPaths.Count > 0)
            {
                RebuildStagedDrawer();
            }
        }

        public void RemoveStagedPath(string fullPath)
        {
            int idx = _stagedPaths.FindIndex(p => string.Equals(p, fullPath, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _stagedPaths.RemoveAt(idx);
                RebuildStagedDrawer();
            }
        }

        public void ClearStagedPaths()
        {
            if (_stagedPaths.Count == 0 && !_stagedDrawer.Visible) return;
            _stagedPaths.Clear();
            RebuildStagedDrawer();
        }

        private void InitializeComponent()
        {
            this.Dock = DockStyle.Fill;
            this.BackColor = Color.FromArgb(248, 249, 250);
            this.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            this.AllowDrop = true;

            this.DragEnter += (s, e) =>
            {
                if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    e.Effect = DragDropEffects.Copy;
                }
            };
            this.DragDrop += (s, e) =>
            {
                if (e.Data?.GetData(DataFormats.FileDrop) is string[] dropped && dropped.Length > 0)
                {
                    StagePaths(dropped);
                }
            };

            // 1. Top Header & Control Card
            var topCard = new Panel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.White,
                Padding = new Padding(20, 14, 20, 12)
            };
            topCard.Paint += (s, e) =>
            {
                using var pen = new Pen(Color.FromArgb(222, 226, 230), 1);
                e.Graphics.DrawLine(pen, 0, topCard.Height - 1, topCard.Width, topCard.Height - 1);
            };

            var topStack = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0)
            };

            // Row 1: Title + Protocol Dropdown + Inline Provider Toggles
            var row1 = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Margin = new Padding(0, 0, 0, 8)
            };

            var lblTitle = new Label
            {
                Text = "📡  Quick Share",
                Font = new Font("Segoe UI", 12F, FontStyle.Bold),
                ForeColor = Color.FromArgb(25, 28, 34),
                AutoSize = true,
                Margin = new Padding(0, 4, 16, 4)
            };

            var lblFilter = new Label
            {
                Text = "Protocol:",
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(75, 85, 99),
                AutoSize = true,
                Margin = new Padding(0, 8, 6, 4)
            };

            _cmbProtocol = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 148,
                Font = new Font("Segoe UI", 9F),
                Margin = new Padding(0, 4, 16, 4)
            };
            _cmbProtocol.SelectedIndexChanged += (s, e) =>
            {
                if (_suppressProtocolChange) return;
                if (_cmbProtocol.SelectedItem is ProtocolOption opt)
                {
                    _selectedProtocolKey = opt.Key;
                    RefreshPeersSection();
                }
            };

            _pnlProviderToggles = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Margin = new Padding(0, 2, 0, 0)
            };

            row1.Controls.Add(lblTitle);
            row1.Controls.Add(lblFilter);
            row1.Controls.Add(_cmbProtocol);
            row1.Controls.Add(_pnlProviderToggles);

            // Row 2: Action buttons
            var row2 = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Margin = new Padding(0, 0, 0, 2)
            };

            _btnRefresh = CreateToolbarButton("🔄  Refresh / Scan", isPrimary: false);
            _btnRefresh.Click += (s, e) =>
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand
                {
                    Command = "nearby_scan",
                    ProtocolId = _selectedProtocolKey
                });
            };

            _btnSelectFiles = CreateToolbarButton("📁  Select Files...", isPrimary: true);
            _btnSelectFiles.Click += (s, e) => PromptAddFiles();

            _btnSelectFolder = CreateToolbarButton("📂  Select Folder...", isPrimary: false);
            _btnSelectFolder.Click += (s, e) => PromptAddFolder();

            _btnSendText = CreateToolbarButton("📋  Send Text / Link...", isPrimary: false);
            _btnSendText.Click += (s, e) => PromptSendTextToAnyPeer();

            row2.Controls.Add(_btnRefresh);
            row2.Controls.Add(_btnSelectFiles);
            row2.Controls.Add(_btnSelectFolder);
            row2.Controls.Add(_btnSendText);

            // Row 3: Error / Warning Banner (hidden unless a provider reports LastError)
            _pnlErrorBanner = new Panel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.FromArgb(254, 242, 242),
                Padding = new Padding(10, 6, 10, 6),
                Margin = new Padding(0, 8, 0, 0),
                Visible = false
            };
            _pnlErrorBanner.Paint += (s, e) =>
            {
                using var pen = new Pen(Color.FromArgb(252, 165, 165), 1);
                e.Graphics.DrawRectangle(pen, 0, 0, _pnlErrorBanner.Width - 1, _pnlErrorBanner.Height - 1);
            };
            _lblErrorBanner = new Label
            {
                AutoSize = true,
                ForeColor = Color.FromArgb(153, 27, 27),
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                MaximumSize = new Size(760, 0)
            };
            _pnlErrorBanner.Controls.Add(_lblErrorBanner);

            topStack.Controls.Add(row1);
            topStack.Controls.Add(row2);
            topStack.Controls.Add(_pnlErrorBanner);
            topCard.Controls.Add(topStack);

            // 2. Bottom Collapsible Staged-Files Drawer (hidden by default)
            _stagedDrawer = new Panel
            {
                Dock = DockStyle.Bottom,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.FromArgb(244, 248, 253),
                Padding = new Padding(20, 10, 20, 12),
                Visible = false
            };
            _stagedDrawer.Paint += (s, e) =>
            {
                using var accentPen = new Pen(Color.FromArgb(0, 120, 215), 2);
                e.Graphics.DrawLine(accentPen, 0, 0, _stagedDrawer.Width, 0);
            };

            var drawerHeader = new Panel
            {
                Dock = DockStyle.Top,
                Height = 32,
                BackColor = Color.Transparent
            };

            _lblStagedSummary = new Label
            {
                Text = "0 items selected",
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(0, 82, 163),
                AutoSize = true,
                Location = new Point(0, 6)
            };

            var drawerButtons = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false
            };

            var btnDrawerAddFiles = CreateSmallButton("+ Add Files");
            btnDrawerAddFiles.Click += (s, e) => PromptAddFiles();

            var btnDrawerAddFolder = CreateSmallButton("+ Add Folder");
            btnDrawerAddFolder.Click += (s, e) => PromptAddFolder();

            var btnDrawerClear = CreateSmallButton("Clear All");
            btnDrawerClear.ForeColor = Color.FromArgb(185, 28, 28);
            btnDrawerClear.Click += (s, e) => ClearStagedPaths();

            drawerButtons.Controls.Add(btnDrawerAddFiles);
            drawerButtons.Controls.Add(btnDrawerAddFolder);
            drawerButtons.Controls.Add(btnDrawerClear);

            drawerHeader.Controls.Add(_lblStagedSummary);
            drawerHeader.Controls.Add(drawerButtons);

            _stagedChipsFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MaximumSize = new Size(0, 110),
                AutoScroll = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Padding = new Padding(0, 6, 0, 0),
                BackColor = Color.Transparent
            };

            _stagedDrawer.Controls.Add(_stagedChipsFlow);
            _stagedDrawer.Controls.Add(drawerHeader);

            // 3. Main Scrollable Content
            var scrollHost = new Panel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                Padding = new Padding(20, 16, 20, 20),
                BackColor = Color.FromArgb(248, 249, 250)
            };

            _bodyFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0)
            };

            _lblDevicesHeader = new Label
            {
                Text = "Nearby Devices",
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 8)
            };

            _peersFlow = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0, 0, 0, 18)
            };

            _lblTransfersHeader = new Label
            {
                Text = "Active & Recent Transfers",
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 8)
            };

            _transfersFlow = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0, 0, 0, 8)
            };

            _bodyFlow.Controls.Add(_lblDevicesHeader);
            _bodyFlow.Controls.Add(_peersFlow);
            _bodyFlow.Controls.Add(_lblTransfersHeader);
            _bodyFlow.Controls.Add(_transfersFlow);
            scrollHost.Controls.Add(_bodyFlow);

            scrollHost.Resize += (s, e) => UpdateSectionWidths();

            this.Controls.Add(scrollHost);
            this.Controls.Add(_stagedDrawer);
            this.Controls.Add(topCard);
        }

        private void UpdateSectionWidths()
        {
            int targetW = Math.Max(460, this.ClientSize.Width - 68);
            foreach (Control c in _peersFlow.Controls)
            {
                c.Width = targetW;
            }
            foreach (Control c in _transfersFlow.Controls)
            {
                c.Width = targetW;
            }
        }

        private void OnNearbyShareUpdated(NearbyShareUpdatedEvent _)
        {
            if (this.IsDisposed || _disposed) return;
            if (this.InvokeRequired)
            {
                try { this.BeginInvoke(new Action(RefreshView)); } catch { }
                return;
            }
            RefreshView();
        }

        public void RefreshView()
        {
            if (this.IsDisposed || _disposed) return;

            var providers = _daemon.NearbyShareManager.GetProviderStatuses();
            RebuildProtocolDropdown(providers);
            RebuildProviderToggles(providers);
            UpdateErrorBanner(providers);
            RefreshPeersSection();
            RefreshTransfersSection();

            bool anyCountdown = providers.Any(p => p.IsRunning && p.ExpiresAtUnixMs.HasValue);
            if (anyCountdown && !_countdownTimer.Enabled) _countdownTimer.Start();
            else if (!anyCountdown && _countdownTimer.Enabled) _countdownTimer.Stop();
        }

        private void RefreshProviderTogglesOnly()
        {
            if (this.IsDisposed || _disposed) return;
            var providers = _daemon.NearbyShareManager.GetProviderStatuses();
            RebuildProviderToggles(providers);
            if (!providers.Any(p => p.IsRunning && p.ExpiresAtUnixMs.HasValue))
            {
                _countdownTimer.Stop();
            }
        }

        private void RebuildProtocolDropdown(List<NearbyProviderStatusDto> providers)
        {
            var options = new List<ProtocolOption>();
            foreach (var p in providers)
            {
                options.Add(new ProtocolOption(p.ProtocolId, p.DisplayName));
            }
            options.Add(new ProtocolOption("all", "All Protocols"));

            if (!_protocolInitialized)
            {
                _protocolInitialized = true;
                string preferred = _daemon.ConfigService.Settings.DefaultNearbyProtocol;
                if (options.Any(o => string.Equals(o.Key, preferred, StringComparison.OrdinalIgnoreCase)))
                {
                    _selectedProtocolKey = preferred;
                }
                else
                {
                    _selectedProtocolKey = providers.Count > 0 ? providers[0].ProtocolId : "all";
                }
            }

            bool same = _cmbProtocol.Items.Count == options.Count &&
                        options.Select((o, i) => _cmbProtocol.Items[i] is ProtocolOption cur &&
                            string.Equals(cur.Key, o.Key, StringComparison.OrdinalIgnoreCase) &&
                            cur.Label == o.Label).All(x => x);

            _suppressProtocolChange = true;
            try
            {
                if (!same)
                {
                    _cmbProtocol.Items.Clear();
                    foreach (var o in options)
                    {
                        _cmbProtocol.Items.Add(o);
                    }
                }

                int matchIdx = options.FindIndex(o => string.Equals(o.Key, _selectedProtocolKey, StringComparison.OrdinalIgnoreCase));
                if (matchIdx < 0)
                {
                    matchIdx = 0;
                    _selectedProtocolKey = options[0].Key;
                }
                _cmbProtocol.SelectedIndex = matchIdx;
            }
            finally
            {
                _suppressProtocolChange = false;
            }
        }

        private void RebuildProviderToggles(List<NearbyProviderStatusDto> providers)
        {
            DisposeAndClearControls(_pnlProviderToggles);

            if (providers.Count == 0)
            {
                var lblNone = new Label
                {
                    Text = "No sharing providers registered",
                    ForeColor = Color.FromArgb(120, 128, 138),
                    Font = new Font("Segoe UI", 8.5F, FontStyle.Italic),
                    AutoSize = true,
                    Margin = new Padding(0, 6, 0, 0)
                };
                _pnlProviderToggles.Controls.Add(lblNone);
                return;
            }

            foreach (var p in providers)
            {
                string label;
                NearbyVisibilityMode nextMode;
                if (p.SupportsVisibilityTimer)
                {
                    if (!p.IsRunning || p.VisibilityMode == NearbyVisibilityMode.Off)
                    {
                        label = $"{p.DisplayName}: Off";
                        nextMode = NearbyVisibilityMode.Everyone10Min;
                    }
                    else if (p.VisibilityMode == NearbyVisibilityMode.Everyone10Min)
                    {
                        string rem = FormatRemainingCountdown(p.ExpiresAtUnixMs);
                        label = string.IsNullOrEmpty(rem) ? $"{p.DisplayName}: On (10m)" : $"{p.DisplayName}: On ({rem})";
                        nextMode = NearbyVisibilityMode.AlwaysEveryone;
                    }
                    else
                    {
                        label = $"{p.DisplayName}: Always On";
                        nextMode = NearbyVisibilityMode.Off;
                    }
                }
                else
                {
                    label = p.IsRunning ? $"{p.DisplayName}: On" : $"{p.DisplayName}: Off";
                    nextMode = p.IsRunning ? NearbyVisibilityMode.Off : NearbyVisibilityMode.AlwaysEveryone;
                }

                string capturedId = p.ProtocolId;
                var btn = CreateTogglePill(label, p.IsRunning);
                _toolTip.SetToolTip(btn, p.SupportsVisibilityTimer
                    ? $"Click to cycle {p.DisplayName} visibility (Off → 10 min → Always On)"
                    : $"Click to turn {p.DisplayName} {(p.IsRunning ? "Off" : "On")}");
                btn.Click += (s, e) =>
                {
                    DaemonIpcService.SendCommand(new DaemonIpcCommand
                    {
                        Command = "nearby_set_provider",
                        ProtocolId = capturedId,
                        Mode = nextMode.ToString()
                    });
                };
                _pnlProviderToggles.Controls.Add(btn);
            }
        }

        private void UpdateErrorBanner(List<NearbyProviderStatusDto> providers)
        {
            var errors = providers
                .Where(p => !string.IsNullOrWhiteSpace(p.LastError))
                .Select(p => $"{p.DisplayName}: {p.LastError}")
                .ToList();

            if (errors.Count == 0)
            {
                _pnlErrorBanner.Visible = false;
                return;
            }

            _lblErrorBanner.Text = "⚠  " + string.Join("   |   ", errors);
            _pnlErrorBanner.Visible = true;
        }

        private void RefreshPeersSection()
        {
            DisposeAndClearControls(_peersFlow);

            int cardW = Math.Max(460, this.ClientSize.Width - 68);
            var providers = _daemon.NearbyShareManager.GetProviderStatuses();
            var peers = _daemon.NearbyShareManager.GetAllPeers(_selectedProtocolKey);

            _lblDevicesHeader.Text = $"Nearby Devices ({peers.Count})";

            if (peers.Count == 0)
            {
                var selectedProvider = providers.FirstOrDefault(p =>
                    string.Equals(p.ProtocolId, _selectedProtocolKey, StringComparison.OrdinalIgnoreCase));

                bool isSelectedOff = selectedProvider != null && !selectedProvider.IsRunning;
                bool allOff = selectedProvider == null && providers.Count > 0 && providers.All(p => !p.IsRunning);

                var emptyCard = CreateBorderedCard(cardW);
                emptyCard.Padding = new Padding(18, 16, 18, 16);

                var stack = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    FlowDirection = FlowDirection.TopDown,
                    WrapContents = false,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink
                };

                if (isSelectedOff && selectedProvider != null)
                {
                    stack.Controls.Add(new Label
                    {
                        Text = $"{selectedProvider.DisplayName} is currently turned off.",
                        Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                        ForeColor = Color.FromArgb(40, 46, 56),
                        AutoSize = true,
                        Margin = new Padding(0, 0, 0, 4)
                    });
                    stack.Controls.Add(new Label
                    {
                        Text = "Turn it on to discover nearby devices and receive files over your local network.",
                        Font = new Font("Segoe UI", 8.5F),
                        ForeColor = Color.FromArgb(100, 116, 139),
                        AutoSize = true,
                        Margin = new Padding(0, 0, 0, 10)
                    });

                    var modeToStart = selectedProvider.SupportsVisibilityTimer
                        ? NearbyVisibilityMode.Everyone10Min
                        : NearbyVisibilityMode.AlwaysEveryone;
                    string pid = selectedProvider.ProtocolId;
                    var btnOn = CreateToolbarButton($"Turn On {selectedProvider.DisplayName}", isPrimary: true);
                    btnOn.Click += (s, e) =>
                    {
                        DaemonIpcService.SendCommand(new DaemonIpcCommand
                        {
                            Command = "nearby_set_provider",
                            ProtocolId = pid,
                            Mode = modeToStart.ToString()
                        });
                    };
                    stack.Controls.Add(btnOn);
                }
                else if (allOff)
                {
                    stack.Controls.Add(new Label
                    {
                        Text = "All nearby sharing protocols are turned off.",
                        Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                        ForeColor = Color.FromArgb(40, 46, 56),
                        AutoSize = true,
                        Margin = new Padding(0, 0, 0, 4)
                    });
                    stack.Controls.Add(new Label
                    {
                        Text = "Use the toggles above to enable LocalSend or Quick Share (zero background overhead while off).",
                        Font = new Font("Segoe UI", 8.5F),
                        ForeColor = Color.FromArgb(100, 116, 139),
                        AutoSize = true
                    });
                }
                else
                {
                    stack.Controls.Add(new Label
                    {
                        Text = "Scanning local network for nearby devices...",
                        Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                        ForeColor = Color.FromArgb(40, 46, 56),
                        AutoSize = true,
                        Margin = new Padding(0, 0, 0, 4)
                    });
                    stack.Controls.Add(new Label
                    {
                        Text = "Tip: Open the receiver app on your phone (for Android Quick Share, open Quick Share → Receive). Make sure your Windows network profile is set to Private so Firewall allows LAN discovery.",
                        Font = new Font("Segoe UI", 8.5F),
                        ForeColor = Color.FromArgb(100, 116, 139),
                        AutoSize = true,
                        MaximumSize = new Size(Math.Max(380, cardW - 40), 0)
                    });
                }

                emptyCard.Controls.Add(stack);
                _peersFlow.Controls.Add(emptyCard);
                return;
            }

            foreach (var peer in peers)
            {
                _peersFlow.Controls.Add(BuildPeerCard(peer, cardW));
            }
        }

        private Panel BuildPeerCard(NearbyPeerDto peer, int width)
        {
            var card = CreateBorderedCard(width);
            card.Height = 68;
            card.Padding = new Padding(14, 10, 14, 10);

            var lblIcon = new Label
            {
                Text = DeviceIconHelper.GetDeviceIcon(peer.DeviceType),
                Font = new Font("Segoe UI Emoji", 18F),
                AutoSize = true,
                Location = new Point(14, 16)
            };

            var lblName = new Label
            {
                Text = string.IsNullOrWhiteSpace(peer.DisplayName) ? peer.IpAddress : peer.DisplayName,
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = Color.FromArgb(20, 24, 31),
                AutoSize = true,
                Location = new Point(62, 13)
            };

            string badgeText = GetProtocolDisplayName(peer.ProtocolId);
            var lblBadge = new Label
            {
                Text = badgeText,
                Font = new Font("Segoe UI", 7.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(0, 102, 204),
                BackColor = Color.FromArgb(235, 244, 255),
                Padding = new Padding(6, 2, 6, 2),
                AutoSize = true,
                Location = new Point(Math.Min(width - 260, lblName.Right + 10), 15)
            };
            lblName.SizeChanged += (s, e) => lblBadge.Left = lblName.Right + 10;

            string modelPart = string.IsNullOrWhiteSpace(peer.Model) ? "" : $"  •  {peer.Model}";
            var lblSub = new Label
            {
                Text = $"{peer.IpAddress}:{peer.Port}{modelPart}",
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = Color.FromArgb(100, 116, 139),
                AutoSize = true,
                Location = new Point(62, 37)
            };

            var actions = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Padding = new Padding(0, 8, 0, 0)
            };

            var btnText = CreateSmallButton("Text");
            btnText.Click += (s, e) => PromptAndSendText(peer);

            var btnSend = CreateToolbarButton("Send", isPrimary: true);
            btnSend.Margin = new Padding(6, 0, 0, 0);
            btnSend.Click += (s, e) =>
            {
                if (_stagedPaths.Count > 0)
                {
                    var toSend = _stagedPaths.ToList();
                    DaemonIpcService.SendCommand(new DaemonIpcCommand
                    {
                        Command = "nearby_send_files",
                        ProtocolId = peer.ProtocolId,
                        ExtraId = peer.PeerId,
                        FilePaths = toSend
                    });
                    ClearStagedPaths();
                }
                else
                {
                    using var ofd = new OpenFileDialog
                    {
                        Title = $"Select files to send to {peer.DisplayName}",
                        Multiselect = true
                    };
                    if (ofd.ShowDialog(this.FindForm()) == DialogResult.OK && ofd.FileNames.Length > 0)
                    {
                        DaemonIpcService.SendCommand(new DaemonIpcCommand
                        {
                            Command = "nearby_send_files",
                            ProtocolId = peer.ProtocolId,
                            ExtraId = peer.PeerId,
                            FilePaths = ofd.FileNames.ToList()
                        });
                    }
                }
            };

            actions.Controls.Add(btnText);
            actions.Controls.Add(btnSend);

            card.Controls.Add(actions);
            card.Controls.Add(lblIcon);
            card.Controls.Add(lblName);
            card.Controls.Add(lblBadge);
            card.Controls.Add(lblSub);
            return card;
        }

        private void RefreshTransfersSection()
        {
            DisposeAndClearControls(_transfersFlow);

            int cardW = Math.Max(460, this.ClientSize.Width - 68);
            var transfers = _daemon.NearbyShareManager.GetTransfers().Take(15).ToList();
            _lblTransfersHeader.Text = transfers.Count > 0 ? $"Active & Recent Transfers ({transfers.Count})" : "Active & Recent Transfers";

            if (transfers.Count == 0)
            {
                var empty = new Label
                {
                    Text = "No recent transfers yet. Drag and drop files or folders anywhere here to stage them.",
                    Font = new Font("Segoe UI", 8.5F, FontStyle.Italic),
                    ForeColor = Color.FromArgb(120, 128, 138),
                    AutoSize = true,
                    Margin = new Padding(0, 2, 0, 0)
                };
                _transfersFlow.Controls.Add(empty);
                return;
            }

            foreach (var tx in transfers)
            {
                _transfersFlow.Controls.Add(BuildTransferCard(tx, cardW));
            }
        }

        private Panel BuildTransferCard(NearbyTransferDto tx, int width)
        {
            var card = CreateBorderedCard(width);
            card.Padding = new Padding(14, 10, 14, 10);

            var stack = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink
            };

            var header = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Margin = new Padding(0, 0, 0, 3)
            };

            string dirPrefix = tx.Direction == NearbyTransferDirection.Send ? "↑ Sending to" : "↓ Receiving from";
            header.Controls.Add(new Label
            {
                Text = $"{dirPrefix} {tx.PeerName}",
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(25, 30, 38),
                AutoSize = true,
                Margin = new Padding(0, 0, 8, 0)
            });

            var (badgeBg, badgeFg, badgeText) = GetStatusStyle(tx.Status, tx.RequiresPinInput);
            header.Controls.Add(new Label
            {
                Text = $"{GetProtocolDisplayName(tx.ProtocolId)} • {badgeText}",
                Font = new Font("Segoe UI", 7.5F, FontStyle.Bold),
                BackColor = badgeBg,
                ForeColor = badgeFg,
                Padding = new Padding(6, 2, 6, 2),
                AutoSize = true
            });

            string summary = !string.IsNullOrWhiteSpace(tx.TextPreview) && tx.FileNames.Count <= 1
                ? $"Text: {tx.TextPreview}"
                : string.Join(", ", tx.FileNames.Take(3)) + (tx.FileNames.Count > 3 ? $" (+{tx.FileNames.Count - 3})" : "");

            stack.Controls.Add(header);
            stack.Controls.Add(new Label
            {
                Text = summary,
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = Color.FromArgb(80, 90, 102),
                AutoSize = true,
                MaximumSize = new Size(Math.Max(360, width - 40), 0),
                Margin = new Padding(0, 0, 0, 4)
            });

            if (tx.Status == NearbyTransferStatus.Transferring)
            {
                int pct = tx.TotalBytes > 0 ? (int)Math.Clamp(tx.TransferredBytes * 100.0 / tx.TotalBytes, 0, 100) : 0;
                var pb = new ProgressBar
                {
                    Width = Math.Max(220, width - 40),
                    Height = 14,
                    Minimum = 0,
                    Maximum = 100,
                    Value = pct,
                    Margin = new Padding(0, 2, 0, 3)
                };
                string speedStr = tx.SpeedBytesPerSec > 0 ? $"  •  {FormatSize((long)tx.SpeedBytesPerSec)}/s" : "";
                stack.Controls.Add(pb);
                stack.Controls.Add(new Label
                {
                    Text = $"{FormatSize(tx.TransferredBytes)} / {FormatSize(tx.TotalBytes)} ({pct}%){speedStr}",
                    Font = new Font("Segoe UI", 8F),
                    ForeColor = Color.FromArgb(100, 116, 139),
                    AutoSize = true,
                    Margin = new Padding(0, 0, 0, 4)
                });
            }

            if (!string.IsNullOrWhiteSpace(tx.ErrorMessage) &&
                tx.Status is NearbyTransferStatus.Failed or NearbyTransferStatus.PendingApproval)
            {
                stack.Controls.Add(new Label
                {
                    Text = tx.ErrorMessage,
                    Font = new Font("Segoe UI", 8.25F),
                    ForeColor = tx.Status == NearbyTransferStatus.Failed ? Color.FromArgb(185, 28, 28) : Color.FromArgb(146, 64, 14),
                    AutoSize = true,
                    Margin = new Padding(0, 0, 0, 4)
                });
            }

            var btnRow = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0, 2, 0, 0)
            };

            if (tx.Status == NearbyTransferStatus.PendingApproval)
            {
                var captured = tx.Clone();
                var btnRespond = CreateSmallButton(tx.RequiresPinInput ? "Enter PIN..." : "Respond...");
                btnRespond.Click += (s, e) =>
                {
                    using var dlg = new NearbyTransferRequestDialog(captured);
                    dlg.ShowDialog(this.FindForm());
                };
                btnRow.Controls.Add(btnRespond);
            }

            if (tx.Status is NearbyTransferStatus.Transferring or NearbyTransferStatus.PendingApproval)
            {
                string txId = tx.TransferId;
                var btnCancel = CreateSmallButton("Cancel");
                btnCancel.ForeColor = Color.FromArgb(185, 28, 28);
                btnCancel.Click += (s, e) =>
                {
                    DaemonIpcService.SendCommand(new DaemonIpcCommand
                    {
                        Command = "nearby_cancel_transfer",
                        ExtraId = txId
                    });
                };
                btnRow.Controls.Add(btnCancel);
            }

            if (tx.Status == NearbyTransferStatus.Completed &&
                tx.Direction == NearbyTransferDirection.Receive &&
                !string.IsNullOrWhiteSpace(tx.SavedFolderPath) &&
                Directory.Exists(tx.SavedFolderPath))
            {
                string folder = tx.SavedFolderPath;
                var btnOpen = CreateSmallButton("Open Folder");
                btnOpen.Click += (s, e) =>
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", folder) { UseShellExecute = true });
                    }
                    catch { }
                };
                btnRow.Controls.Add(btnOpen);
            }

            if (tx.Status == NearbyTransferStatus.Completed && !string.IsNullOrWhiteSpace(tx.TextPreview))
            {
                string text = tx.TextPreview;
                var btnCopy = CreateSmallButton("Copy Text");
                btnCopy.Click += (s, e) =>
                {
                    try { Clipboard.SetText(text); } catch { }
                };
                btnRow.Controls.Add(btnCopy);
            }

            if (btnRow.Controls.Count > 0)
            {
                stack.Controls.Add(btnRow);
            }

            card.Controls.Add(stack);
            return card;
        }

        private void RebuildStagedDrawer()
        {
            DisposeAndClearControls(_stagedChipsFlow);

            if (_stagedPaths.Count == 0)
            {
                _stagedDrawer.Visible = false;
                return;
            }

            int fileCount = 0;
            int folderCount = 0;
            long totalFileBytes = 0;

            foreach (string path in _stagedPaths)
            {
                bool isDir = Directory.Exists(path);
                long fileSize = 0;
                if (isDir)
                {
                    folderCount++;
                }
                else
                {
                    fileCount++;
                    try { fileSize = new FileInfo(path).Length; } catch { }
                    totalFileBytes += fileSize;
                }

                string displayName = isDir
                    ? Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                    : Path.GetFileName(path);
                if (string.IsNullOrEmpty(displayName)) displayName = path;

                var chip = new Panel
                {
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Color.White,
                    Padding = new Padding(8, 4, 4, 4),
                    Margin = new Padding(0, 0, 8, 6)
                };
                chip.Paint += (s, e) =>
                {
                    using var pen = new Pen(Color.FromArgb(191, 219, 254), 1);
                    e.Graphics.DrawRectangle(pen, 0, 0, chip.Width - 1, chip.Height - 1);
                };

                var chipRow = new FlowLayoutPanel
                {
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = false,
                    Margin = new Padding(0)
                };

                string sizePart = isDir ? "folder" : FormatSize(fileSize);
                var lblChip = new Label
                {
                    Text = $"{(isDir ? "📂" : "📄")} {displayName} ({sizePart})",
                    Font = new Font("Segoe UI", 8.5F),
                    ForeColor = Color.FromArgb(30, 41, 59),
                    AutoSize = true,
                    Margin = new Padding(0, 2, 6, 0)
                };
                _toolTip.SetToolTip(lblChip, path);

                string capturedPath = path;
                var btnRemove = new Button
                {
                    Text = "×",
                    Size = new Size(22, 22),
                    FlatStyle = FlatStyle.Flat,
                    BackColor = Color.Transparent,
                    ForeColor = Color.FromArgb(100, 116, 139),
                    Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                    Margin = new Padding(0),
                    Padding = new Padding(0),
                    Cursor = Cursors.Hand
                };
                btnRemove.FlatAppearance.BorderSize = 0;
                btnRemove.Click += (s, e) => RemoveStagedPath(capturedPath);

                chipRow.Controls.Add(lblChip);
                chipRow.Controls.Add(btnRemove);
                chip.Controls.Add(chipRow);
                _stagedChipsFlow.Controls.Add(chip);
            }

            if (folderCount == 0)
            {
                _lblStagedSummary.Text = $"{fileCount} {(fileCount == 1 ? "file" : "files")} selected ({FormatSize(totalFileBytes)})";
            }
            else if (fileCount == 0)
            {
                _lblStagedSummary.Text = $"{folderCount} {(folderCount == 1 ? "folder" : "folders")} selected";
            }
            else
            {
                _lblStagedSummary.Text = $"{_stagedPaths.Count} items selected ({fileCount} {(fileCount == 1 ? "file" : "files")}, {folderCount} {(folderCount == 1 ? "folder" : "folders")})";
            }

            _stagedDrawer.Visible = true;
        }

        private void PromptAddFiles()
        {
            using var ofd = new OpenFileDialog
            {
                Title = "Select files to stage for Nearby Share",
                Multiselect = true
            };
            if (ofd.ShowDialog(this.FindForm()) == DialogResult.OK && ofd.FileNames.Length > 0)
            {
                StagePaths(ofd.FileNames);
            }
        }

        private void PromptAddFolder()
        {
            using var fbd = new FolderBrowserDialog
            {
                Description = "Select a folder to stage for Nearby Share"
            };
            if (fbd.ShowDialog(this.FindForm()) == DialogResult.OK && !string.IsNullOrWhiteSpace(fbd.SelectedPath))
            {
                StagePaths(new[] { fbd.SelectedPath });
            }
        }

        private void PromptSendTextToAnyPeer()
        {
            var peers = _daemon.NearbyShareManager.GetAllPeers(_selectedProtocolKey);
            if (peers.Count == 0)
            {
                MessageBox.Show(this.FindForm(), "No nearby devices are currently discovered. Turn on a protocol and refresh first.", "Nearby Share", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (peers.Count == 1)
            {
                PromptAndSendText(peers[0]);
                return;
            }

            using var dlg = new Form
            {
                Text = "Send Text / Link",
                ClientSize = new Size(420, 220),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MaximizeBox = false,
                MinimizeBox = false,
                BackColor = Color.FromArgb(248, 249, 250),
                Font = new Font("Segoe UI", 9F)
            };

            var cmbPeer = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(16, 34), Width = 388 };
            foreach (var p in peers) cmbPeer.Items.Add(new ProtocolOption(p.PeerId, $"{p.DisplayName} ({GetProtocolDisplayName(p.ProtocolId)})"));
            cmbPeer.SelectedIndex = 0;

            var txt = new TextBox { Location = new Point(16, 84), Size = new Size(388, 76), Multiline = true, ScrollBars = ScrollBars.Vertical };
            var btnSend = new Button { Text = "Send", Location = new Point(314, 172), Size = new Size(90, 32), DialogResult = DialogResult.OK };
            var btnCancel = new Button { Text = "Cancel", Location = new Point(216, 172), Size = new Size(90, 32), DialogResult = DialogResult.Cancel };

            dlg.Controls.Add(new Label { Text = "Recipient:", Location = new Point(16, 14), AutoSize = true });
            dlg.Controls.Add(cmbPeer);
            dlg.Controls.Add(new Label { Text = "Text or URL:", Location = new Point(16, 64), AutoSize = true });
            dlg.Controls.Add(txt);
            dlg.Controls.Add(btnCancel);
            dlg.Controls.Add(btnSend);
            dlg.AcceptButton = btnSend;
            dlg.CancelButton = btnCancel;

            if (dlg.ShowDialog(this.FindForm()) == DialogResult.OK && !string.IsNullOrWhiteSpace(txt.Text))
            {
                var target = peers[Math.Max(0, cmbPeer.SelectedIndex)];
                DaemonIpcService.SendCommand(new DaemonIpcCommand
                {
                    Command = "nearby_send_text",
                    ProtocolId = target.ProtocolId,
                    ExtraId = target.PeerId,
                    Text = txt.Text
                });
            }
        }

        private void PromptAndSendText(NearbyPeerDto peer)
        {
            using var dlg = new Form
            {
                Text = $"Send Text to {peer.DisplayName}",
                ClientSize = new Size(420, 175),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MaximizeBox = false,
                MinimizeBox = false,
                BackColor = Color.FromArgb(248, 249, 250),
                Font = new Font("Segoe UI", 9F)
            };

            var txt = new TextBox { Location = new Point(16, 36), Size = new Size(388, 78), Multiline = true, ScrollBars = ScrollBars.Vertical };
            var btnSend = new Button { Text = "Send", Location = new Point(314, 126), Size = new Size(90, 32), DialogResult = DialogResult.OK };
            var btnCancel = new Button { Text = "Cancel", Location = new Point(216, 126), Size = new Size(90, 32), DialogResult = DialogResult.Cancel };

            dlg.Controls.Add(new Label { Text = "Text or URL to share:", Location = new Point(16, 14), AutoSize = true });
            dlg.Controls.Add(txt);
            dlg.Controls.Add(btnCancel);
            dlg.Controls.Add(btnSend);
            dlg.AcceptButton = btnSend;
            dlg.CancelButton = btnCancel;

            if (dlg.ShowDialog(this.FindForm()) == DialogResult.OK && !string.IsNullOrWhiteSpace(txt.Text))
            {
                DaemonIpcService.SendCommand(new DaemonIpcCommand
                {
                    Command = "nearby_send_text",
                    ProtocolId = peer.ProtocolId,
                    ExtraId = peer.PeerId,
                    Text = txt.Text
                });
            }
        }

        private static Panel CreateBorderedCard(int width)
        {
            var card = new Panel
            {
                Width = width,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.White,
                Margin = new Padding(0, 0, 0, 10)
            };
            card.Paint += (s, e) =>
            {
                using var pen = new Pen(Color.FromArgb(222, 226, 230), 1);
                e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
            };
            return card;
        }

        private static Button CreateToolbarButton(string text, bool isPrimary)
        {
            var btn = new Button
            {
                Text = text,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(0, 32),
                Padding = new Padding(12, 4, 12, 4),
                Margin = new Padding(0, 0, 8, 4),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9F, isPrimary ? FontStyle.Bold : FontStyle.Regular),
                BackColor = isPrimary ? Color.FromArgb(0, 120, 215) : Color.FromArgb(245, 247, 250),
                ForeColor = isPrimary ? Color.White : Color.FromArgb(40, 46, 56),
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = isPrimary ? 0 : 1;
            if (!isPrimary) btn.FlatAppearance.BorderColor = Color.FromArgb(215, 222, 230);
            return btn;
        }

        private static Button CreateTogglePill(string text, bool isOn)
        {
            var btn = new Button
            {
                Text = text,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(0, 28),
                Padding = new Padding(10, 2, 10, 2),
                Margin = new Padding(0, 0, 8, 4),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                BackColor = isOn ? Color.FromArgb(220, 252, 231) : Color.FromArgb(241, 245, 249),
                ForeColor = isOn ? Color.FromArgb(21, 128, 61) : Color.FromArgb(71, 85, 105),
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.BorderColor = isOn ? Color.FromArgb(134, 239, 172) : Color.FromArgb(203, 213, 225);
            return btn;
        }

        private static Button CreateSmallButton(string text)
        {
            var btn = new Button
            {
                Text = text,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(0, 28),
                Padding = new Padding(10, 2, 10, 2),
                Margin = new Padding(0, 0, 6, 0),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 8.5F),
                BackColor = Color.White,
                ForeColor = Color.FromArgb(40, 46, 56),
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.BorderColor = Color.FromArgb(209, 213, 219);
            return btn;
        }

        private static void DisposeAndClearControls(Control container)
        {
            while (container.Controls.Count > 0)
            {
                var child = container.Controls[0];
                container.Controls.RemoveAt(0);
                child.Dispose();
            }
        }

        private static (Color Bg, Color Fg, string Text) GetStatusStyle(NearbyTransferStatus status, bool requiresPin)
        {
            if (status == NearbyTransferStatus.PendingApproval && requiresPin)
            {
                return (Color.FromArgb(254, 243, 199), Color.FromArgb(146, 64, 14), "PIN Required");
            }

            return status switch
            {
                NearbyTransferStatus.PendingApproval => (Color.FromArgb(254, 243, 199), Color.FromArgb(146, 64, 14), "Pending Approval"),
                NearbyTransferStatus.Transferring => (Color.FromArgb(219, 234, 254), Color.FromArgb(29, 78, 216), "Transferring"),
                NearbyTransferStatus.Completed => (Color.FromArgb(220, 252, 231), Color.FromArgb(21, 128, 61), "Completed"),
                NearbyTransferStatus.Declined => (Color.FromArgb(254, 226, 226), Color.FromArgb(185, 28, 28), "Declined"),
                NearbyTransferStatus.Cancelled => (Color.FromArgb(241, 245, 249), Color.FromArgb(71, 85, 105), "Cancelled"),
                NearbyTransferStatus.Failed => (Color.FromArgb(254, 226, 226), Color.FromArgb(185, 28, 28), "Failed"),
                _ => (Color.FromArgb(241, 245, 249), Color.FromArgb(71, 85, 105), status.ToString())
            };
        }

        private static string GetProtocolDisplayName(string protocolId)
        {
            return (protocolId ?? string.Empty).ToLowerInvariant() switch
            {
                "quickshare" => "Quick Share",
                "localsend" => "LocalSend",
                _ => string.IsNullOrWhiteSpace(protocolId) ? "Nearby" : protocolId
            };
        }

        private static string FormatRemainingCountdown(long? expiresAtUnixMs)
        {
            if (!expiresAtUnixMs.HasValue) return string.Empty;
            var rem = DateTimeOffset.FromUnixTimeMilliseconds(expiresAtUnixMs.Value) - DateTimeOffset.UtcNow;
            if (rem <= TimeSpan.Zero) return "0:00";
            return $"{(int)rem.TotalMinutes}:{rem.Seconds:00}";
        }

        private static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.1} GB";
            if (bytes >= 1024L * 1024) return $"{bytes / (1024.0 * 1024.0):0.1} MB";
            if (bytes >= 1024L) return $"{bytes / 1024.0:0.1} KB";
            return $"{Math.Max(0, bytes)} B";
        }

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing)
                {
                    EventBus.Unsubscribe<NearbyShareUpdatedEvent>(OnNearbyShareUpdated);
                    _countdownTimer.Stop();
                    _countdownTimer.Dispose();
                    _toolTip.Dispose();
                }
            }
            base.Dispose(disposing);
        }
    }
}
