using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using KerkenezConnect.Services.Rclone;
using KerkenezConnect.UI.Dialogs;

namespace KerkenezConnect.UI.Tabs
{
    public sealed class RcloneView : UserControl
    {
        private sealed class BufferedPanel : Panel
        {
            public BufferedPanel()
            {
                DoubleBuffered = true;
                ResizeRedraw = true;
            }
        }

        private sealed class BufferedFlowLayoutPanel : FlowLayoutPanel
        {
            public BufferedFlowLayoutPanel()
            {
                DoubleBuffered = true;
                ResizeRedraw = true;
            }
        }

        private sealed class PeerComboItem
        {
            public RclonePeerDto Peer { get; }
            public PeerComboItem(RclonePeerDto peer) => Peer = peer;
            public override string ToString() => Peer.IsOnline ? $"{Peer.DeviceName} (Online)" : Peer.DeviceName;
        }

        private sealed class ShareComboItem
        {
            public RcloneShareSummaryDto Share { get; }
            public ShareComboItem(RcloneShareSummaryDto share) => Share = share;
            public override string ToString() => $"{Share.Name} ({Share.AccessMode})";
        }

        private readonly ConnectDaemonService _daemon;
        private readonly Action<DaemonIpcCommand> _sendCommand;
        private readonly Func<RcloneRpcRequest, Task<RcloneRpcResponse?>> _sendRpc;
        private readonly ToolTip _toolTip = new() { InitialDelay = 250, AutoPopDelay = 8000, ReshowDelay = 100, ShowAlways = true };

        // Top bar
        private Button _btnScan = null!;
        private Button _btnPair = null!;
        private Button _btnEngineMenu = null!;
        private ContextMenuStrip _engineMenu = null!;
        private ToolStripMenuItem _mnuVersion = null!;

        // Onboarding overlay (shown when rclone-kc.exe is not installed)
        private BufferedPanel _pnlInstallOverlay = null!;
        private BufferedPanel _onboardingCard = null!;
        private Label _lblOnboardingDesc = null!;
        private ProgressBar _progressInstall = null!;
        private Label _lblInstallStage = null!;
        private Label _lblInstallError = null!;
        private Button _btnInstallEngine = null!;

        // Segmented pill sub-nav bar
        private BufferedPanel _pnlNavBar = null!;
        private Button _btnNavOverview = null!;
        private Button _btnNavBrowse = null!;
        private Button _btnNavAdvanced = null!;
        private BufferedPanel _pnlContentHost = null!;
        private string _activeSection = "overview";

        // Section 1: Overview (User-friendly hub)
        private BufferedFlowLayoutPanel _pnlOverview = null!;
        private BufferedPanel _pnlLiveBanner = null!;
        private Label _lblLiveBannerTitle = null!;
        private Label _lblLiveBannerSubtitle = null!;
        private BufferedFlowLayoutPanel _pnlLiveBannerActions = null!;
        private BufferedPanel _pnlQuickActions = null!;
        private Label _lblQuickActionsSub = null!;
        private BufferedFlowLayoutPanel _pnlQuickActionsBtns = null!;
        private BufferedPanel _pnlErrorBanner = null!;
        private Label _lblSharePathError = null!;
        private Label _lblOverviewPeersHeader = null!;
        private BufferedFlowLayoutPanel _pnlOverviewPeers = null!;
        private Label _lblEmptyPeersHint = null!;
        private Label _lblOverviewSharesHeader = null!;
        private BufferedFlowLayoutPanel _pnlOverviewShares = null!;

        // Section 2: Browse & Sync (Full-width explorer)
        private BufferedPanel _pnlBrowse = null!;
        private ComboBox _cmbBrowsePeer = null!;
        private ComboBox _cmbRemoteShares = null!;
        private TextBox _txtRemotePath = null!;
        private TextBox _txtBrowserFilter = null!;
        private ListView _listRemoteEntries = null!;
        private Label _lblBrowseEmpty = null!;
        private Label _lblVerifyResult = null!;
        private CheckBox _chkExcludeDevBrowse = null!;
        private CheckBox _chkExcludeWinBrowse = null!;
        private List<RcloneRemoteEntryDto> _lastBrowseEntries = new();

        // Section 3: Advanced & Presets (Power users)
        private BufferedFlowLayoutPanel _pnlAdvanced = null!;
        private BufferedPanel _pnlAdvShareCard = null!;
        private BufferedPanel _pnlAdvBwCard = null!;
        private TextBox _txtNewSharePath = null!;
        private TextBox _txtNewShareName = null!;
        private ComboBox _cmbNewShareMode = null!;
        private CheckBox _chkDisableZip = null!;
        private TextBox _txtWebPin = null!;
        private ComboBox _cmbWebExpiry = null!;
        private ComboBox _cmbBwLimit = null!;
        private CheckBox _chkExcludeDev = null!;
        private CheckBox _chkExcludeWin = null!;
        private BufferedFlowLayoutPanel _pnlAdvSessions = null!;
        private BufferedFlowLayoutPanel _pnlAdvTransfers = null!;
        private BufferedFlowLayoutPanel _pnlAdvPresets = null!;

        private bool _sharePathErrorActive;
        private bool _emptyPeersActive;
        private bool _liveBannerActive;
        private int _configuredSharesCount;
        private int _overviewPeerCardCount;
        private int _overviewShareCardCount;
        private bool _updatingBwCombo;
        private bool _updatingPeerCombo;
        private bool _disposed;

        // Palette constants matching QuickShareView / SecondDisplayView
        private static readonly Color CanvasBg = Color.FromArgb(248, 249, 250);
        private static readonly Color CardBorder = Color.FromArgb(222, 226, 230);
        private static readonly Color SubtleBorder = Color.FromArgb(203, 213, 225);
        private static readonly Color AccentBlue = Color.FromArgb(0, 120, 215);
        private static readonly Color AccentBlueDark = Color.FromArgb(30, 64, 175);
        private static readonly Color AccentBlueSoft = Color.FromArgb(239, 246, 255);
        private static readonly Color AccentBlueBorder = Color.FromArgb(191, 219, 254);
        private static readonly Color SuccessGreen = Color.FromArgb(21, 128, 61);
        private static readonly Color SuccessGreenSoft = Color.FromArgb(220, 252, 231);
        private static readonly Color DangerRed = Color.FromArgb(185, 28, 28);
        private static readonly Color DangerRedSoft = Color.FromArgb(254, 242, 242);
        private static readonly Color DangerRedBorder = Color.FromArgb(254, 202, 202);
        private static readonly Color TextDark = Color.FromArgb(25, 28, 34);
        private static readonly Color TextBody = Color.FromArgb(71, 85, 105);
        private static readonly Color TextMuted = Color.FromArgb(100, 116, 139);
        private static readonly Color PillInactiveBg = Color.FromArgb(241, 245, 249);

        // Internal test accessors
        internal bool IsOnboardingVisible => _pnlInstallOverlay.Visible;
        internal string OnboardingDescriptionText => _lblOnboardingDesc.Text;
        internal string EmptyPeersHintText => _emptyPeersActive ? _lblEmptyPeersHint.Text : string.Empty;
        internal string SharePathErrorText => _sharePathErrorActive ? _lblSharePathError.Text : string.Empty;
        internal int ConfiguredSharesCount => _configuredSharesCount;
        internal bool CanExecuteSyncWithoutPreview => false;
        internal string ActiveSectionKey => _activeSection;
        internal bool IsLiveActivityBannerVisible => _liveBannerActive;
        internal int OverviewPeerCardCount => _overviewPeerCardCount;
        internal int OverviewShareCardCount => _overviewShareCardCount;
        internal string OverviewPeersHeaderText => _lblOverviewPeersHeader.Text;
        internal string NavBrowseButtonText => _btnNavBrowse.Text;

        public RcloneView(
            ConnectDaemonService daemon,
            Action<DaemonIpcCommand>? sendCommand = null,
            Func<RcloneRpcRequest, Task<RcloneRpcResponse?>>? sendRpc = null)
        {
            _daemon = daemon;
            _sendCommand = sendCommand ?? DaemonIpcService.SendCommand;
            _sendRpc = sendRpc ?? (req => DaemonIpcService.SendRcloneRpcAsync(req));

            InitializeComponent();
            EventBus.Subscribe<RcloneStateUpdatedEvent>(OnRcloneStateUpdated);
            SelectSection("overview");
            RefreshView();
        }

        private float DpiScale => (this.DeviceDpi > 0 ? this.DeviceDpi : 96f) / 96f;

        private void InitializeComponent()
        {
            float scale = DpiScale;

            this.Dock = DockStyle.Fill;
            this.BackColor = CanvasBg;
            this.Font = new Font("Segoe UI", 9F);

            // 1. Top Header Bar
            var topBar = new BufferedPanel
            {
                Dock = DockStyle.Top,
                Height = (int)(66 * scale),
                Padding = new Padding((int)(20 * scale), (int)(10 * scale), (int)(20 * scale), (int)(10 * scale)),
                BackColor = Color.White
            };
            topBar.Paint += (s, e) =>
            {
                using var p = new Pen(CardBorder, 1);
                e.Graphics.DrawLine(p, 0, topBar.Height - 1, topBar.Width, topBar.Height - 1);
            };

            var lblTitle = new Label
            {
                Text = "LAN Share",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 12F, FontStyle.Bold),
                ForeColor = TextDark,
                AutoSize = true,
                Location = new Point((int)(20 * scale), (int)(10 * scale))
            };
            var lblSubtitle = new Label
            {
                Text = "Share folders privately with your Windows PCs or via temporary LAN links",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = TextMuted,
                AutoSize = true,
                Location = new Point((int)(20 * scale), (int)(36 * scale))
            };

            var rightActions = new BufferedFlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.White,
                Margin = Padding.Empty
            };

            _engineMenu = new ContextMenuStrip();
            _mnuVersion = new ToolStripMenuItem("Engine: Not installed") { Enabled = false };
            var mnuCheckUpdates = new ToolStripMenuItem("Check for Engine Updates");
            mnuCheckUpdates.Click += (s, e) => _sendCommand(new DaemonIpcCommand { Command = "rclone_check_updates" });
            var mnuClearBackups = new ToolStripMenuItem("Clear Safe Trash Backups");
            mnuClearBackups.Click += (s, e) => _sendCommand(new DaemonIpcCommand { Command = "rclone_clear_backups" });
            var mnuUninstall = new ToolStripMenuItem("Uninstall Engine");
            mnuUninstall.Click += (s, e) =>
            {
                var confirm = MessageBox.Show(this,
                    "Stop all active shares and remove %LocalAppData%\\Programs\\Kerkenez\\connect\\rclone\\?",
                    "Uninstall Rclone Engine",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (confirm == DialogResult.Yes)
                {
                    _sendCommand(new DaemonIpcCommand { Command = "rclone_uninstall_engine" });
                }
            };
            _engineMenu.Items.AddRange(new ToolStripItem[] { _mnuVersion, new ToolStripSeparator(), mnuCheckUpdates, mnuClearBackups, new ToolStripSeparator(), mnuUninstall });

            _btnEngineMenu = CreatePillActionButton("Engine: Not installed ▾", PillInactiveBg, SubtleBorder, TextBody, scale);
            _btnEngineMenu.Margin = new Padding(0, (int)(12 * scale), (int)(8 * scale), 0);
            _btnEngineMenu.Click += (s, e) => _engineMenu.Show(_btnEngineMenu, new Point(0, _btnEngineMenu.Height));
            _toolTip.SetToolTip(_btnEngineMenu, "Check engine version, updates, Safe Trash backups, or uninstall");

            _btnPair = CreatePillActionButton("Pair PC", Color.White, SubtleBorder, TextDark, scale);
            _btnPair.Margin = new Padding(0, (int)(12 * scale), (int)(8 * scale), 0);
            _btnPair.Click += (s, e) => OpenPairDialog();

            _btnScan = CreatePillActionButton("Scan", AccentBlue, AccentBlue, Color.White, scale, isBold: true);
            _btnScan.Margin = new Padding(0, (int)(12 * scale), 0, 0);
            _btnScan.Click += (s, e) => _sendCommand(new DaemonIpcCommand { Command = "rclone_scan" });

            rightActions.Controls.AddRange(new Control[] { _btnEngineMenu, _btnPair, _btnScan });
            topBar.Controls.Add(rightActions);
            topBar.Controls.Add(lblTitle);
            topBar.Controls.Add(lblSubtitle);

            // 2. Modern Segmented Pill Sub-Nav Bar (visible when installed)
            _pnlNavBar = new BufferedPanel
            {
                Dock = DockStyle.Top,
                Height = (int)(48 * scale),
                BackColor = Color.White,
                Padding = new Padding((int)(20 * scale), (int)(8 * scale), (int)(20 * scale), (int)(8 * scale))
            };
            _pnlNavBar.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(226, 232, 240), 1);
                e.Graphics.DrawLine(p, 0, _pnlNavBar.Height - 1, _pnlNavBar.Width, _pnlNavBar.Height - 1);
            };

            var navFlow = new BufferedFlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = Color.White,
                Margin = Padding.Empty
            };

            _btnNavOverview = CreateNavPillButton("Overview", "overview", scale);
            _btnNavBrowse = CreateNavPillButton("Browse & Sync", "browse", scale);
            _btnNavAdvanced = CreateNavPillButton("Advanced & Presets", "advanced", scale);

            navFlow.Controls.AddRange(new Control[] { _btnNavOverview, _btnNavBrowse, _btnNavAdvanced });
            _pnlNavBar.Controls.Add(navFlow);

            // 3. Content Host (Onboarding Overlay OR Active Section Panel)
            _pnlContentHost = new BufferedPanel
            {
                Dock = DockStyle.Fill,
                BackColor = CanvasBg
            };

            BuildOnboardingOverlay(scale);
            BuildOverviewSection(scale);
            BuildBrowseSection(scale);
            BuildAdvancedSection(scale);

            _pnlContentHost.Controls.Add(_pnlOverview);
            _pnlContentHost.Controls.Add(_pnlBrowse);
            _pnlContentHost.Controls.Add(_pnlAdvanced);
            _pnlContentHost.Controls.Add(_pnlInstallOverlay);

            this.Controls.Add(_pnlContentHost);
            this.Controls.Add(_pnlNavBar);
            this.Controls.Add(topBar);

            this.SizeChanged += (s, e) => UpdateResponsiveWidths();
            _pnlOverview.SizeChanged += (s, e) => UpdateOverviewCardWidths();
            _pnlAdvanced.SizeChanged += (s, e) => UpdateAdvancedCardWidths();
        }

        private void BuildOnboardingOverlay(float scale)
        {
            _pnlInstallOverlay = new BufferedPanel
            {
                Dock = DockStyle.Fill,
                BackColor = CanvasBg,
                Padding = new Padding((int)(24 * scale))
            };

            _onboardingCard = CreateCardPanel(new Size((int)(640 * scale), (int)(292 * scale)));
            _onboardingCard.Padding = new Padding((int)(28 * scale), (int)(24 * scale), (int)(28 * scale), (int)(24 * scale));

            var lblBadge = new Label
            {
                Text = "OPTIONAL COMPONENT",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 7.5F, FontStyle.Bold),
                ForeColor = AccentBlueDark,
                BackColor = AccentBlueSoft,
                AutoSize = true,
                Padding = new Padding((int)(8 * scale), (int)(3 * scale), (int)(8 * scale), (int)(3 * scale)),
                Location = new Point((int)(28 * scale), (int)(22 * scale))
            };

            var lblHead = new Label
            {
                Text = "Set up LAN Share",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 15F, FontStyle.Bold),
                ForeColor = TextDark,
                AutoSize = true,
                Location = new Point((int)(28 * scale), (int)(50 * scale))
            };

            _lblOnboardingDesc = new Label
            {
                Text =
                    "LAN Share enables private Windows-to-Windows folder sharing and optional Read-Only browser links powered by the slim MIT KerkenezConnect-Rclone engine (~8.24 MB download, ~20.83 MB extracted).\n\n" +
                    "Isolated paths (never touches any global rclone install):\n" +
                    "• Engine: %LocalAppData%\\Programs\\Kerkenez\\connect\\rclone\\rclone-kc.exe\n" +
                    "• Data: %AppData%\\Kerkenez\\connect\\rclone\\",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 9.5F),
                ForeColor = TextBody,
                Location = new Point((int)(28 * scale), (int)(90 * scale)),
                Size = new Size((int)(584 * scale), (int)(114 * scale))
            };

            _btnInstallEngine = new Button
            {
                Text = "Install Rclone Engine",
                UseMnemonic = false,
                Location = new Point((int)(28 * scale), (int)(214 * scale)),
                Size = new Size((int)(216 * scale), (int)(40 * scale)),
                BackColor = AccentBlue,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            _btnInstallEngine.FlatAppearance.BorderSize = 0;
            _btnInstallEngine.Click += (s, e) => TriggerInstallEngine();

            _progressInstall = new ProgressBar
            {
                Location = new Point((int)(28 * scale), (int)(266 * scale)),
                Size = new Size((int)(350 * scale), (int)(16 * scale)),
                Minimum = 0,
                Maximum = 100,
                Visible = false
            };

            _lblInstallStage = new Label
            {
                UseMnemonic = false,
                Location = new Point((int)(390 * scale), (int)(264 * scale)),
                Size = new Size((int)(222 * scale), (int)(20 * scale)),
                ForeColor = TextMuted,
                Visible = false
            };

            _lblInstallError = new Label
            {
                UseMnemonic = false,
                Location = new Point((int)(28 * scale), (int)(288 * scale)),
                Size = new Size((int)(584 * scale), (int)(22 * scale)),
                ForeColor = DangerRed,
                Visible = false
            };

            _onboardingCard.Controls.AddRange(new Control[]
            {
                lblBadge, lblHead, _lblOnboardingDesc, _btnInstallEngine, _progressInstall, _lblInstallStage, _lblInstallError
            });
            _pnlInstallOverlay.Controls.Add(_onboardingCard);
            _pnlInstallOverlay.SizeChanged += (s, e) => CenterOnboardingCard();
        }

        private void BuildOverviewSection(float scale)
        {
            _pnlOverview = new BufferedFlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true,
                BackColor = CanvasBg,
                Padding = new Padding((int)(20 * scale), (int)(16 * scale), (int)(20 * scale), (int)(24 * scale))
            };

            // Live Activity Banner (explicit Width/Height — never AutoSize with Dock children!)
            _pnlLiveBanner = new BufferedPanel
            {
                AutoSize = false,
                Size = new Size((int)(760 * scale), (int)(100 * scale)),
                BackColor = AccentBlueSoft,
                Margin = new Padding(0, 0, 0, (int)(14 * scale)),
                Visible = false
            };
            _pnlLiveBanner.Paint += (s, e) =>
            {
                using var border = new Pen(AccentBlueBorder, 1);
                e.Graphics.DrawRectangle(border, 0, 0, _pnlLiveBanner.Width - 1, _pnlLiveBanner.Height - 1);
                using var stripe = new SolidBrush(Color.FromArgb(37, 99, 235));
                e.Graphics.FillRectangle(stripe, 0, 0, (int)(4 * DpiScale), _pnlLiveBanner.Height);
            };

            _lblLiveBannerTitle = new Label
            {
                Text = "Active",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 58, 138),
                AutoSize = false,
                Location = new Point((int)(18 * scale), (int)(12 * scale)),
                Size = new Size((int)(720 * scale), (int)(22 * scale)),
                AutoEllipsis = true
            };
            _lblLiveBannerSubtitle = new Label
            {
                Text = "",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 8.75F),
                ForeColor = AccentBlueDark,
                AutoSize = false,
                Location = new Point((int)(18 * scale), (int)(36 * scale)),
                Size = new Size((int)(720 * scale), (int)(20 * scale)),
                AutoEllipsis = true
            };
            _pnlLiveBannerActions = new BufferedFlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                AutoSize = false,
                Location = new Point((int)(18 * scale), (int)(62 * scale)),
                Size = new Size((int)(720 * scale), (int)(32 * scale)),
                BackColor = Color.Transparent,
                Margin = Padding.Empty
            };
            _pnlLiveBanner.Controls.AddRange(new Control[] { _lblLiveBannerTitle, _lblLiveBannerSubtitle, _pnlLiveBannerActions });

            // Quick Actions Card (explicit Width/Height — never AutoSize with Dock children!)
            _pnlQuickActions = CreateCardPanel(new Size((int)(760 * scale), (int)(110 * scale)));
            _pnlQuickActions.Margin = new Padding(0, 0, 0, (int)(18 * scale));

            var qaTitle = new Label
            {
                Text = "Quick Actions",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = TextDark,
                AutoSize = true,
                Location = new Point((int)(18 * scale), (int)(14 * scale))
            };
            _lblQuickActionsSub = new Label
            {
                Text = "Share a folder privately with paired Windows PCs, generate a temporary browser link, or connect to a nearby PC.",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = TextMuted,
                AutoSize = false,
                Location = new Point((int)(18 * scale), (int)(36 * scale)),
                Size = new Size((int)(720 * scale), (int)(18 * scale)),
                AutoEllipsis = true
            };

            _pnlQuickActionsBtns = new BufferedFlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                AutoSize = false,
                Location = new Point((int)(18 * scale), (int)(62 * scale)),
                Size = new Size((int)(720 * scale), (int)(34 * scale)),
                BackColor = Color.White,
                Margin = Padding.Empty
            };

            var btnShareFolder = CreatePillActionButton("📁  Share a Folder", AccentBlue, AccentBlue, Color.White, scale, isBold: true);
            btnShareFolder.Margin = new Padding(0, 0, (int)(8 * scale), (int)(6 * scale));
            btnShareFolder.Click += (s, e) => PromptQuickShareFolder();

            var btnShareWeb = CreatePillActionButton("🌐  Share Web Link", Color.White, AccentBlueBorder, AccentBlueDark, scale, isBold: true);
            btnShareWeb.Margin = new Padding(0, 0, (int)(8 * scale), (int)(6 * scale));
            btnShareWeb.Click += (s, e) => PromptQuickWebLink();

            var btnPairAnother = CreatePillActionButton("🔗  Pair Another PC", Color.White, SubtleBorder, TextDark, scale);
            btnPairAnother.Margin = new Padding(0, 0, (int)(8 * scale), (int)(6 * scale));
            btnPairAnother.Click += (s, e) => OpenPairDialog();

            var btnAddIp = CreatePillActionButton("➕  Add PC by IP", Color.White, SubtleBorder, TextDark, scale);
            btnAddIp.Margin = new Padding(0, 0, 0, (int)(6 * scale));
            btnAddIp.Click += OnAddByIpClicked;

            _pnlQuickActionsBtns.Controls.AddRange(new Control[] { btnShareFolder, btnShareWeb, btnPairAnother, btnAddIp });
            _pnlQuickActions.Controls.AddRange(new Control[] { qaTitle, _lblQuickActionsSub, _pnlQuickActionsBtns });

            // Inline Share Path Error Banner (shown when RclonePathGuard rejects a folder)
            _pnlErrorBanner = new BufferedPanel
            {
                AutoSize = false,
                Size = new Size((int)(760 * scale), (int)(44 * scale)),
                BackColor = DangerRedSoft,
                Margin = new Padding(0, 0, 0, (int)(12 * scale)),
                Visible = false
            };
            _pnlErrorBanner.Paint += (s, e) =>
            {
                using var border = new Pen(DangerRedBorder, 1);
                e.Graphics.DrawRectangle(border, 0, 0, _pnlErrorBanner.Width - 1, _pnlErrorBanner.Height - 1);
                using var stripe = new SolidBrush(DangerRed);
                e.Graphics.FillRectangle(stripe, 0, 0, (int)(4 * DpiScale), _pnlErrorBanner.Height);
            };
            _lblSharePathError = new Label
            {
                UseMnemonic = false,
                AutoSize = false,
                Location = new Point((int)(16 * scale), (int)(12 * scale)),
                Size = new Size((int)(728 * scale), (int)(20 * scale)),
                ForeColor = DangerRed,
                Font = new Font("Segoe UI", 8.75F),
                AutoEllipsis = true,
                Text = string.Empty
            };
            _pnlErrorBanner.Controls.Add(_lblSharePathError);

            // Nearby & Paired PCs Section
            _lblOverviewPeersHeader = new Label
            {
                Text = "Nearby & Paired PCs",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                ForeColor = TextDark,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, (int)(8 * scale))
            };
            _lblEmptyPeersHint = new Label
            {
                Text = "Open the Rclone tab on the other PC to discover and pair, or enable Auto-Discover in Settings.",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 8.75F),
                ForeColor = TextMuted,
                AutoSize = false,
                Visible = false
            };
            _pnlOverviewPeers = new BufferedFlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = CanvasBg,
                Margin = new Padding(0, 0, 0, (int)(18 * scale))
            };

            // Your Shared Folders Section
            _lblOverviewSharesHeader = new Label
            {
                Text = "Your Shared Folders",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                ForeColor = TextDark,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, (int)(8 * scale))
            };
            _pnlOverviewShares = new BufferedFlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = CanvasBg,
                Margin = new Padding(0, 0, 0, (int)(12 * scale))
            };

            _pnlOverview.Controls.AddRange(new Control[]
            {
                _pnlLiveBanner,
                _pnlQuickActions,
                _pnlErrorBanner,
                _lblOverviewPeersHeader,
                _pnlOverviewPeers,
                _lblOverviewSharesHeader,
                _pnlOverviewShares
            });
        }

        private void BuildBrowseSection(float scale)
        {
            _pnlBrowse = new BufferedPanel
            {
                Dock = DockStyle.Fill,
                BackColor = CanvasBg,
                Padding = new Padding((int)(20 * scale), (int)(16 * scale), (int)(20 * scale), (int)(16 * scale)),
                Visible = false
            };

            // Top Toolbar Card — explicit 2-row height so nothing ever clips!
            var toolbarCard = CreateCardPanel(new Size((int)(760 * scale), (int)(88 * scale)));
            toolbarCard.Dock = DockStyle.Top;
            toolbarCard.Padding = new Padding((int)(14 * scale), (int)(10 * scale), (int)(14 * scale), (int)(10 * scale));

            var row1 = new BufferedPanel { Dock = DockStyle.Top, Height = (int)(32 * scale), BackColor = Color.White };
            var lblPeer = new Label { Text = "PC:", UseMnemonic = false, AutoSize = true, ForeColor = TextBody, Location = new Point(0, (int)(6 * scale)) };
            _cmbBrowsePeer = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point((int)(28 * scale), (int)(2 * scale)), Width = (int)(190 * scale) };
            _cmbBrowsePeer.SelectedIndexChanged += async (s, e) =>
            {
                if (_updatingPeerCombo) return;
                await LoadSelectedPeerSharesAsync();
            };

            var lblShare = new Label { Text = "Folder:", UseMnemonic = false, AutoSize = true, ForeColor = TextBody, Location = new Point((int)(232 * scale), (int)(6 * scale)) };
            _cmbRemoteShares = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point((int)(282 * scale), (int)(2 * scale)), Width = (int)(175 * scale) };

            var lblFilter = new Label { Text = "Filter:", UseMnemonic = false, AutoSize = true, ForeColor = TextBody, Location = new Point((int)(472 * scale), (int)(6 * scale)) };
            _txtBrowserFilter = new TextBox { PlaceholderText = "Filter files...", Location = new Point((int)(516 * scale), (int)(2 * scale)), Width = (int)(170 * scale), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            row1.Controls.AddRange(new Control[] { lblPeer, _cmbBrowsePeer, lblShare, _cmbRemoteShares, lblFilter, _txtBrowserFilter });

            var row2 = new BufferedPanel { Dock = DockStyle.Bottom, Height = (int)(34 * scale), BackColor = Color.White };
            var lblPath = new Label { Text = "Path:", UseMnemonic = false, AutoSize = true, ForeColor = TextBody, Location = new Point(0, (int)(7 * scale)) };
            _txtRemotePath = new TextBox { Text = "/", Location = new Point((int)(38 * scale), (int)(4 * scale)), Width = (int)(440 * scale), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };

            var rightNav = new BufferedFlowLayoutPanel { Dock = DockStyle.Right, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Color.White, Margin = Padding.Empty };
            var btnUp = CreatePillActionButton("Up", Color.White, SubtleBorder, TextDark, scale);
            btnUp.Margin = new Padding((int)(6 * scale), (int)(1 * scale), (int)(6 * scale), 0);
            btnUp.Click += async (s, e) =>
            {
                string cur = _txtRemotePath.Text.Trim().Replace('\\', '/').TrimEnd('/');
                int slash = cur.LastIndexOf('/');
                _txtRemotePath.Text = slash <= 0 ? "/" : cur.Substring(0, slash);
                await BrowseSelectedShareAsync();
            };

            var btnBrowse = CreatePillActionButton("Browse", AccentBlue, AccentBlue, Color.White, scale, isBold: true);
            btnBrowse.Margin = new Padding(0, (int)(1 * scale), 0, 0);
            btnBrowse.Click += async (s, e) => await BrowseSelectedShareAsync();
            rightNav.Controls.AddRange(new Control[] { btnUp, btnBrowse });
            row2.Controls.AddRange(new Control[] { lblPath, _txtRemotePath, rightNav });

            toolbarCard.Controls.Add(row2);
            toolbarCard.Controls.Add(row1);
            row1.SizeChanged += (s, e) =>
            {
                int avail = row1.ClientSize.Width - (int)(516 * scale);
                _txtBrowserFilter.Width = Math.Max((int)(100 * scale), avail);
            };
            row2.SizeChanged += (s, e) =>
            {
                int rightW = rightNav.Width + (int)(10 * scale);
                _txtRemotePath.Width = Math.Max((int)(120 * scale), row2.ClientSize.Width - (int)(38 * scale) - rightW);
            };

            _txtBrowserFilter.TextChanged += (s, e) => RenderRemoteEntries();

            // File List Card
            var listCard = CreateCardPanel(new Size((int)(760 * scale), (int)(260 * scale)));
            listCard.Dock = DockStyle.Fill;
            listCard.Padding = new Padding((int)(2 * scale));

            _listRemoteEntries = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = false,
                BorderStyle = BorderStyle.None,
                BackColor = Color.White,
                Font = new Font("Segoe UI", 9F)
            };
            _listRemoteEntries.Columns.Add("Name", (int)(380 * scale));
            _listRemoteEntries.Columns.Add("Type", (int)(86 * scale));
            _listRemoteEntries.Columns.Add("Size", (int)(100 * scale));
            _listRemoteEntries.Columns.Add("Modified", (int)(160 * scale));
            _listRemoteEntries.SizeChanged += (s, e) =>
            {
                int fixedW = _listRemoteEntries.Columns[1].Width + _listRemoteEntries.Columns[2].Width + _listRemoteEntries.Columns[3].Width;
                int avail = _listRemoteEntries.ClientSize.Width - fixedW - 4;
                if (avail > 140) _listRemoteEntries.Columns[0].Width = avail;
            };
            _listRemoteEntries.DoubleClick += async (s, e) =>
            {
                if (_listRemoteEntries.SelectedItems.Count > 0 && _listRemoteEntries.SelectedItems[0].Tag is RcloneRemoteEntryDto entry && entry.IsDir)
                {
                    _txtRemotePath.Text = entry.Path;
                    await BrowseSelectedShareAsync();
                }
            };

            _lblBrowseEmpty = new Label
            {
                Text = "Select a paired Windows PC and shared folder above, then click Browse to inspect remote files.",
                UseMnemonic = false,
                Location = new Point((int)(18 * scale), (int)(44 * scale)),
                Size = new Size((int)(680 * scale), (int)(28 * scale)),
                ForeColor = TextMuted,
                BackColor = Color.White
            };

            listCard.Controls.Add(_lblBrowseEmpty);
            listCard.Controls.Add(_listRemoteEntries);
            _lblBrowseEmpty.BringToFront();

            // Spacers around Fill card
            var topSpacer = new Panel { Dock = DockStyle.Top, Height = (int)(12 * scale), BackColor = CanvasBg };
            var botSpacer = new Panel { Dock = DockStyle.Bottom, Height = (int)(12 * scale), BackColor = CanvasBg };

            // Bottom Action Bar Card — explicit 2-row height so every button fits cleanly!
            var actionCard = CreateCardPanel(new Size((int)(760 * scale), (int)(86 * scale)));
            actionCard.Dock = DockStyle.Bottom;
            actionCard.Padding = new Padding((int)(14 * scale), (int)(10 * scale), (int)(14 * scale), (int)(10 * scale));

            var actRow1 = new BufferedFlowLayoutPanel { Dock = DockStyle.Top, Height = (int)(36 * scale), FlowDirection = FlowDirection.LeftToRight, WrapContents = false, BackColor = Color.White, Margin = Padding.Empty };
            var btnPull = CreatePillActionButton("Pull Here", AccentBlue, AccentBlue, Color.White, scale, isBold: true);
            btnPull.Margin = new Padding(0, 0, (int)(8 * scale), 0);
            btnPull.Click += (s, e) => StartCopyFromSelection("Pull");

            var btnMirror = CreatePillActionButton("Mirror Sync…", Color.White, AccentBlueBorder, AccentBlueDark, scale, isBold: true);
            btnMirror.Margin = new Padding(0, 0, (int)(8 * scale), 0);
            btnMirror.Click += async (s, e) => await OnMirrorSyncClickedAsync("Pull");

            var btnVerify = CreatePillActionButton("Verify Hash", Color.White, SubtleBorder, TextDark, scale);
            btnVerify.Margin = new Padding(0, 0, (int)(8 * scale), 0);
            btnVerify.Click += async (s, e) => await OnVerifyClickedAsync();

            var btnPush = CreatePillActionButton("Push Files…", Color.White, SubtleBorder, TextDark, scale);
            btnPush.Click += (s, e) => StartCopyFromSelection("Push");
            actRow1.Controls.AddRange(new Control[] { btnPull, btnMirror, btnVerify, btnPush });

            var actRow2 = new BufferedFlowLayoutPanel { Dock = DockStyle.Bottom, Height = (int)(26 * scale), FlowDirection = FlowDirection.LeftToRight, WrapContents = false, BackColor = Color.White, Margin = Padding.Empty };
            _chkExcludeDevBrowse = new CheckBox { Text = "Skip dev folders", UseMnemonic = false, AutoSize = true, ForeColor = TextBody, Margin = new Padding(0, (int)(3 * scale), (int)(14 * scale), 0) };
            _chkExcludeWinBrowse = new CheckBox { Text = "Skip Windows clutter", UseMnemonic = false, AutoSize = true, ForeColor = TextBody, Margin = new Padding(0, (int)(3 * scale), (int)(14 * scale), 0) };
            _chkExcludeDevBrowse.CheckedChanged += (s, e) => { if (_chkExcludeDev.Checked != _chkExcludeDevBrowse.Checked) _chkExcludeDev.Checked = _chkExcludeDevBrowse.Checked; };
            _chkExcludeWinBrowse.CheckedChanged += (s, e) => { if (_chkExcludeWin.Checked != _chkExcludeWinBrowse.Checked) _chkExcludeWin.Checked = _chkExcludeWinBrowse.Checked; };
            _lblVerifyResult = new Label { AutoSize = true, UseMnemonic = false, ForeColor = TextBody, Margin = new Padding(0, (int)(4 * scale), 0, 0) };
            actRow2.Controls.AddRange(new Control[] { _chkExcludeDevBrowse, _chkExcludeWinBrowse, _lblVerifyResult });

            actionCard.Controls.Add(actRow2);
            actionCard.Controls.Add(actRow1);

            _pnlBrowse.Controls.Add(listCard);
            _pnlBrowse.Controls.Add(topSpacer);
            _pnlBrowse.Controls.Add(toolbarCard);
            _pnlBrowse.Controls.Add(botSpacer);
            _pnlBrowse.Controls.Add(actionCard);
        }

        private void BuildAdvancedSection(float scale)
        {
            _pnlAdvanced = new BufferedFlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true,
                BackColor = CanvasBg,
                Padding = new Padding((int)(20 * scale), (int)(16 * scale), (int)(20 * scale), (int)(24 * scale)),
                Visible = false
            };

            // Card 1: Custom Share & Web Link Options (explicit Width/Height!)
            _pnlAdvShareCard = CreateCardPanel(new Size((int)(760 * scale), (int)(128 * scale)));
            _pnlAdvShareCard.Margin = new Padding(0, 0, 0, (int)(14 * scale));

            var lblShareCardTitle = new Label
            {
                Text = "Custom Share & Web Link Options",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = TextDark,
                AutoSize = true,
                Location = new Point((int)(18 * scale), (int)(14 * scale))
            };

            var shareRow1 = new BufferedFlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                AutoSize = false,
                Location = new Point((int)(18 * scale), (int)(42 * scale)),
                Size = new Size((int)(724 * scale), (int)(38 * scale)),
                BackColor = Color.White,
                Margin = Padding.Empty
            };
            var lblAdvFolder = new Label { Text = "Path:", UseMnemonic = false, AutoSize = true, ForeColor = TextBody, Margin = new Padding(0, (int)(7 * scale), (int)(4 * scale), 0) };
            _txtNewSharePath = new TextBox { PlaceholderText = @"D:\Projects", Width = (int)(200 * scale), Margin = new Padding(0, (int)(4 * scale), (int)(6 * scale), 0) };
            var btnPickFolder = CreatePillActionButton("Folder…", Color.White, SubtleBorder, TextDark, scale);
            btnPickFolder.Margin = new Padding(0, (int)(1 * scale), (int)(10 * scale), 0);
            btnPickFolder.Click += (s, e) =>
            {
                using var dlg = new FolderBrowserDialog();
                if (dlg.ShowDialog(this.FindForm()) == DialogResult.OK) _txtNewSharePath.Text = dlg.SelectedPath;
            };
            var lblAdvName = new Label { Text = "Name:", UseMnemonic = false, AutoSize = true, ForeColor = TextBody, Margin = new Padding(0, (int)(7 * scale), (int)(4 * scale), 0) };
            _txtNewShareName = new TextBox { PlaceholderText = "Friendly name", Width = (int)(120 * scale), Margin = new Padding(0, (int)(4 * scale), (int)(10 * scale), 0) };
            _cmbNewShareMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = (int)(98 * scale), Margin = new Padding(0, (int)(4 * scale), (int)(10 * scale), 0) };
            _cmbNewShareMode.Items.AddRange(new object[] { "ReadOnly", "ReadWrite" });
            _cmbNewShareMode.SelectedIndex = 0;
            var btnAddShare = CreatePillActionButton("Add Share", AccentBlue, AccentBlue, Color.White, scale, isBold: true);
            btnAddShare.Margin = new Padding(0, (int)(1 * scale), 0, 0);
            btnAddShare.Click += (s, e) => TrySubmitAddShare(_txtNewSharePath.Text, _txtNewShareName.Text, _cmbNewShareMode.SelectedItem?.ToString() ?? "ReadOnly");
            shareRow1.Controls.AddRange(new Control[] { lblAdvFolder, _txtNewSharePath, btnPickFolder, lblAdvName, _txtNewShareName, _cmbNewShareMode, btnAddShare });

            var shareRow2 = new BufferedFlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                AutoSize = false,
                Location = new Point((int)(18 * scale), (int)(86 * scale)),
                Size = new Size((int)(724 * scale), (int)(32 * scale)),
                BackColor = Color.White,
                Margin = Padding.Empty
            };
            _chkDisableZip = new CheckBox { Text = "Disable ZIP download (large folders)", UseMnemonic = false, AutoSize = true, ForeColor = TextBody, Margin = new Padding(0, (int)(4 * scale), (int)(16 * scale), 0) };
            var lblPin = new Label { Text = "Web PIN:", UseMnemonic = false, AutoSize = true, ForeColor = TextBody, Margin = new Padding(0, (int)(5 * scale), (int)(6 * scale), 0) };
            _txtWebPin = new TextBox { PlaceholderText = "Optional", Width = (int)(105 * scale), Margin = new Padding(0, (int)(2 * scale), (int)(16 * scale), 0) };
            var lblExpiry = new Label { Text = "Web expiry:", UseMnemonic = false, AutoSize = true, ForeColor = TextBody, Margin = new Padding(0, (int)(5 * scale), (int)(6 * scale), 0) };
            _cmbWebExpiry = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = (int)(88 * scale), Margin = new Padding(0, (int)(2 * scale), 0, 0) };
            _cmbWebExpiry.Items.AddRange(new object[] { "15 min", "30 min", "60 min" });
            _cmbWebExpiry.SelectedIndex = 1;
            shareRow2.Controls.AddRange(new Control[] { _chkDisableZip, lblPin, _txtWebPin, lblExpiry, _cmbWebExpiry });

            _pnlAdvShareCard.Controls.AddRange(new Control[] { lblShareCardTitle, shareRow1, shareRow2 });
            _pnlAdvShareCard.Tag = (shareRow1, shareRow2);

            // Card 2: Bandwidth, Exclude Filters & Safe Trash (explicit Width/Height!)
            _pnlAdvBwCard = CreateCardPanel(new Size((int)(760 * scale), (int)(118 * scale)));
            _pnlAdvBwCard.Margin = new Padding(0, 0, 0, (int)(18 * scale));

            var lblBwTitle = new Label
            {
                Text = "Bandwidth, Exclude Filters & Safe Trash",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = TextDark,
                AutoSize = true,
                Location = new Point((int)(18 * scale), (int)(14 * scale))
            };

            var bwRow1 = new BufferedFlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                AutoSize = false,
                Location = new Point((int)(18 * scale), (int)(42 * scale)),
                Size = new Size((int)(724 * scale), (int)(38 * scale)),
                BackColor = Color.White,
                Margin = Padding.Empty
            };
            var lblCap = new Label { Text = "Speed cap:", UseMnemonic = false, AutoSize = true, ForeColor = TextBody, Margin = new Padding(0, (int)(8 * scale), (int)(6 * scale), 0) };
            _cmbBwLimit = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = (int)(120 * scale), Margin = new Padding(0, (int)(5 * scale), (int)(14 * scale), 0) };
            _cmbBwLimit.Items.AddRange(new object[] { "Unlimited", "10 MB/s", "25 MB/s", "50 MB/s", "100 MB/s" });
            _cmbBwLimit.SelectedIndex = 0;
            _cmbBwLimit.SelectedIndexChanged += (s, e) =>
            {
                if (_updatingBwCombo) return;
                int mb = _cmbBwLimit.SelectedIndex switch { 1 => 10, 2 => 25, 3 => 50, 4 => 100, _ => 0 };
                TriggerBandwidthLimit(mb);
            };
            var btnClearBackups = CreatePillActionButton("Clear Safe Trash Backups", Color.White, SubtleBorder, TextDark, scale);
            btnClearBackups.Margin = new Padding(0, (int)(1 * scale), 0, 0);
            btnClearBackups.Click += (s, e) => _sendCommand(new DaemonIpcCommand { Command = "rclone_clear_backups" });
            bwRow1.Controls.AddRange(new Control[] { lblCap, _cmbBwLimit, btnClearBackups });

            var bwRow2 = new BufferedFlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                AutoSize = false,
                Location = new Point((int)(18 * scale), (int)(84 * scale)),
                Size = new Size((int)(724 * scale), (int)(26 * scale)),
                BackColor = Color.White,
                Margin = Padding.Empty
            };
            _chkExcludeDev = new CheckBox { Text = "Exclude dev folders (node_modules, .git, bin, obj)", UseMnemonic = false, AutoSize = true, ForeColor = TextBody, Margin = new Padding(0, (int)(2 * scale), (int)(18 * scale), 0) };
            _chkExcludeWin = new CheckBox { Text = "Exclude Windows clutter (Thumbs.db, desktop.ini, *.tmp)", UseMnemonic = false, AutoSize = true, ForeColor = TextBody, Margin = new Padding(0, (int)(2 * scale), 0, 0) };
            _chkExcludeDev.CheckedChanged += (s, e) => { if (_chkExcludeDevBrowse.Checked != _chkExcludeDev.Checked) _chkExcludeDevBrowse.Checked = _chkExcludeDev.Checked; };
            _chkExcludeWin.CheckedChanged += (s, e) => { if (_chkExcludeWinBrowse.Checked != _chkExcludeWin.Checked) _chkExcludeWinBrowse.Checked = _chkExcludeWin.Checked; };
            bwRow2.Controls.AddRange(new Control[] { _chkExcludeDev, _chkExcludeWin });

            _pnlAdvBwCard.Controls.AddRange(new Control[] { lblBwTitle, bwRow1, bwRow2 });
            _pnlAdvBwCard.Tag = (bwRow1, bwRow2);

            _pnlAdvanced.Controls.Add(_pnlAdvShareCard);
            _pnlAdvanced.Controls.Add(_pnlAdvBwCard);
            _pnlAdvanced.Controls.Add(CreateSectionHeader("Active Peer Sessions", scale));
            _pnlAdvSessions = CreateVerticalCardFlow(scale);
            _pnlAdvanced.Controls.Add(_pnlAdvSessions);

            _pnlAdvanced.Controls.Add(CreateSectionHeader("Transfers", scale));
            _pnlAdvTransfers = CreateVerticalCardFlow(scale);
            _pnlAdvanced.Controls.Add(_pnlAdvTransfers);

            _pnlAdvanced.Controls.Add(CreateSectionHeader("Saved Presets", scale));
            _pnlAdvPresets = CreateVerticalCardFlow(scale);
            _pnlAdvanced.Controls.Add(_pnlAdvPresets);
        }

        // ==================== Section Navigation ====================

        internal void SelectSection(string key)
        {
            _activeSection = (key ?? "overview").Trim().ToLowerInvariant() switch
            {
                "browse" => "browse",
                "advanced" => "advanced",
                _ => "overview"
            };

            _pnlOverview.Visible = _activeSection == "overview";
            _pnlBrowse.Visible = _activeSection == "browse";
            _pnlAdvanced.Visible = _activeSection == "advanced";

            StyleNavPill(_btnNavOverview, _activeSection == "overview");
            StyleNavPill(_btnNavBrowse, _activeSection == "browse");
            StyleNavPill(_btnNavAdvanced, _activeSection == "advanced");

            UpdateResponsiveWidths();
        }

        private void StyleNavPill(Button btn, bool active)
        {
            btn.BackColor = active ? AccentBlueSoft : Color.White;
            btn.ForeColor = active ? AccentBlueDark : TextBody;
            btn.FlatAppearance.BorderSize = active ? 1 : 0;
            btn.FlatAppearance.BorderColor = active ? AccentBlueBorder : Color.White;
            btn.Font = new Font("Segoe UI", 9F, active ? FontStyle.Bold : FontStyle.Regular);
        }

        // ==================== Public / Internal Actions ====================

        internal void TriggerInstallEngine()
        {
            _sendCommand(new DaemonIpcCommand { Command = "rclone_install_engine" });
        }

        internal void TriggerBandwidthLimit(int mbPerSec)
        {
            _sendCommand(new DaemonIpcCommand { Command = "rclone_set_bwlimit", LimitMBs = mbPerSec });
        }

        internal bool TrySubmitAddShare(string rawPath, string name, string accessMode)
        {
            return SubmitShareInternal(rawPath, name, accessMode, autoStartKc: false, out _);
        }

        internal bool TryQuickShareFolder(string rawPath, string name, string accessMode = "ReadOnly")
        {
            return SubmitShareInternal(rawPath, name, accessMode, autoStartKc: true, out _);
        }

        private bool SubmitShareInternal(string rawPath, string name, string accessMode, bool autoStartKc, out string? createdShareId)
        {
            createdShareId = null;
            if (!RclonePathGuard.ValidateSharePath(rawPath, out string normalized, out string? error, requireExists: false))
            {
                _lblSharePathError.Text = error ?? "Invalid folder path.";
                _lblSharePathError.Visible = true;
                _pnlErrorBanner.Visible = true;
                _sharePathErrorActive = true;
                return false;
            }

            _lblSharePathError.Visible = false;
            _pnlErrorBanner.Visible = false;
            _lblSharePathError.Text = string.Empty;
            _sharePathErrorActive = false;

            string shareId = autoStartKc ? Guid.NewGuid().ToString("N") : string.Empty;
            createdShareId = shareId;
            string cleanName = string.IsNullOrWhiteSpace(name)
                ? (Path.GetFileName(normalized) is { Length: > 0 } leaf ? leaf : "Shared Folder")
                : name.Trim();

            _sendCommand(new DaemonIpcCommand
            {
                Command = "rclone_share_add",
                ShareId = shareId,
                Text = normalized,
                Name = cleanName,
                Mode = string.Equals(accessMode, "ReadWrite", StringComparison.OrdinalIgnoreCase) ? "ReadWrite" : "ReadOnly"
            });

            if (autoStartKc)
            {
                _sendCommand(new DaemonIpcCommand
                {
                    Command = "rclone_share_start",
                    ShareId = shareId
                });
            }

            return true;
        }

        internal async Task<bool> StartMirrorSyncWithPreviewAsync(
            string peerDeviceId,
            string shareId,
            string shareName,
            string remotePath,
            string localPath,
            string direction,
            Func<RcloneSyncPreviewDto, bool?> confirmDialogOverride)
        {
            var rpcResp = await _sendRpc(new RcloneRpcRequest
            {
                Method = "rclone_sync_preview",
                PeerDeviceId = peerDeviceId,
                ShareId = shareId,
                RemotePath = remotePath,
                LocalPath = localPath,
                Direction = direction,
                ExcludeRules = GetSelectedExcludeRules()
            });

            if (rpcResp == null || !rpcResp.Ok || rpcResp.SyncPreview == null)
            {
                return false;
            }

            bool? approved = confirmDialogOverride(rpcResp.SyncPreview);
            if (approved != true)
            {
                return false;
            }

            _sendCommand(new DaemonIpcCommand
            {
                Command = "rclone_transfer_sync",
                DeviceId = peerDeviceId,
                ShareId = shareId,
                RemotePath = remotePath,
                Text = localPath,
                Direction = direction,
                ExcludeRules = GetSelectedExcludeRules(),
                UseBackupDir = rpcResp.SyncPreview.SafeTrashSupported && !string.Equals(direction, "Push", StringComparison.OrdinalIgnoreCase),
                ConfirmedPreview = true
            });
            return true;
        }

        public void RefreshView()
        {
            if (this.IsDisposed || _disposed) return;
            if (this.InvokeRequired)
            {
                try { this.BeginInvoke(new Action(RefreshView)); } catch { }
                return;
            }

            var summary = _daemon.RcloneDaemonManager.GetRuntimeSummary();
            var engine = summary?.Engine ?? new RcloneEngineStatusDto { IsInstalled = _daemon.RcloneDaemonManager.EngineInstaller.IsInstalled() };

            // Onboarding vs installed gate
            _pnlInstallOverlay.Visible = !engine.IsInstalled;
            _pnlNavBar.Visible = engine.IsInstalled;
            if (!engine.IsInstalled)
            {
                _pnlOverview.Visible = false;
                _pnlBrowse.Visible = false;
                _pnlAdvanced.Visible = false;
                CenterOnboardingCard();
            }
            else
            {
                _pnlOverview.Visible = _activeSection == "overview";
                _pnlBrowse.Visible = _activeSection == "browse";
                _pnlAdvanced.Visible = _activeSection == "advanced";
            }

            _onboardingCard.Height = (engine.IsInstalling || !string.IsNullOrWhiteSpace(engine.LastError))
                ? (int)(322 * DpiScale)
                : (int)(284 * DpiScale);
            _progressInstall.Visible = engine.IsInstalling;
            _lblInstallStage.Visible = engine.IsInstalling;
            if (engine.IsInstalling)
            {
                _progressInstall.Value = Math.Clamp(engine.InstallProgressPercent, 0, 100);
                _lblInstallStage.Text = engine.InstallStage ?? "Installing...";
            }
            _btnInstallEngine.Enabled = !engine.IsInstalling;
            _lblInstallError.Visible = !string.IsNullOrWhiteSpace(engine.LastError);
            _lblInstallError.Text = engine.LastError ?? string.Empty;

            if (engine.IsInstalled)
            {
                string ver = engine.InstalledVersion ?? "v0.1.0";
                _mnuVersion.Text = $"Installed: {ver} (rclone {engine.UpstreamVersion ?? "v1.76.1"})";
                _btnEngineMenu.Text = $"Engine: {ver} ▾";
            }
            else
            {
                _mnuVersion.Text = "Engine: Not installed";
                _btnEngineMenu.Text = "Engine: Not installed ▾";
            }

            var peers = summary?.Peers ?? new List<RclonePeerDto>();
            var shares = summary?.Shares ?? new List<RcloneShareConfigDto>();
            var sessions = summary?.ActivePeerSessions ?? new List<RcloneActivePeerSessionDto>();
            var webServes = summary?.WebServes ?? new List<RcloneWebServeStatusDto>();
            var transfers = summary?.Transfers ?? new List<RcloneTransferStateDto>();
            var presets = summary?.Presets ?? new List<RclonePresetDto>();
            _configuredSharesCount = shares.Count;

            float scale = DpiScale;
            int cardW = GetOverviewContentWidth();

            RebuildLiveBanner(shares, sessions, webServes, transfers, scale);
            RebuildOverviewPeers(peers, cardW, scale);
            RebuildOverviewShares(shares, webServes, cardW, scale);
            SyncBrowsePeerCombo(peers);
            RebuildAdvancedSessions(sessions, cardW, scale);
            RebuildAdvancedTransfers(transfers, cardW, scale);
            RebuildAdvancedPresets(presets, cardW, scale);

            _updatingBwCombo = true;
            try
            {
                int cap = summary?.ActiveBandwidthLimitMBs ?? 0;
                _cmbBwLimit.SelectedIndex = cap switch { 10 => 1, 25 => 2, 50 => 3, 100 => 4, _ => 0 };
            }
            finally
            {
                _updatingBwCombo = false;
            }

            UpdateResponsiveWidths();
        }

        // ==================== Card Builders ====================

        private void RebuildLiveBanner(
            List<RcloneShareConfigDto> shares,
            List<RcloneActivePeerSessionDto> sessions,
            List<RcloneWebServeStatusDto> webServes,
            List<RcloneTransferStateDto> transfers,
            float scale)
        {
            var activeKc = shares.Where(s => s.IsActive).ToList();
            var activeWeb = webServes.Where(w => w.IsActive).ToList();
            var running = transfers.Where(t => string.Equals(t.Status, "Running", StringComparison.OrdinalIgnoreCase)).ToList();

            bool active = activeKc.Count > 0 || activeWeb.Count > 0 || running.Count > 0;
            _liveBannerActive = active;
            _pnlLiveBanner.Visible = active;
            if (!active) return;

            var parts = new List<string>();
            if (activeKc.Count > 0) parts.Add($"Serving {activeKc.Count} folder{(activeKc.Count == 1 ? "" : "s")}");
            if (activeWeb.Count > 0) parts.Add($"{activeWeb.Count} web link{(activeWeb.Count == 1 ? "" : "s")} live");
            if (running.Count > 0) parts.Add($"{running.Count} transfer{(running.Count == 1 ? "" : "s")} running");
            _lblLiveBannerTitle.Text = string.Join("  •  ", parts);

            var subParts = new List<string>();
            if (sessions.Count > 0)
            {
                var first = sessions[0];
                subParts.Add($"{first.PeerName} pulling {first.ShareName} ({first.ReportedPercent ?? 0:0}%)");
            }
            if (activeWeb.Count > 0)
            {
                long remainMs = Math.Max(0, activeWeb[0].ExpiresAtUnixMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                int mins = (int)Math.Ceiling(remainMs / 60000.0);
                subParts.Add($"{activeWeb[0].Url} ({mins}m left)");
            }
            if (running.Count > 0)
            {
                var t = running[0];
                subParts.Add($"{t.Direction} {t.CurrentFile ?? t.Mode}: {t.Percent:0}% ({t.BytesPerSec / (1024.0 * 1024.0):0.0} MB/s)");
            }
            _lblLiveBannerSubtitle.Text = string.Join("   |   ", subParts);

            _pnlLiveBannerActions.SuspendLayout();
            ClearAndDisposeChildren(_pnlLiveBannerActions);

            if (activeWeb.Count > 0)
            {
                string url = activeWeb[0].Url;
                var btnCopy = CreatePillActionButton("Copy Web URL", Color.White, AccentBlueBorder, AccentBlueDark, scale, isBold: true);
                btnCopy.Margin = new Padding(0, 0, (int)(8 * scale), 0);
                btnCopy.Click += (s, e) => TryCopyText(url);
                _pnlLiveBannerActions.Controls.Add(btnCopy);
            }
            if (sessions.Count > 0)
            {
                string sid = sessions[0].SessionId;
                var btnKick = CreatePillActionButton("Kick Peer", Color.White, SubtleBorder, TextDark, scale);
                btnKick.Margin = new Padding(0, 0, (int)(8 * scale), 0);
                btnKick.Click += (s, e) => _sendCommand(new DaemonIpcCommand { Command = "rclone_kick_peer", ExtraId = sid });
                _pnlLiveBannerActions.Controls.Add(btnKick);
            }
            if (running.Count > 0)
            {
                string jid = running[0].JobId;
                var btnCancel = CreatePillActionButton("Cancel Transfer", Color.White, SubtleBorder, TextDark, scale);
                btnCancel.Margin = new Padding(0, 0, (int)(8 * scale), 0);
                btnCancel.Click += (s, e) => _sendCommand(new DaemonIpcCommand { Command = "rclone_transfer_cancel", ExtraId = jid });
                _pnlLiveBannerActions.Controls.Add(btnCancel);
            }
            var btnStopAll = CreatePillActionButton("Stop All", Color.FromArgb(220, 38, 38), Color.FromArgb(220, 38, 38), Color.White, scale, isBold: true);
            btnStopAll.Click += (s, e) =>
            {
                _sendCommand(new DaemonIpcCommand { Command = "rclone_stop_all" });
                foreach (var t in running)
                {
                    _sendCommand(new DaemonIpcCommand { Command = "rclone_transfer_cancel", ExtraId = t.JobId });
                }
            };
            _pnlLiveBannerActions.Controls.Add(btnStopAll);
            _pnlLiveBannerActions.ResumeLayout();
        }

        private void RebuildOverviewPeers(List<RclonePeerDto> peers, int cardW, float scale)
        {
            _pnlOverviewPeers.SuspendLayout();
            if (_lblEmptyPeersHint.Parent != null)
            {
                _lblEmptyPeersHint.Parent.Controls.Remove(_lblEmptyPeersHint);
            }
            ClearAndDisposeChildren(_pnlOverviewPeers);
            _overviewPeerCardCount = peers.Count;

            if (peers.Count == 0)
            {
                _emptyPeersActive = true;
                _lblEmptyPeersHint.Visible = true;
                var emptyCard = CreateCardPanel(new Size(cardW, (int)(110 * scale)));
                emptyCard.Margin = new Padding(0, 0, 0, (int)(8 * scale));

                var lblHead = new Label
                {
                    Text = "No PCs found yet",
                    UseMnemonic = false,
                    Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                    ForeColor = TextDark,
                    AutoSize = true,
                    Location = new Point((int)(18 * scale), (int)(14 * scale))
                };
                _lblEmptyPeersHint.Location = new Point((int)(18 * scale), (int)(37 * scale));
                _lblEmptyPeersHint.Size = new Size(Math.Max(200, cardW - (int)(36 * scale)), (int)(18 * scale));
                _lblEmptyPeersHint.AutoEllipsis = true;

                var btnRow = new BufferedFlowLayoutPanel
                {
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = false,
                    AutoSize = false,
                    Location = new Point((int)(18 * scale), (int)(64 * scale)),
                    Size = new Size(Math.Max(200, cardW - (int)(36 * scale)), (int)(32 * scale)),
                    BackColor = Color.White,
                    Margin = Padding.Empty
                };
                var btnScanNow = CreatePillActionButton("Scan Now", AccentBlue, AccentBlue, Color.White, scale, isBold: true);
                btnScanNow.Margin = new Padding(0, 0, (int)(8 * scale), 0);
                btnScanNow.Click += (s, e) => _sendCommand(new DaemonIpcCommand { Command = "rclone_scan" });
                var btnAddIp = CreatePillActionButton("Add by IP", Color.White, SubtleBorder, TextDark, scale);
                btnAddIp.Click += OnAddByIpClicked;
                btnRow.Controls.AddRange(new Control[] { btnScanNow, btnAddIp });

                emptyCard.Controls.AddRange(new Control[] { lblHead, _lblEmptyPeersHint, btnRow });
                emptyCard.Tag = "empty_peers";
                _pnlOverviewPeers.Controls.Add(emptyCard);
                _pnlOverviewPeers.ResumeLayout();
                return;
            }

            _emptyPeersActive = false;
            _lblEmptyPeersHint.Visible = false;
            foreach (var p in peers)
            {
                var card = CreateCardPanel(new Size(cardW, (int)(68 * scale)));
                card.Margin = new Padding(0, 0, 0, (int)(8 * scale));

                var dot = new BufferedPanel
                {
                    Size = new Size((int)(10 * scale), (int)(10 * scale)),
                    Location = new Point((int)(18 * scale), (int)(29 * scale)),
                    BackColor = Color.White
                };
                Color dotColor = p.IsOnline ? Color.FromArgb(34, 197, 94) : (p.IsPaired ? AccentBlue : Color.FromArgb(148, 163, 184));
                dot.Paint += (s, e) =>
                {
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    using var b = new SolidBrush(dotColor);
                    e.Graphics.FillEllipse(b, 0, 0, dot.Width - 1, dot.Height - 1);
                };

                var lblName = new Label
                {
                    Text = p.DeviceName,
                    UseMnemonic = false,
                    Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                    ForeColor = TextDark,
                    AutoSize = true,
                    Location = new Point((int)(38 * scale), (int)(13 * scale))
                };

                string badgeText = p.IsPaired ? (p.IsOnline ? "Online" : "Paired") : "Unpaired";
                var badge = CreateBadge(badgeText,
                    p.IsOnline ? SuccessGreenSoft : (p.IsPaired ? AccentBlueSoft : PillInactiveBg),
                    p.IsOnline ? SuccessGreen : (p.IsPaired ? AccentBlueDark : TextMuted),
                    scale);
                badge.Location = new Point((int)(38 * scale) + lblName.PreferredWidth + (int)(10 * scale), (int)(15 * scale));

                var lblSub = new Label
                {
                    Text = string.IsNullOrWhiteSpace(p.IpAddress) ? "Waiting for discovery" : $"{p.IpAddress}:{p.ControlPort}",
                    UseMnemonic = false,
                    Font = new Font("Segoe UI", 8.25F),
                    ForeColor = TextMuted,
                    AutoSize = false,
                    Location = new Point((int)(38 * scale), (int)(37 * scale)),
                    Size = new Size(Math.Max(120, cardW - (int)(260 * scale)), (int)(18 * scale)),
                    AutoEllipsis = true
                };

                var rightBtns = new BufferedFlowLayoutPanel
                {
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = false,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Color.White,
                    Padding = Padding.Empty,
                    Margin = Padding.Empty
                };

                if (p.IsPaired)
                {
                    var peerCopy = p;
                    var btnBrowseFiles = CreatePillActionButton("Browse Files", AccentBlueSoft, AccentBlueBorder, AccentBlueDark, scale, isBold: true);
                    btnBrowseFiles.Margin = new Padding(0, 0, (int)(6 * scale), 0);
                    btnBrowseFiles.Click += async (s, e) =>
                    {
                        SelectSection("browse");
                        SelectPeerInBrowseCombo(peerCopy.DeviceId);
                        await LoadSelectedPeerSharesAsync();
                    };
                    var btnForget = CreatePillActionButton("Forget", Color.White, SubtleBorder, TextMuted, scale);
                    btnForget.Margin = Padding.Empty;
                    btnForget.Click += (s, e) => _sendCommand(new DaemonIpcCommand { Command = "rclone_forget_peer", DeviceId = peerCopy.DeviceId });
                    rightBtns.Controls.AddRange(new Control[] { btnBrowseFiles, btnForget });
                }
                else
                {
                    var peerCopy = p;
                    var btnPairPeer = CreatePillActionButton("Pair", AccentBlue, AccentBlue, Color.White, scale, isBold: true);
                    btnPairPeer.Margin = Padding.Empty;
                    btnPairPeer.Click += (s, e) => OpenPairDialog(prefillIp: peerCopy.IpAddress, prefillPort: peerCopy.ControlPort);
                    rightBtns.Controls.Add(btnPairPeer);
                }

                Size rp = rightBtns.GetPreferredSize(Size.Empty);
                rightBtns.Size = rp;
                rightBtns.Location = new Point(card.Width - rp.Width - (int)(16 * scale), (card.Height - rp.Height) / 2);
                rightBtns.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                lblSub.Width = Math.Max(120, rightBtns.Left - lblSub.Left - (int)(12 * scale));
                lblSub.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

                card.Controls.AddRange(new Control[] { rightBtns, dot, lblName, badge, lblSub });
                _pnlOverviewPeers.Controls.Add(card);
            }

            _pnlOverviewPeers.ResumeLayout();
        }

        private void RebuildOverviewShares(List<RcloneShareConfigDto> shares, List<RcloneWebServeStatusDto> webServes, int cardW, float scale)
        {
            _pnlOverviewShares.SuspendLayout();
            ClearAndDisposeChildren(_pnlOverviewShares);
            _overviewShareCardCount = shares.Count;

            if (shares.Count == 0)
            {
                var emptyCard = CreateCardPanel(new Size(cardW, (int)(110 * scale)));
                var lblHead = new Label
                {
                    Text = "Nothing shared yet",
                    UseMnemonic = false,
                    Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                    ForeColor = TextDark,
                    AutoSize = true,
                    Location = new Point((int)(18 * scale), (int)(14 * scale))
                };
                var lblHint = new Label
                {
                    Text = "Shares are private, Read-Only by default, and only accessible to paired Windows PCs unless you enable a temporary web link.",
                    UseMnemonic = false,
                    Font = new Font("Segoe UI", 8.75F),
                    ForeColor = TextMuted,
                    AutoSize = false,
                    Location = new Point((int)(18 * scale), (int)(37 * scale)),
                    Size = new Size(Math.Max(200, cardW - (int)(36 * scale)), (int)(18 * scale)),
                    AutoEllipsis = true
                };
                var btnFirst = CreatePillActionButton("Share Your First Folder", AccentBlue, AccentBlue, Color.White, scale, isBold: true);
                btnFirst.Location = new Point((int)(18 * scale), (int)(64 * scale));
                btnFirst.Click += (s, e) => PromptQuickShareFolder();

                emptyCard.Controls.AddRange(new Control[] { lblHead, lblHint, btnFirst });
                emptyCard.Tag = "empty_shares";
                _pnlOverviewShares.Controls.Add(emptyCard);
                _pnlOverviewShares.ResumeLayout();
                return;
            }

            foreach (var sh in shares)
            {
                var web = webServes.FirstOrDefault(w => w.IsActive && string.Equals(w.ShareId, sh.ShareId, StringComparison.Ordinal));
                var card = CreateCardPanel(new Size(cardW, (int)(72 * scale)));
                card.Margin = new Padding(0, 0, 0, (int)(8 * scale));

                var lblName = new Label
                {
                    Text = $"📁  {sh.Name}",
                    UseMnemonic = false,
                    Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                    ForeColor = TextDark,
                    AutoSize = true,
                    Location = new Point((int)(16 * scale), (int)(13 * scale))
                };

                var accessBadge = CreateBadge(sh.AccessMode == "ReadWrite" ? "Read-Write" : "Read-Only", PillInactiveBg, TextBody, scale);
                int badgeX = (int)(16 * scale) + lblName.PreferredWidth + (int)(10 * scale);
                accessBadge.Location = new Point(badgeX, (int)(15 * scale));

                var statusBadge = CreateBadge(
                    sh.IsActive ? $"Serving ({sh.ActivePeerCount})" : "Stopped",
                    sh.IsActive ? SuccessGreenSoft : PillInactiveBg,
                    sh.IsActive ? SuccessGreen : TextMuted,
                    scale);
                statusBadge.Location = new Point(badgeX + accessBadge.PreferredSize.Width + (int)(6 * scale), (int)(15 * scale));

                var lblPath = new Label
                {
                    Text = sh.LocalPath,
                    UseMnemonic = false,
                    Font = new Font("Segoe UI", 8.25F),
                    ForeColor = TextMuted,
                    AutoSize = false,
                    AutoEllipsis = true,
                    Location = new Point((int)(16 * scale), (int)(40 * scale)),
                    Size = new Size(Math.Max(140, cardW - (int)(340 * scale)), (int)(18 * scale))
                };

                var rightBtns = new BufferedFlowLayoutPanel
                {
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = false,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Color.White,
                    Padding = Padding.Empty,
                    Margin = Padding.Empty
                };

                var shareCopy = sh;
                var btnToggleKc = CreatePillActionButton(
                    sh.IsActive ? "Stop" : "Start",
                    sh.IsActive ? Color.White : AccentBlue,
                    sh.IsActive ? SubtleBorder : AccentBlue,
                    sh.IsActive ? TextDark : Color.White,
                    scale,
                    isBold: true);
                btnToggleKc.Margin = new Padding(0, 0, (int)(6 * scale), 0);
                btnToggleKc.Click += (s, e) => _sendCommand(new DaemonIpcCommand
                {
                    Command = shareCopy.IsActive ? "rclone_share_stop" : "rclone_share_start",
                    ShareId = shareCopy.ShareId
                });
                rightBtns.Controls.Add(btnToggleKc);

                if (web != null)
                {
                    var btnCopy = CreatePillActionButton("Copy URL", AccentBlueSoft, AccentBlueBorder, AccentBlueDark, scale, isBold: true);
                    btnCopy.Margin = new Padding(0, 0, (int)(6 * scale), 0);
                    btnCopy.Click += (s, e) => TryCopyText(web.Url);
                    var btnStopWeb = CreatePillActionButton("Stop Web", Color.White, SubtleBorder, TextDark, scale);
                    btnStopWeb.Margin = new Padding(0, 0, (int)(6 * scale), 0);
                    btnStopWeb.Click += (s, e) => _sendCommand(new DaemonIpcCommand { Command = "rclone_web_stop", ShareId = shareCopy.ShareId });
                    rightBtns.Controls.AddRange(new Control[] { btnCopy, btnStopWeb });
                }
                else
                {
                    var btnWeb = CreatePillActionButton("Web Link", Color.White, AccentBlueBorder, AccentBlueDark, scale);
                    btnWeb.Margin = new Padding(0, 0, (int)(6 * scale), 0);
                    btnWeb.Click += (s, e) => StartWebServeForShare(shareCopy);
                    rightBtns.Controls.Add(btnWeb);
                }

                var btnRemove = CreatePillActionButton("Remove", Color.White, SubtleBorder, DangerRed, scale);
                btnRemove.Margin = Padding.Empty;
                btnRemove.Click += (s, e) => _sendCommand(new DaemonIpcCommand { Command = "rclone_share_remove", ShareId = shareCopy.ShareId });
                rightBtns.Controls.Add(btnRemove);

                Size rp = rightBtns.GetPreferredSize(Size.Empty);
                rightBtns.Size = rp;
                rightBtns.Location = new Point(card.Width - rp.Width - (int)(16 * scale), (card.Height - rp.Height) / 2);
                rightBtns.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                lblPath.Width = Math.Max(120, rightBtns.Left - lblPath.Left - (int)(12 * scale));
                lblPath.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

                card.Controls.AddRange(new Control[] { rightBtns, lblName, accessBadge, statusBadge, lblPath });
                _pnlOverviewShares.Controls.Add(card);
            }

            _pnlOverviewShares.ResumeLayout();
        }

        private void RebuildAdvancedSessions(List<RcloneActivePeerSessionDto> sessions, int cardW, float scale)
        {
            _pnlAdvSessions.SuspendLayout();
            ClearAndDisposeChildren(_pnlAdvSessions);

            if (sessions.Count == 0)
            {
                _pnlAdvSessions.Controls.Add(CreateMutedEmptyLabel("No peers are currently pulling files from your shares.", scale));
                _pnlAdvSessions.ResumeLayout();
                return;
            }

            foreach (var s in sessions)
            {
                var card = CreateCardPanel(new Size(cardW, (int)(54 * scale)));
                card.Margin = new Padding(0, 0, 0, (int)(6 * scale));

                var lbl = new Label
                {
                    Text = $"{s.PeerName}  →  {s.ShareName}    •    {s.ReportedCurrentFile ?? "Connected"}    •    {s.ReportedPercent ?? 0:0}%    •    {s.CurrentBytesPerSec / (1024.0 * 1024.0):0.0} MB/s",
                    UseMnemonic = false,
                    ForeColor = TextDark,
                    AutoSize = false,
                    AutoEllipsis = true,
                    Location = new Point((int)(16 * scale), (int)(17 * scale)),
                    Size = new Size(Math.Max(140, cardW - (int)(130 * scale)), (int)(20 * scale))
                };
                var sessId = s.SessionId;
                var btnKick = CreatePillActionButton("Kick Peer", Color.White, DangerRedBorder, DangerRed, scale, isBold: true);
                btnKick.Location = new Point(cardW - (int)(102 * scale), (int)(11 * scale));
                btnKick.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                btnKick.Click += (sender, e) => _sendCommand(new DaemonIpcCommand { Command = "rclone_kick_peer", ExtraId = sessId });
                card.Controls.AddRange(new Control[] { lbl, btnKick });
                _pnlAdvSessions.Controls.Add(card);
            }
            _pnlAdvSessions.ResumeLayout();
        }

        private void RebuildAdvancedTransfers(List<RcloneTransferStateDto> transfers, int cardW, float scale)
        {
            _pnlAdvTransfers.SuspendLayout();
            ClearAndDisposeChildren(_pnlAdvTransfers);

            if (transfers.Count == 0)
            {
                _pnlAdvTransfers.Controls.Add(CreateMutedEmptyLabel("No active or recent transfers.", scale));
                _pnlAdvTransfers.ResumeLayout();
                return;
            }

            foreach (var t in transfers)
            {
                bool running = string.Equals(t.Status, "Running", StringComparison.OrdinalIgnoreCase);
                var card = CreateCardPanel(new Size(cardW, (int)(66 * scale)));
                card.Margin = new Padding(0, 0, 0, (int)(6 * scale));

                var lbl = new Label
                {
                    Text = $"{t.Direction} {t.Mode}  •  {t.PeerName}  •  {t.CurrentFile ?? t.Status}  ({t.Percent:0}%, {t.BytesPerSec / (1024.0 * 1024.0):0.0} MB/s)",
                    UseMnemonic = false,
                    ForeColor = TextDark,
                    Font = new Font("Segoe UI", 8.75F, FontStyle.Bold),
                    AutoSize = false,
                    AutoEllipsis = true,
                    Location = new Point((int)(16 * scale), (int)(12 * scale)),
                    Size = new Size(Math.Max(140, cardW - (int)(130 * scale)), (int)(20 * scale))
                };
                var bar = new ProgressBar
                {
                    Location = new Point((int)(16 * scale), (int)(38 * scale)),
                    Size = new Size(Math.Max(140, cardW - (int)(130 * scale)), (int)(12 * scale)),
                    Minimum = 0,
                    Maximum = 100,
                    Value = Math.Clamp((int)Math.Round(t.Percent), 0, 100)
                };
                card.Controls.AddRange(new Control[] { lbl, bar });

                if (running)
                {
                    string jid = t.JobId;
                    var btnCancel = CreatePillActionButton("Cancel", Color.White, SubtleBorder, TextDark, scale);
                    btnCancel.Location = new Point(cardW - (int)(98 * scale), (int)(17 * scale));
                    btnCancel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                    btnCancel.Click += (sender, e) => _sendCommand(new DaemonIpcCommand { Command = "rclone_transfer_cancel", ExtraId = jid });
                    card.Controls.Add(btnCancel);
                }

                _pnlAdvTransfers.Controls.Add(card);
            }
            _pnlAdvTransfers.ResumeLayout();
        }

        private void RebuildAdvancedPresets(List<RclonePresetDto> presets, int cardW, float scale)
        {
            _pnlAdvPresets.SuspendLayout();
            ClearAndDisposeChildren(_pnlAdvPresets);

            if (presets.Count == 0)
            {
                _pnlAdvPresets.Controls.Add(CreateMutedEmptyLabel("No saved presets yet. Repeatable copy & mirror jobs will appear here.", scale));
                _pnlAdvPresets.ResumeLayout();
                return;
            }

            foreach (var pr in presets)
            {
                var card = CreateCardPanel(new Size(cardW, (int)(56 * scale)));
                card.Margin = new Padding(0, 0, 0, (int)(6 * scale));

                var lbl = new Label
                {
                    Text = $"{pr.Name}   •   {pr.Direction} {pr.Mode}   •   {pr.LocalPath}",
                    UseMnemonic = false,
                    ForeColor = TextDark,
                    AutoSize = false,
                    AutoEllipsis = true,
                    Location = new Point((int)(16 * scale), (int)(18 * scale)),
                    Size = new Size(Math.Max(140, cardW - (int)(180 * scale)), (int)(20 * scale))
                };
                var presetCopy = pr;
                var rightFlow = new BufferedFlowLayoutPanel
                {
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = false,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Color.White,
                    Padding = Padding.Empty,
                    Margin = Padding.Empty
                };
                var btnRun = CreatePillActionButton("Run", AccentBlueSoft, AccentBlueBorder, AccentBlueDark, scale, isBold: true);
                btnRun.Margin = new Padding(0, 0, (int)(6 * scale), 0);
                btnRun.Click += (sender, e) => _sendCommand(new DaemonIpcCommand
                {
                    Command = "rclone_transfer_copy",
                    DeviceId = presetCopy.PeerDeviceId,
                    ShareId = presetCopy.ShareId,
                    RemotePath = presetCopy.RemoteSubPath,
                    Text = presetCopy.LocalPath,
                    Direction = presetCopy.Direction,
                    ExcludeRules = presetCopy.ExcludeRules,
                    VerifyChecksum = presetCopy.VerifyChecksum
                });
                var btnDelete = CreatePillActionButton("Delete", Color.White, SubtleBorder, DangerRed, scale);
                btnDelete.Margin = Padding.Empty;
                btnDelete.Click += (sender, e) => _sendCommand(new DaemonIpcCommand { Command = "rclone_preset_remove", PresetId = presetCopy.PresetId });
                rightFlow.Controls.AddRange(new Control[] { btnRun, btnDelete });
                Size rp = rightFlow.GetPreferredSize(Size.Empty);
                rightFlow.Size = rp;
                rightFlow.Location = new Point(card.Width - rp.Width - (int)(16 * scale), (card.Height - rp.Height) / 2);
                rightFlow.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                lbl.Width = Math.Max(140, rightFlow.Left - lbl.Left - (int)(12 * scale));
                lbl.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
                card.Controls.AddRange(new Control[] { rightFlow, lbl });
                _pnlAdvPresets.Controls.Add(card);
            }
            _pnlAdvPresets.ResumeLayout();
        }

        // ==================== Helpers & Actions ====================

        private void PromptQuickShareFolder()
        {
            using var dlg = new FolderBrowserDialog { Description = "Choose a folder to share privately with paired Windows PCs" };
            if (dlg.ShowDialog(this.FindForm()) != DialogResult.OK) return;
            string name = Path.GetFileName(dlg.SelectedPath);
            TryQuickShareFolder(dlg.SelectedPath, name, "ReadOnly");
        }

        private void PromptQuickWebLink()
        {
            var shares = _daemon.RcloneDaemonManager.GetRuntimeSummary()?.Shares ?? new List<RcloneShareConfigDto>();
            if (shares.Count > 0)
            {
                StartWebServeForShare(shares[0]);
                return;
            }

            using var dlg = new FolderBrowserDialog { Description = "Choose a folder to share via a temporary Read-Only LAN web link" };
            if (dlg.ShowDialog(this.FindForm()) != DialogResult.OK) return;
            if (!SubmitShareInternal(dlg.SelectedPath, Path.GetFileName(dlg.SelectedPath), "ReadOnly", autoStartKc: false, out string? shareId) || string.IsNullOrEmpty(shareId))
            {
                return;
            }
            StartWebServeForShare(new RcloneShareConfigDto { ShareId = shareId, Name = Path.GetFileName(dlg.SelectedPath), LocalPath = dlg.SelectedPath });
        }

        private void StartWebServeForShare(RcloneShareConfigDto sh)
        {
            bool isPublic = WindowsNetworkProfileGuard.GetActiveNetworkCategory() == WindowsNetworkCategory.Public;
            bool allowOnPublic = false;
            if (isPublic)
            {
                var ans = MessageBox.Show(this,
                    "Your active Windows network profile is Public (café/airport Wi-Fi). Enable Open LAN Web Link anyway?",
                    "Public Network Warning",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);
                if (ans != DialogResult.Yes) return;
                allowOnPublic = true;
            }

            int mins = _cmbWebExpiry.SelectedIndex switch { 0 => 15, 2 => 60, _ => 30 };
            _sendCommand(new DaemonIpcCommand
            {
                Command = "rclone_web_start",
                ShareId = sh.ShareId,
                Minutes = mins,
                Pin = _txtWebPin.Text.Trim(),
                DisableZip = _chkDisableZip.Checked,
                AllowOnPublicNetwork = allowOnPublic
            });
        }

        private void OpenPairDialog(string? prefillIp = null, int prefillPort = RcloneProtocolConstants.DefaultControlPort)
        {
            using var dlg = new RclonePairDialog(_daemon, prefillIp: prefillIp, prefillPort: prefillPort, sendCommand: _sendCommand);
            dlg.ShowDialog(this.FindForm());
        }

        private void OnAddByIpClicked(object? sender, EventArgs e)
        {
            using var prompt = new Form
            {
                Text = "Add LAN PC by IP",
                Size = new Size(340, 175),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MaximizeBox = false,
                MinimizeBox = false,
                BackColor = CanvasBg
            };
            var txtIp = new TextBox { PlaceholderText = "192.168.1.50", Location = new Point(16, 20), Width = 290 };
            var txtName = new TextBox { PlaceholderText = "Friendly name (optional)", Location = new Point(16, 54), Width = 290 };
            var btnOk = new Button { Text = "Add", DialogResult = DialogResult.OK, Location = new Point(226, 92), Width = 80, BackColor = AccentBlue, ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
            btnOk.FlatAppearance.BorderSize = 0;
            prompt.Controls.AddRange(new Control[] { txtIp, txtName, btnOk });
            prompt.AcceptButton = btnOk;
            if (prompt.ShowDialog(this.FindForm()) == DialogResult.OK && !string.IsNullOrWhiteSpace(txtIp.Text))
            {
                _sendCommand(new DaemonIpcCommand
                {
                    Command = "rclone_add_peer_by_ip",
                    TargetIp = txtIp.Text.Trim(),
                    TargetPort = RcloneProtocolConstants.DefaultControlPort,
                    DeviceName = txtName.Text.Trim()
                });
            }
        }

        private void SyncBrowsePeerCombo(List<RclonePeerDto> peers)
        {
            string? selectedId = (_cmbBrowsePeer.SelectedItem as PeerComboItem)?.Peer.DeviceId;
            _updatingPeerCombo = true;
            try
            {
                _cmbBrowsePeer.Items.Clear();
                foreach (var p in peers.Where(p => p.IsPaired))
                {
                    int idx = _cmbBrowsePeer.Items.Add(new PeerComboItem(p));
                    if (selectedId != null && string.Equals(p.DeviceId, selectedId, StringComparison.OrdinalIgnoreCase))
                    {
                        _cmbBrowsePeer.SelectedIndex = idx;
                    }
                }
                if (_cmbBrowsePeer.SelectedIndex < 0 && _cmbBrowsePeer.Items.Count > 0)
                {
                    _cmbBrowsePeer.SelectedIndex = 0;
                }
            }
            finally
            {
                _updatingPeerCombo = false;
            }
        }

        private void SelectPeerInBrowseCombo(string deviceId)
        {
            _updatingPeerCombo = true;
            try
            {
                for (int i = 0; i < _cmbBrowsePeer.Items.Count; i++)
                {
                    if (_cmbBrowsePeer.Items[i] is PeerComboItem item &&
                        string.Equals(item.Peer.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        _cmbBrowsePeer.SelectedIndex = i;
                        break;
                    }
                }
            }
            finally
            {
                _updatingPeerCombo = false;
            }
        }

        private async Task LoadSelectedPeerSharesAsync()
        {
            _cmbRemoteShares.Items.Clear();
            if (_cmbBrowsePeer.SelectedItem is not PeerComboItem peerItem) return;

            var resp = await _sendRpc(new RcloneRpcRequest { Method = "rclone_list_peer_shares", PeerDeviceId = peerItem.Peer.DeviceId });
            if (resp == null || !resp.Ok || resp.PeerShares == null) return;
            foreach (var sh in resp.PeerShares)
            {
                _cmbRemoteShares.Items.Add(new ShareComboItem(sh));
            }
            if (_cmbRemoteShares.Items.Count > 0) _cmbRemoteShares.SelectedIndex = 0;
        }

        private async Task BrowseSelectedShareAsync()
        {
            if (_cmbBrowsePeer.SelectedItem is not PeerComboItem peerItem) return;
            if (_cmbRemoteShares.SelectedItem is not ShareComboItem shareItem) return;

            var resp = await _sendRpc(new RcloneRpcRequest
            {
                Method = "rclone_browse",
                PeerDeviceId = peerItem.Peer.DeviceId,
                ShareId = shareItem.Share.ShareId,
                RemotePath = _txtRemotePath.Text
            });
            if (resp == null || !resp.Ok || resp.Entries == null) return;
            _lastBrowseEntries = resp.Entries;
            RenderRemoteEntries();
        }

        internal void LoadSampleRemoteEntriesForPreview(List<RcloneRemoteEntryDto> entries)
        {
            _lastBrowseEntries = entries;
            RenderRemoteEntries();
        }

        private void RenderRemoteEntries()
        {
            _listRemoteEntries.Items.Clear();
            string filter = _txtBrowserFilter.Text.Trim();
            foreach (var e in _lastBrowseEntries)
            {
                if (!string.IsNullOrEmpty(filter) && !e.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                var lvi = new ListViewItem($"{(e.IsDir ? "📁" : "📄")}  {e.Name}") { Tag = e };
                lvi.SubItems.Add(e.IsDir ? "Folder" : "File");
                lvi.SubItems.Add(e.IsDir ? "-" : FormatFileSize(e.Size));
                lvi.SubItems.Add(e.ModTime ?? "-");
                _listRemoteEntries.Items.Add(lvi);
            }
            _lblBrowseEmpty.Visible = _listRemoteEntries.Items.Count == 0;
        }

        private void StartCopyFromSelection(string direction)
        {
            if (_cmbBrowsePeer.SelectedItem is not PeerComboItem peerItem) return;
            if (_cmbRemoteShares.SelectedItem is not ShareComboItem shareItem) return;
            using var dlg = new FolderBrowserDialog();
            if (dlg.ShowDialog(this.FindForm()) != DialogResult.OK) return;

            _sendCommand(new DaemonIpcCommand
            {
                Command = "rclone_transfer_copy",
                DeviceId = peerItem.Peer.DeviceId,
                ShareId = shareItem.Share.ShareId,
                RemotePath = _txtRemotePath.Text,
                Text = dlg.SelectedPath,
                Direction = direction,
                ExcludeRules = GetSelectedExcludeRules()
            });
        }

        private async Task OnMirrorSyncClickedAsync(string direction)
        {
            if (_cmbBrowsePeer.SelectedItem is not PeerComboItem peerItem) return;
            if (_cmbRemoteShares.SelectedItem is not ShareComboItem shareItem) return;
            using var dlg = new FolderBrowserDialog();
            if (dlg.ShowDialog(this.FindForm()) != DialogResult.OK) return;

            await StartMirrorSyncWithPreviewAsync(
                peerItem.Peer.DeviceId,
                shareItem.Share.ShareId,
                shareItem.Share.Name,
                _txtRemotePath.Text,
                dlg.SelectedPath,
                direction,
                preview =>
                {
                    using var modal = new RcloneSyncPreviewDialog(preview, direction, shareItem.Share.Name, dlg.SelectedPath, _sendCommand);
                    return modal.ShowDialog(this.FindForm()) == DialogResult.OK;
                });
        }

        private async Task OnVerifyClickedAsync()
        {
            if (_cmbBrowsePeer.SelectedItem is not PeerComboItem peerItem) return;
            if (_cmbRemoteShares.SelectedItem is not ShareComboItem shareItem) return;
            using var dlg = new FolderBrowserDialog();
            if (dlg.ShowDialog(this.FindForm()) != DialogResult.OK) return;

            var resp = await _sendRpc(new RcloneRpcRequest
            {
                Method = "rclone_verify",
                PeerDeviceId = peerItem.Peer.DeviceId,
                ShareId = shareItem.Share.ShareId,
                RemotePath = _txtRemotePath.Text,
                LocalPath = dlg.SelectedPath,
                ExcludeRules = GetSelectedExcludeRules()
            });
            if (resp?.Ok == true && resp.VerifyResult != null)
            {
                var r = resp.VerifyResult;
                _lblVerifyResult.Text = $"Matched: {r.MatchedCount}  •  Differ: {r.DifferCount}  •  Missing: {r.MissingOnSrcCount + r.MissingOnDstCount}";
            }
        }

        private List<string> GetSelectedExcludeRules()
        {
            var list = new List<string>();
            if (_chkExcludeDev.Checked || _chkExcludeDevBrowse.Checked) list.AddRange(RcloneExcludeTemplates.Dev);
            if (_chkExcludeWin.Checked || _chkExcludeWinBrowse.Checked) list.AddRange(RcloneExcludeTemplates.WindowsClutter);
            return list;
        }

        private int GetOverviewContentWidth()
        {
            int raw = _pnlOverview.ClientSize.Width > 0 ? _pnlOverview.ClientSize.Width : this.ClientSize.Width;
            int w = raw - _pnlOverview.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 6;
            return Math.Max(460, w);
        }

        private void UpdateResponsiveWidths()
        {
            CenterOnboardingCard();
            UpdateOverviewCardWidths();
            UpdateAdvancedCardWidths();
        }

        private void CenterOnboardingCard()
        {
            int x = Math.Max(12, (_pnlInstallOverlay.ClientSize.Width - _onboardingCard.Width) / 2);
            int y = Math.Max(12, (_pnlInstallOverlay.ClientSize.Height - _onboardingCard.Height) / 2 - 12);
            _onboardingCard.Location = new Point(x, y);
        }

        private void UpdateOverviewCardWidths()
        {
            float scale = DpiScale;
            int w = GetOverviewContentWidth();
            int innerW = Math.Max(200, w - (int)(36 * scale));

            _pnlLiveBanner.Width = w;
            _lblLiveBannerTitle.Width = innerW;
            _lblLiveBannerSubtitle.Width = innerW;
            _pnlLiveBannerActions.Width = innerW;

            _pnlQuickActions.Width = w;
            _lblQuickActionsSub.Width = innerW;
            _pnlQuickActionsBtns.Width = innerW;

            _pnlErrorBanner.Width = w;
            _lblSharePathError.Width = innerW;

            _pnlOverviewPeers.Width = w;
            _pnlOverviewShares.Width = w;
            foreach (Control c in _pnlOverviewPeers.Controls)
            {
                c.Width = w;
            }
            foreach (Control c in _pnlOverviewShares.Controls)
            {
                c.Width = w;
            }
        }

        private void UpdateAdvancedCardWidths()
        {
            float scale = DpiScale;
            int raw = _pnlAdvanced.ClientSize.Width > 0 ? _pnlAdvanced.ClientSize.Width : this.ClientSize.Width;
            int w = Math.Max(460, raw - _pnlAdvanced.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 6);
            int innerW = Math.Max(200, w - (int)(36 * scale));

            _pnlAdvShareCard.Width = w;
            if (_pnlAdvShareCard.Tag is ValueTuple<BufferedFlowLayoutPanel, BufferedFlowLayoutPanel> sRows)
            {
                sRows.Item1.Width = innerW;
                sRows.Item2.Width = innerW;
            }

            _pnlAdvBwCard.Width = w;
            if (_pnlAdvBwCard.Tag is ValueTuple<BufferedFlowLayoutPanel, BufferedFlowLayoutPanel> bRows)
            {
                bRows.Item1.Width = innerW;
                bRows.Item2.Width = innerW;
            }

            _pnlAdvSessions.Width = w;
            _pnlAdvTransfers.Width = w;
            _pnlAdvPresets.Width = w;
            foreach (Control c in _pnlAdvSessions.Controls) c.Width = w;
            foreach (Control c in _pnlAdvTransfers.Controls) c.Width = w;
            foreach (Control c in _pnlAdvPresets.Controls) c.Width = w;
        }

        private static BufferedPanel CreateCardPanel(Size initialSize)
        {
            var panel = new BufferedPanel
            {
                BackColor = Color.White,
                AutoSize = false,
                Size = initialSize
            };
            panel.Paint += (s, e) =>
            {
                using var p = new Pen(CardBorder, 1);
                e.Graphics.DrawRectangle(p, 0, 0, panel.Width - 1, panel.Height - 1);
            };
            return panel;
        }

        private static BufferedFlowLayoutPanel CreateVerticalCardFlow(float scale) => new()
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = CanvasBg,
            Margin = new Padding(0, 0, 0, (int)(16 * scale))
        };

        private static Label CreateSectionHeader(string text, float scale) => new()
        {
            Text = text,
            UseMnemonic = false,
            Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
            ForeColor = TextDark,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, (int)(8 * scale))
        };

        private static Label CreateMutedEmptyLabel(string text, float scale) => new()
        {
            Text = text,
            UseMnemonic = false,
            ForeColor = TextMuted,
            Font = new Font("Segoe UI", 8.75F),
            AutoSize = true,
            Padding = new Padding(2, (int)(2 * scale), 0, (int)(6 * scale))
        };

        private static Label CreateBadge(string text, Color bg, Color fg, float scale) => new()
        {
            Text = text,
            UseMnemonic = false,
            BackColor = bg,
            ForeColor = fg,
            Font = new Font("Segoe UI", 7.5F, FontStyle.Bold),
            AutoSize = true,
            Padding = new Padding((int)(6 * scale), (int)(2 * scale), (int)(6 * scale), (int)(2 * scale))
        };

        private Button CreateNavPillButton(string text, string key, float scale)
        {
            var btn = new Button
            {
                Text = text,
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size((int)(88 * scale), (int)(30 * scale)),
                Padding = new Padding((int)(12 * scale), (int)(3 * scale), (int)(12 * scale), (int)(3 * scale)),
                Margin = new Padding(0, 0, (int)(6 * scale), 0),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 1;
            btn.Click += (s, e) => SelectSection(key);
            return btn;
        }

        private static Button CreatePillActionButton(string text, Color bg, Color border, Color fg, float scale, bool isBold = false)
        {
            var btn = new Button
            {
                Text = text,
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size((int)(68 * scale), (int)(30 * scale)),
                Padding = new Padding((int)(11 * scale), (int)(4 * scale), (int)(11 * scale), (int)(4 * scale)),
                BackColor = bg,
                ForeColor = fg,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 8.5F, isBold ? FontStyle.Bold : FontStyle.Regular),
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.BorderColor = border;
            return btn;
        }

        private static void ClearAndDisposeChildren(Control container)
        {
            while (container.Controls.Count > 0)
            {
                var c = container.Controls[0];
                container.Controls.RemoveAt(0);
                c.Dispose();
            }
        }

        private static string FormatFileSize(long bytes)
        {
            if (bytes >= 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.0} GB";
            if (bytes >= 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):0.0} MB";
            if (bytes >= 1024L) return $"{bytes / 1024.0:0.0} KB";
            return $"{Math.Max(0, bytes)} B";
        }

        private static void TryCopyText(string text)
        {
            try { Clipboard.SetText(text); } catch { }
        }

        private void OnRcloneStateUpdated(RcloneStateUpdatedEvent _) => RefreshView();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing)
                {
                    EventBus.Unsubscribe<RcloneStateUpdatedEvent>(OnRcloneStateUpdated);
                    _lblEmptyPeersHint.Dispose();
                    _engineMenu.Dispose();
                    _toolTip.Dispose();
                }
            }
            base.Dispose(disposing);
        }
    }
}
